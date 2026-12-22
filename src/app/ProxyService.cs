using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace OAIRouter;

/// <summary>
/// 本地路由代理。按路径第一段选择上游：
///   http://127.0.0.1:端口/openai/v1/chat/completions → OpenAI 官方（走 Responses 翻译）
///   http://127.0.0.1:端口/newapi/v1/chat/completions → NewAPI 中转（原样透传）
/// </summary>
public sealed class ProxyService
{
    private WebApplication? _app;
    private readonly HttpClient _http = new(new SocketsHttpHandler
    {
        AutomaticDecompression = DecompressionMethods.All,
        AllowAutoRedirect = false,
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        ConnectTimeout = TimeSpan.FromSeconds(20),
    })
    {
        Timeout = Timeout.InfiniteTimeSpan,
    };

    public bool IsRunning => _app is not null;
    public int Port { get; private set; }
    public long TotalRequests;
    public long FailedRequests;
    public long TotalMs;

    public event Action<string>? Notify;

    public async Task<(bool ok, string message)> StartAsync(AppConfig cfg)
    {
        if (IsRunning) return (false, "服务已在运行");

        try
        {
            var builder = WebApplication.CreateSlimBuilder();
            builder.Logging.ClearProviders();
            builder.WebHost.UseUrls($"http://127.0.0.1:{cfg.Port}");

            var app = builder.Build();

            app.MapGet("/", () => Results.Text($"{Brand.Name} {Brand.Version} 运行中", "text/plain; charset=utf-8"));
            app.MapGet("/api/status", () => Results.Json(new
            {
                name = Brand.Name,
                version = Brand.Version,
                author = Brand.Author,
                port = cfg.Port,
                routes = cfg.Routes.Select(r => new { r.Prefix, r.Name, r.Upstream, r.Mode }),
                mappings = cfg.ModelMap.Select(m => new { m.Alias, m.Target }),
                total = TotalRequests,
                failed = FailedRequests,
                usage = BuildUsageSnapshot(cfg),
            }));

            app.Map("/{**path}", ctx => HandleAsync(ctx, cfg));

            await app.StartAsync();

            _app = app;
            Port = cfg.Port;
            LogStore.Instance.Info("服务", $"已启动，监听 http://127.0.0.1:{cfg.Port}");
            return (true, "ok");
        }
        catch (Exception ex)
        {
            var msg = ex.Message.Contains("address already in use", StringComparison.OrdinalIgnoreCase)
                ? $"端口 {cfg.Port} 已被占用，请换一个端口"
                : ex.Message;
            LogStore.Instance.Error("服务", "启动失败");
            Notify?.Invoke($"服务启动失败：{msg}");
            return (false, msg);
        }
    }

    public async Task StopAsync()
    {
        if (_app is null) return;
        try
        {
            await _app.StopAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
            await _app.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception)
        {
            LogStore.Instance.Warn("服务", "停止时出现异常");
        }
        finally
        {
            _app = null;
            LogStore.Instance.Info("服务", "已停止");
        }
    }

    private static object BuildUsageSnapshot(AppConfig cfg)
    {
        var summary = UsageStats.Summary(cfg);
        return new
        {
            requests = summary.Requests,
            failed = summary.Failed,
            promptTokens = summary.Prompt,
            completionTokens = summary.Completion,
            averageMs = summary.Requests > 0 ? summary.TotalMs / summary.Requests : 0,
            cost = Math.Round(summary.Cost, 6),
        };
    }

    private async Task HandleAsync(HttpContext ctx, AppConfig cfg)
    {
        var path = ctx.Request.Path.Value ?? "/";
        var trimmed = path.TrimStart('/');
        var slash = trimmed.IndexOf('/');
        var prefix = slash < 0 ? trimmed : trimmed[..slash];
        var rest = slash < 0 ? "/" : trimmed[slash..];

        var route = cfg.Routes.FirstOrDefault(r =>
            !string.IsNullOrWhiteSpace(r.Prefix)
            && r.Prefix.Trim() != "*"
            && string.Equals(r.Prefix.Trim('/'), prefix, StringComparison.OrdinalIgnoreCase));

        if (route is null)
        {
            // 没有匹配到前缀时，退回到「默认路由」（前缀留空或填 *），整条路径原样转发
            route = cfg.Routes.FirstOrDefault(r =>
                string.IsNullOrWhiteSpace(r.Prefix) || r.Prefix.Trim() == "*");

            if (route is not null) rest = path;
        }

        if (route is null)
        {
            ctx.Response.StatusCode = 404;
            ctx.Response.ContentType = "application/json; charset=utf-8";
            await ctx.Response.WriteAsync(new JsonObject
            {
                ["error"] = new JsonObject
                {
                    ["message"] = $"未匹配到路由前缀「{prefix}」。可用前缀：{string.Join("、", cfg.Routes.Where(r => !string.IsNullOrWhiteSpace(r.Prefix)).Select(r => "/" + r.Prefix.Trim('/')))}；也可以添加一条前缀留空的「默认路由」兜底。",
                    ["type"] = "route_not_found",
                },
            }.ToJsonString());
            LogStore.Instance.Warn("路由", "未匹配路由");
            return;
        }

        var diagnosticsEnabled = cfg.ExperimentalDiagnostics;
        var isPost = HttpMethods.IsPost(ctx.Request.Method);
        var endpoint = rest.TrimEnd('/');
        var isChat = isPost && endpoint.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase);
        var isResponses = isPost && endpoint.EndsWith("/responses", StringComparison.OrdinalIgnoreCase);
        var isGeneration = isChat || isResponses;
        // WorkBuddy 可使用 /v1 基址或直接配置 Responses 地址；仅规范化两种标准的短路径。
        if (isGeneration && (endpoint.Equals("/responses", StringComparison.OrdinalIgnoreCase) || endpoint.Equals("/chat/completions", StringComparison.OrdinalIgnoreCase)))
            rest = "/v1" + endpoint;
        if (isGeneration) Interlocked.Increment(ref TotalRequests);

        if (!ctx.Request.Headers.ContainsKey("Authorization"))
            LogStore.Instance.Warn("请求", "未携带 Authorization 头");

        var startedAt = DateTime.Now;
        var conversationId = "";
        var client = "unknown";
        var sessionSource = "none";
        var hasTraceId = false;
        var hasRequestId = false;
        var traceId = "";
        var dialogId = "";
        var dialogIdMissing = false;
        (string session, string parent, string request, string root, bool invalid) correlation = ("", "", "", "", false);
        var diagnosticDetails = "";
        var diagnosticMode = "unknown";
        var diagnosticBodyBytes = -1;
        var sw = Stopwatch.StartNew();

        string alias = "";
        string target = "";
        JsonObject? usage = null;
        var failed = false;
        var cancelled = false;

        try
        {
            // JSON 请求体只读一次；其他格式（例如文件上传）保持原样透传。
            var contentType = ctx.Request.ContentType ?? "";
            var isJson = isGeneration || contentType.StartsWith("application/json", StringComparison.OrdinalIgnoreCase)
                || contentType.Split(';')[0].Trim().EndsWith("+json", StringComparison.OrdinalIgnoreCase);
            var payload = isJson ? await ReadBodyAsync(ctx) : null;
            try { (client, conversationId, sessionSource, hasTraceId, hasRequestId) = IdentifyClient(ctx, payload, cfg.ClientType); }
            catch (Exception) { }
            if (client == KimiCodeIdentity.Client)
                dialogId = KimiCodeIdentity.Dialog(ctx.Request.Headers, conversationId);
            if (client == "workbuddy" || client == "unknown")
            {
                try { correlation = IdentifyWorkBuddyCorrelation(ctx, payload, conversationId); }
                catch (Exception) { correlation = ("", "", "", "", true); }
                if (client == "unknown" && !correlation.invalid && correlation.session.Length > 0)
                    client = "workbuddy";
                if (client == "workbuddy")
                {
                    try { (traceId, dialogId, dialogIdMissing) = IdentifyWorkBuddyTurn(ctx, payload); }
                    catch (Exception) { }
                }
            }
            if (diagnosticsEnabled)
            {
                try { diagnosticDetails = DescribeIdentity(ctx, payload); }
                catch (Exception) { diagnosticDetails = "identity_error=unavailable"; }
                try { diagnosticDetails += " " + DescribeCorrelation(ctx, payload); }
                catch (Exception) { diagnosticDetails += " correlation_error=unavailable"; }
            }
            var requestModel = payload is { Length: > 0 } ? ReadModel(payload) : "";
            var mode = isResponses ? "responses-native" : ResolveMode(cfg, requestModel, route);
            void Capture(JsonObject? reported) { if (reported is not null) usage = reported; }
            if (diagnosticsEnabled)
            {
                diagnosticBodyBytes = payload?.Length ?? -1;
                diagnosticMode = mode.ToLowerInvariant() switch { "responses-native" => "responses-native", "responses" => "responses", "rewrite" => "rewrite", "chat" => "chat", _ => "other" };
            }
            alias = requestModel;
            target = ResolveModel(cfg, alias);

            if (isChat && string.Equals(mode, "responses", StringComparison.OrdinalIgnoreCase))
            {
                (alias, target, _, failed) = await TranslateChatAsync(ctx, cfg, route, payload ?? Array.Empty<byte>(), Capture);
            }
            else if (isChat && string.Equals(mode, "rewrite", StringComparison.OrdinalIgnoreCase))
            {
                alias = requestModel;
                target = ResolveModel(cfg, alias);
                var rewritten = RewriteChatBody(payload ?? Array.Empty<byte>(), cfg.MinOutputTokens, cfg.MaxOutputTokens);
                rewritten = ApplyModelMapping(rewritten, target);   // 透传前必须把别名换成真实模型名
                failed = await PassthroughAsync(ctx, route, rest, RequestChatUsage(rewritten, route), Capture, isGeneration, isResponses);
            }
            else
            {
                alias = requestModel;
                target = ResolveModel(cfg, alias);
                var forwarded = payload is null ? null : ApplyModelMapping(payload, target);
                if (isChat && forwarded is not null) forwarded = RequestChatUsage(forwarded, route);
                failed = await PassthroughAsync(ctx, route, rest, forwarded, Capture, isGeneration, isResponses);
            }
        }
        catch (OperationCanceledException) when (ctx.RequestAborted.IsCancellationRequested)
        {
            cancelled = true;
            // 在 finally 统一记录此次请求及中断状态。
        }
        catch (Exception ex)
        {
            failed = true;
            LogStore.Instance.Error("转发", "请求转发失败");
            if (ctx.Response.HasStarted)
            {
                // 流已开始时无法改状态码；主动中止，避免客户端误以为响应完整。
                ctx.Abort();
            }
            else
            {
                ctx.Response.StatusCode = 502;
                ctx.Response.ContentType = "application/json; charset=utf-8";
                await ctx.Response.WriteAsync(new JsonObject
                {
                    ["error"] = new JsonObject { ["message"] = $"代理转发失败：{ex.Message}", ["type"] = "proxy_error" },
                }.ToJsonString());
            }
        }
        finally
        {
            // 无论成功、失败还是客户端断开，都记一条：概览与用量必须来自同一份数据，否则两边对不上
            sw.Stop();
            // 499 = 客户端主动断开，语义上不是上游故障
            var status = cancelled ? 499 : failed ? 502 : ctx.Response.StatusCode;
            var counts = isGeneration ? ReadUsage(usage) : null;
            if (isGeneration)
            {
                Interlocked.Add(ref TotalMs, sw.ElapsedMilliseconds);
                if (status >= 400 && status != 499) Interlocked.Increment(ref FailedRequests);
            }

            LogStore.Instance.Request(route.Prefix, alias, target, status, sw.ElapsedMilliseconds,
                isGeneration ? counts is null ? " · 未获得完整用量" : "" : " · 非生成接口");
            if (diagnosticsEnabled)
            {
                try
                {
                    var selected = conversationId.Length >= 20 ? conversationId[..20] : "missing";
                    var error = cancelled ? "cancelled" : failed ? "proxy_or_stream" : status >= 400 ? "http_error" : "none";
                    var protocol = isResponses ? "responses" : isChat ? "chat" : "other";
                    static string Count(long? count) => count?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "unknown";
                    LogStore.Instance.Diagnostic($"client={client} session_source={sessionSource} session_stat_sha256_20={selected} trace_present={hasTraceId} request_id_present={hasRequestId} protocol={protocol} mode={diagnosticMode} body_bytes={diagnosticBodyBytes} status={status} cancelled={cancelled} error_category={error} duration_ms={sw.ElapsedMilliseconds} response_stream={ctx.Response.ContentType?.StartsWith("text/event-stream", StringComparison.OrdinalIgnoreCase) == true} usage_present={counts is not null} input_tokens={Count(counts?.Input)} output_tokens={Count(counts?.Output)} {diagnosticDetails}");
                }
                catch (Exception) { }
            }
            // 展示名用映射名（alias），计价用真实名（target）——两列分开存，别把不同上游混在一起
            if (isGeneration)
                RecordUsage(route.Prefix, alias, target, usage, sw.ElapsedMilliseconds, status, conversationId, startedAt,
                            client, traceId, dialogId, dialogIdMissing, correlation);
        }
    }

    /// <summary>Chat Completions → Responses API 翻译转发</summary>
    private async Task<(string alias, string target, JsonObject? usage, bool failed)> TranslateChatAsync(HttpContext ctx, AppConfig cfg, RouteRule route, byte[] bodyBytes, Action<JsonObject?> capture)
    {
        var raw = Encoding.UTF8.GetString(bodyBytes);

        JsonObject? chat;
        try { chat = JsonNode.Parse(raw) as JsonObject; }
        catch
        {
            ctx.Response.StatusCode = 400;
            await ctx.Response.WriteAsync("{\"error\":{\"message\":\"请求体不是合法 JSON\"}}");
            return ("", "", null, false);
        }
        if (chat is null) { ctx.Response.StatusCode = 400; return ("", "", null, false); }

        var alias = chat["model"]?.GetValue<string>() ?? "";
        var target = ResolveModel(cfg, alias);
        var stream = chat["stream"]?.GetValue<bool>() ?? false;
        var wantUsage = chat["stream_options"]?["include_usage"]?.GetValue<bool>() ?? false;

        JsonObject body;
        try
        {
            body = Translator.BuildResponsesRequest(chat, target, cfg.MinOutputTokens, cfg.MaxOutputTokens);
        }
        catch (Exception ex)
        {
            ctx.Response.StatusCode = 400;
            ctx.Response.ContentType = "application/json; charset=utf-8";
            await ctx.Response.WriteAsync(new JsonObject
            {
                ["error"] = new JsonObject
                {
                    ["message"] = $"请求体无法转换成 Responses 格式：{ex.Message}",
                    ["type"] = "translate_error",
                },
            }.ToJsonString());
            LogStore.Instance.Error("翻译", "请求转换失败");
            return (alias, target, null, false);
        }
        var url = Combine(route.Upstream, "/v1/responses");

        var resp = await SendResponsesAsync(ctx, route, url, body);
        try
        {
        var status = (int)resp.StatusCode;

        // 该模型不支持 reasoning：只对本次请求去掉后重试一次
        if (status == 400 && body.ContainsKey("reasoning"))
        {
            var probe = await resp.Content.ReadAsStringAsync(ctx.RequestAborted);
            if (LooksLikeReasoningUnsupported(probe))
            {
                resp.Dispose();
                body.Remove("reasoning");
                LogStore.Instance.Info("翻译", "上游不支持思考参数，本次已去掉后重试");
                resp = await SendResponsesAsync(ctx, route, url, body);
                status = (int)resp.StatusCode;
            }
            else
            {
                // 不是这个原因，把已读出的错误体放回去，走原来的错误处理
                ctx.Response.StatusCode = status;
                ctx.Response.ContentType = "application/json; charset=utf-8";
                await ctx.Response.WriteAsync(probe);
                LogStore.Instance.Warn("上游", $"拒绝请求（HTTP {status}）");
                resp.Dispose();
                return (alias, target, null, false);
            }
        }

        if (status != 200)
        {
            var err = await resp.Content.ReadAsStringAsync(ctx.RequestAborted);
            if (status == 524)
                LogStore.Instance.Warn("上游", "HTTP 524：上游网关等待后端超时");
            ctx.Response.StatusCode = status;
            ctx.Response.ContentType = "application/json; charset=utf-8";
            await ctx.Response.WriteAsync(err);

            LogStore.Instance.Warn("上游", $"拒绝请求（HTTP {status}）");
            resp.Dispose();
            return (alias, target, null, false);
        }

        if (stream)
        {
            ctx.Response.StatusCode = 200;
            ctx.Response.ContentType = "text/event-stream; charset=utf-8";
            ctx.Response.Headers.CacheControl = "no-cache";
            ctx.Response.Headers["X-Accel-Buffering"] = "no";

            var output = ctx.Response.Body;
            var translator = new SseTranslator(alias, wantUsage, async s =>
            {
                var bytes = Encoding.UTF8.GetBytes(s);
                await output.WriteAsync(bytes, ctx.RequestAborted);
                await output.FlushAsync(ctx.RequestAborted);
            });

            await using var up = await resp.Content.ReadAsStreamAsync(ctx.RequestAborted);
            using var reader = new StreamReader(up, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, bufferSize: 8192, leaveOpen: true);
            var buffer = new char[8192];
            int read;
            try
            {
                while ((read = await reader.ReadAsync(buffer.AsMemory(), ctx.RequestAborted)) > 0)
                    await translator.FeedAsync(new string(buffer, 0, read));
                await translator.EndAsync();
            }
            finally { capture(translator.Usage); }
            if (translator.Failed)
                LogStore.Instance.Warn("上游", "流式响应失败或提前中断");
            resp.Dispose();
            return (alias, target, translator.Usage, translator.Failed);
        }
        else
        {
            var json = await resp.Content.ReadAsStringAsync(ctx.RequestAborted);
            JsonObject? parsed = null;
            try { parsed = JsonNode.Parse(json) as JsonObject; } catch { }
            capture(parsed?["usage"] as JsonObject);
            var outJson = parsed is null
                ? json
                : Translator.ToChatCompletion(parsed, alias).ToJsonString();

            ctx.Response.StatusCode = 200;
            ctx.Response.ContentType = "application/json; charset=utf-8";
            await ctx.Response.WriteAsync(outJson);
            resp.Dispose();
            return (alias, target, parsed?["usage"] as JsonObject, false);
        }
        }
        finally
        {
            resp.Dispose();
        }
    }

    /// <summary>原样透传（NewAPI 等中转）</summary>
    private async Task<bool> PassthroughAsync(HttpContext ctx, RouteRule route, string rest, byte[]? bodyOverride,
        Action<JsonObject?> capture, bool generation, bool responses)
    {
        var url = Combine(route.Upstream, rest) + ctx.Request.QueryString.Value;

        using var req = new HttpRequestMessage(new HttpMethod(ctx.Request.Method), url);
        var payload = Array.Empty<byte>();

        if (bodyOverride is not null || ctx.Request.ContentLength > 0 || ctx.Request.Headers.ContainsKey("Transfer-Encoding") || HttpMethods.IsPost(ctx.Request.Method))
        {
            payload = bodyOverride ?? await ReadBodyAsync(ctx);
            if (payload.Length > 0)
            {
                req.Content = new ByteArrayContent(payload);
                var ct = ctx.Request.ContentType ?? "application/json";
                req.Content.Headers.ContentType = MediaTypeHeaderValue.Parse(ct);
            }
        }

        CopyAuth(ctx, req, route);

        using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ctx.RequestAborted);

        ctx.Response.StatusCode = (int)resp.StatusCode;
        foreach (var h in resp.Headers)
            if (h.Key is not ("Transfer-Encoding" or "Connection"))
                ctx.Response.Headers[h.Key] = h.Value.ToArray();
        foreach (var h in resp.Content.Headers)
            if (h.Key is not ("Transfer-Encoding" or "Content-Length"))
                ctx.Response.Headers[h.Key] = h.Value.ToArray();
        if (resp.Content.Headers.ContentType?.MediaType?.Equals("text/event-stream", StringComparison.OrdinalIgnoreCase) == true)
        {
            ctx.Response.Headers.CacheControl = "no-cache";
            ctx.Response.Headers["X-Accel-Buffering"] = "no";
        }

        var mediaType = resp.Content.Headers.ContentType?.MediaType;
        var sse = string.Equals(mediaType, "text/event-stream", StringComparison.OrdinalIgnoreCase);
        var json = mediaType is null || mediaType.Equals("application/json", StringComparison.OrdinalIgnoreCase) || mediaType.EndsWith("+json", StringComparison.OrdinalIgnoreCase);
        using var sniffer = generation && resp.IsSuccessStatusCode && (sse || json) ? new UsageSniffer(sse, responses) : null;
        await using var up = await resp.Content.ReadAsStreamAsync(ctx.RequestAborted);
        var buffer = new byte[8192];
        try
        {
            int read;
            while ((read = await up.ReadAsync(buffer, ctx.RequestAborted)) > 0)
            {
                sniffer?.Feed(buffer.AsSpan(0, read));
                await ctx.Response.Body.WriteAsync(buffer.AsMemory(0, read), ctx.RequestAborted);
                if (sse) await ctx.Response.Body.FlushAsync(ctx.RequestAborted);
            }
            sniffer?.Complete();
        }
        finally { capture(sniffer?.Usage); }
        if (sniffer?.Failed == true) LogStore.Instance.Warn("上游", "生成响应失败或未收到完整结束事件");
        return sniffer?.Failed == true;
    }

    private static async Task<byte[]> ReadBodyAsync(HttpContext ctx)
    {
        using var ms = new MemoryStream();
        await ctx.Request.Body.CopyToAsync(ms, ctx.RequestAborted);
        return ms.ToArray();
    }

    private static string ReadModel(byte[] payload)
    {
        try
        {
            return JsonNode.Parse(System.Text.Encoding.UTF8.GetString(payload))?["model"]?.GetValue<string>() ?? "";
        }
        catch { return ""; }
    }

    /// <summary>
    /// 透传/改写模式下把请求体里的 model 换成映射后的真实模型名。
    /// 不做这一步，上游收到的是别名，会报「No available channel for model xxx」。
    /// </summary>
    private static byte[] ApplyModelMapping(byte[] payload, string target)
    {
        if (payload.Length == 0 || string.IsNullOrWhiteSpace(target)) return payload;

        try
        {
            if (JsonNode.Parse(Encoding.UTF8.GetString(payload)) is not JsonObject body) return payload;

            var current = body["model"]?.GetValue<string>();
            if (string.Equals(current, target, StringComparison.Ordinal)) return payload;

            body["model"] = target;
            return Encoding.UTF8.GetBytes(body.ToJsonString());
        }
        catch
        {
            return payload;
        }
    }

    /// <summary>
    /// rewrite 模式：只做参数兼容改写，仍走 /v1/chat/completions。
    /// 工具调用与思考档位在 chat/completions 上互斥，这里把思考压成 none 以保住工具。
    /// </summary>
    private static byte[] RewriteChatBody(byte[] payload, int minOutputTokens, int maxOutputTokens)
    {
        try
        {
            if (JsonNode.Parse(System.Text.Encoding.UTF8.GetString(payload)) is not JsonObject body) return payload;

            var hasTools = body["tools"] is JsonArray { Count: > 0 };
            if (hasTools && body["reasoning_effort"] is not null)
                body["reasoning_effort"] = "none";

            if (body["max_tokens"] is JsonNode mt)
            {
                body["max_completion_tokens"] ??= mt.DeepClone();
                body.Remove("max_tokens");
            }
            var floor = Math.Max(1, minOutputTokens);
            if (body["max_completion_tokens"] is JsonNode mct && mct.GetValue<int?>() is { } mv)
            {
                var clamped = Math.Max(floor, mv);
                if (maxOutputTokens > 0) clamped = Math.Min(clamped, maxOutputTokens);
                if (clamped != mv) body["max_completion_tokens"] = clamped;
            }

            return System.Text.Encoding.UTF8.GetBytes(body.ToJsonString());
        }
        catch { return payload; }
    }

    /// <summary>该请求用哪种模式：映射条目里单独指定过就听映射的，否则跟随路由。</summary>
    public static string ResolveMode(AppConfig cfg, string alias, RouteRule route)
    {
        var map = cfg.ModelMap.FirstOrDefault(m =>
            string.Equals((m.Alias ?? "").Trim(), (alias ?? "").Trim(), StringComparison.Ordinal));

        return string.IsNullOrWhiteSpace(map?.Mode) ? route.Mode : map!.Mode.Trim();
    }

    private async Task<HttpResponseMessage> SendResponsesAsync(HttpContext ctx, RouteRule route, string url, JsonObject body)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"),
        };
        CopyAuth(ctx, req, route);
        return await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ctx.RequestAborted);
    }

    private static bool LooksLikeReasoningUnsupported(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        var t = text.ToLowerInvariant();
        return t.Contains("reasoning")
               && (t.Contains("not supported") || t.Contains("unsupported"));
    }

    private static (string client, string session, string source, bool trace, bool request) IdentifyClient(
        HttpContext ctx, byte[]? payload, string? configuredClient)
    {
        var client = (configuredClient ?? "auto").Trim().ToLowerInvariant() switch
        {
            "workbuddy" => "workbuddy", "deepseek" or "harness" or "deepseek-harness" => "deepseek-harness",
            KimiCodeIdentity.Client => KimiCodeIdentity.Client, _ => "auto"
        };
        if (client == "auto")
        {
            var agent = ctx.Request.Headers.UserAgent.ToString();
            client = KimiCodeIdentity.Matches(ctx.Request.Headers) ? KimiCodeIdentity.Client
                : agent.Contains("workbuddy", StringComparison.OrdinalIgnoreCase) ? "workbuddy"
                : agent.Contains("deepseek", StringComparison.OrdinalIgnoreCase) && agent.Contains("harness", StringComparison.OrdinalIgnoreCase) ? "deepseek-harness" : "unknown";
        }
        if (client == KimiCodeIdentity.Client)
        {
            var (sessionId, source) = KimiCodeIdentity.Session(payload);
            return (client, sessionId, source, false, false);
        }

        var ids = ReadWorkBuddyIds(ctx, payload);
        var id = ids.Session.Valid ? ids.Session.Id : null;
        return (client, id is Guid session ? WorkBuddyLogEvidence.HashSession(session) : "",
            ids.Session.Valid ? ids.Session.Source : "conflict", ids.Trace.Present, ids.Request.Present);
    }

    private sealed class InboundId
    {
        public Guid? Id;
        public string Source = "none";
        public bool Present;
        public bool Valid = true;
        public bool OpaqueHeader;
        public void Add(string? text, string source)
        {
            Present = true;
            if ((!Guid.TryParseExact(text?.Trim(), "D", out var id) && !Guid.TryParseExact(text?.Trim(), "N", out id)) || id == Guid.Empty)
            {
                Valid = false;
                OpaqueHeader = source == "header" && !string.IsNullOrWhiteSpace(text);
                return;
            }
            if (Id is Guid first && first != id) Valid = false;
            if (Id is null) { Id = id; Source = source; }
        }
    }

    private static (InboundId Session, InboundId Trace, InboundId Request) ReadWorkBuddyIds(HttpContext ctx, byte[]? payload)
    {
        var session = new InboundId(); var trace = new InboundId(); var request = new InboundId();
        var fields = new[]
        {
            ("X-Conversation-ID", "conversationId", "conversation_id", session),
            ("X-Trace-ID", "traceId", "trace_id", trace),
            ("X-Conversation-Request-ID", "conversationRequestId", "conversation_request_id", request)
        };
        foreach (var (header, _, _, id) in fields)
            if (ctx.Request.Headers.TryGetValue(header, out var values))
            {
                if (values.Count != 1) { id.Present = true; id.Valid = false; }
                else id.Add(values[0], "header");
            }

        if (payload is { Length: > 0 })
        try
        {
            using var document = System.Text.Json.JsonDocument.Parse(payload);
            void ReadObject(System.Text.Json.JsonElement obj, string source)
            {
                if (obj.ValueKind != System.Text.Json.JsonValueKind.Object) return;
                var seen = new HashSet<InboundId>();
                var metadataSeen = false;
                foreach (var property in obj.EnumerateObject())
                {
                    if (source == "body" && property.NameEquals("metadata"))
                    {
                        if (metadataSeen) foreach (var (_, _, _, id) in fields) { id.Valid = false; id.OpaqueHeader = false; }
                        else ReadObject(property.Value, "metadata");
                        metadataSeen = true;
                        continue;
                    }
                    foreach (var (_, camel, snake, id) in fields)
                    {
                        if (!property.NameEquals(camel) && !property.NameEquals(snake)) continue;
                        if (!seen.Add(id)) id.Valid = false;
                        id.Add(property.Value.ValueKind == System.Text.Json.JsonValueKind.String ? property.Value.GetString() : null, source);
                        id.OpaqueHeader = false;
                    }
                }
            }
            ReadObject(document.RootElement, "body");
        }
        catch (System.Text.Json.JsonException)
        {
            foreach (var (_, _, _, id) in fields) { id.Valid = false; id.OpaqueHeader = false; }
        }
        return (session, trace, request);
    }

    // 会话识别只检查协议元数据。请求/trace 摘要使用本进程随机密钥，避免保存原始标识，
    // 也避免不同进程的历史 trace 被意外关联；它们是关联线索，不是已证明的用户轮次。
    private static readonly byte[] UsageIdentityKey = System.Security.Cryptography.RandomNumberGenerator.GetBytes(32);

    private static (string session, string parent, string request, string root, bool invalid) IdentifyWorkBuddyCorrelation(HttpContext ctx, byte[]? payload, string selectedSession)
    {
        bool invalid = false;
        Guid? Read(string name)
        {
            if (!ctx.Request.Headers.TryGetValue(name, out var values)) return null;
            if (values.Count != 1 || (!Guid.TryParseExact(values[0]?.Trim(), "D", out var id) &&
                !Guid.TryParseExact(values[0]?.Trim(), "N", out id)) || id == Guid.Empty)
            {
                invalid = true;
                return null;
            }
            return id;
        }
        var session = Read("X-Conversation-ID");
        var parent = Read("X-Parent-Conversation-ID");
        var request = Read("X-Conversation-Request-ID");
        var root = Read("X-Root-Request-ID");
        if (session is null || request is null || (parent is not null && root is null) ||
            (parent is null && root is not null && root != request) || (parent is not null && parent == session))
            invalid = true;
        if (session is not null)
        {
            var expected = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes("conversation:" + session.Value.ToString("D")))).ToLowerInvariant();
            if (expected != selectedSession) invalid = true;
            try
            {
                if (payload is { Length: > 0 })
                {
                    using var document = System.Text.Json.JsonDocument.Parse(payload);
                    if (document.RootElement.ValueKind != System.Text.Json.JsonValueKind.Object) invalid = true;
                    else
                    {
                        void CheckObject(System.Text.Json.JsonElement obj, bool top)
                        {
                            var seen = new HashSet<string>(StringComparer.Ordinal);
                            foreach (var property in obj.EnumerateObject())
                            {
                                if (top && property.Name == "metadata")
                                {
                                    if (!seen.Add("metadata") || property.Value.ValueKind != System.Text.Json.JsonValueKind.Object) invalid = true;
                                    else CheckObject(property.Value, false);
                                    continue;
                                }
                                var field = property.Name switch
                                {
                                    "conversationId" or "conversation_id" => "session",
                                    "parentConversationId" or "parent_conversation_id" => "parent",
                                    "conversationRequestId" or "conversation_request_id" => "request",
                                    "rootRequestId" or "root_request_id" => "root",
                                    _ => ""
                                };
                                if (field.Length == 0) continue;
                                if (!seen.Add(field)) invalid = true;
                                var expectedId = field switch { "session" => session, "parent" => parent, "request" => request, _ => root };
                                if (property.Value.ValueKind != System.Text.Json.JsonValueKind.String ||
                                    (!Guid.TryParseExact(property.Value.GetString()?.Trim(), "D", out var id) &&
                                     !Guid.TryParseExact(property.Value.GetString()?.Trim(), "N", out id)) ||
                                    expectedId is null || id != expectedId.Value) invalid = true;
                            }
                        }
                        CheckObject(document.RootElement, true);
                    }
                }
            }
            catch (System.Text.Json.JsonException) { invalid = true; }
        }
        string Digest(string domain, Guid? id) => id is null ? "" : Convert.ToHexString(
            System.Security.Cryptography.HMACSHA256.HashData(UsageIdentityKey, Encoding.UTF8.GetBytes(domain + ":" + id.Value.ToString("D")))).ToLowerInvariant();
        return (Digest("session", session), Digest("session", parent), Digest("dialog", request), Digest("dialog", root), invalid);
    }

    private static (string traceId, string dialogId, bool dialogIdMissing) IdentifyWorkBuddyTurn(HttpContext ctx, byte[]? payload)
    {
        var (conversation, trace, request) = ReadWorkBuddyIds(ctx, payload);
        if (!conversation.Valid || conversation.Id is null || !trace.Valid || (!request.Valid && !request.OpaqueHeader))
            return ("", "", false);
        static string Digest(string domain, Guid? id)
        {
            if (id is null) return "";
            var bytes = Encoding.UTF8.GetBytes(domain + ":" + id.Value.ToString("D"));
            return Convert.ToHexString(System.Security.Cryptography.HMACSHA256.HashData(UsageIdentityKey, bytes)).ToLowerInvariant();
        }
        return (Digest("trace", trace.Id), Digest("dialog", request.Id), !request.Present || request.OpaqueHeader);
    }

    // 仅在本进程生命周期内关联诊断标识，避免无密钥哈希被离线枚举。
    private static readonly byte[] DiagnosticKey = System.Security.Cryptography.RandomNumberGenerator.GetBytes(32);

    private static string DescribeIdentity(HttpContext ctx, byte[]? payload)
    {
        var fields = new List<string>();
        var sessions = new List<Guid>();
        void AddId(string location, string? text, bool conversation)
        {
            if (!Guid.TryParseExact(text?.Trim(), "D", out var id) && !Guid.TryParseExact(text?.Trim(), "N", out id)) return;
            if (conversation) sessions.Add(id);
            var hash = System.Security.Cryptography.HMACSHA256.HashData(DiagnosticKey, Encoding.UTF8.GetBytes(id.ToString("D")));
            fields.Add($"{location}={Convert.ToHexString(hash.AsSpan(0, 8)).ToLowerInvariant()}");
        }
        void Header(string name, string location, bool conversation)
        {
            if (ctx.Request.Headers.TryGetValue(name, out var values) && values.Count == 1)
                AddId(location, values[0], conversation);
        }
        Header("X-Conversation-ID", "header_conversation", true);
        Header("X-Trace-ID", "header_trace", false);
        Header("X-Conversation-Request-ID", "header_request", false);
        var requestStream = "unknown";
        var messageCount = -1;
        var toolCount = -1;
        try
        {
            if (payload is { Length: > 0 } && JsonNode.Parse(payload) is JsonObject body)
            {
                void ObjectFields(JsonObject? obj, string location)
                {
                    if (obj is null) return;
                    foreach (var (name, suffix, conversation) in new[] { ("conversationId", "conversation", true), ("traceId", "trace", false), ("conversationRequestId", "request", false) })
                        if (obj[name] is JsonValue value && value.TryGetValue<string>(out var text)) AddId(location + "_" + suffix, text, conversation);
                }
                ObjectFields(body, "body");
                ObjectFields(body["metadata"] as JsonObject, "metadata");
                if (body["stream"] is JsonValue stream && stream.TryGetValue<bool>(out var enabled)) requestStream = enabled ? "true" : "false";
                if (body["messages"] is JsonArray messages) messageCount = messages.Count;
                else if (body["input"] is JsonArray input) messageCount = input.Count;
                if (body["tools"] is JsonArray tools) toolCount = tools.Count;
            }
        }
        catch (System.Text.Json.JsonException) { }
        var agreement = sessions.Count < 2 ? "unknown" : sessions.Distinct().Count() == 1 ? "same" : "different";
        return $"id_digest=hmac_sha256_64_process phase=completed is_chat={HttpMethods.IsPost(ctx.Request.Method) && (ctx.Request.Path.Value?.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase) == true)} request_stream={requestStream} message_count={messageCount} tool_count={toolCount} conversation_agreement={agreement} {string.Join(" ", fields)}";
    }

    // 白名单固定生成，绝不把请求提供的名称或值直接写进日志。
    private static readonly (string Header, string Field)[] CorrelationNames =
    {
        ("X-Session-ID", "sessionId"), ("X-Conversation-ID", "conversationId"),
        ("X-Request-ID", "requestId"), ("X-Conversation-Request-ID", "conversationRequestId"),
        ("X-Trace-ID", "traceId"), ("X-Span-ID", "spanId"),
        ("X-Parent-ID", "parentId"), ("X-Parent-Session-ID", "parentSessionId"),
        ("X-Parent-Conversation-ID", "parentConversationId"), ("X-Parent-Request-ID", "parentRequestId"),
        ("X-Parent-Trace-ID", "parentTraceId"), ("X-Parent-Span-ID", "parentSpanId"),
        ("X-Root-ID", "rootId"), ("X-Root-Session-ID", "rootSessionId"),
        ("X-Root-Conversation-ID", "rootConversationId"), ("X-Root-Request-ID", "rootRequestId"),
        ("X-Root-Trace-ID", "rootTraceId"), ("X-Root-Span-ID", "rootSpanId"),
        ("X-Agent-ID", "agentId"), ("X-Parent-Agent-ID", "parentAgentId"), ("X-Root-Agent-ID", "rootAgentId"),
        ("X-Task-ID", "taskId"), ("X-Parent-Task-ID", "parentTaskId"), ("X-Root-Task-ID", "rootTaskId")
    };

    private static string DescribeCorrelation(HttpContext ctx, byte[]? payload)
    {
        var maxEntries = CorrelationNames.Length * 3;
        const int maxBody = 256 * 1024;
        var entries = new List<string>();
        var truncated = false;
        void Add(string location, string name, string type, int count, string? value)
        {
            if (entries.Count >= maxEntries) { truncated = true; return; }
            var digest = type == "string" && count == 1 ? "opaque" : "none";
            if (count == 1 && type == "string" && value is { Length: > 0 and <= 64 })
            {
                string? canonical = null;
                if (Guid.TryParseExact(value, "D", out var id) || Guid.TryParseExact(value, "N", out id))
                    canonical = id.ToString("D");
                if (canonical is not null)
                {
                    var bytes = Encoding.UTF8.GetBytes("correlation-id-v1:" + canonical);
                    digest = Convert.ToHexString(System.Security.Cryptography.HMACSHA256.HashData(DiagnosticKey, bytes).AsSpan(0, 12)).ToLowerInvariant();
                }
            }
            entries.Add($"{location}.{name}:{type}:{Math.Min(count, 999)}:{digest}");
        }
        foreach (var (header, field) in CorrelationNames)
            if (ctx.Request.Headers.TryGetValue(header, out var values))
                Add("header", field, values.Count == 1 && values[0] is not null ? "string" : "multi", values.Count, values.Count == 1 ? values[0] : null);

        var bodyState = payload is null ? "not_captured" : payload.Length == 0 ? "empty" : payload.Length > maxBody ? "too_large" : "invalid";
        var metadataState = "not_checked";
        if (payload is { Length: > 0 and <= maxBody })
        {
            try
            {
                using var doc = System.Text.Json.JsonDocument.Parse(payload, new System.Text.Json.JsonDocumentOptions { MaxDepth = 64 });
                if (doc.RootElement.ValueKind == System.Text.Json.JsonValueKind.Object)
                {
                    bodyState = "object";
                    void Collect(System.Text.Json.JsonElement obj, string location)
                    {
                        foreach (var (header, field) in CorrelationNames)
                        {
                            var snake = header[2..].Replace('-', '_').ToLowerInvariant();
                            var count = 0;
                            System.Text.Json.JsonElement first = default;
                            foreach (var property in obj.EnumerateObject())
                                if (property.NameEquals(field) || property.NameEquals(snake)) { if (count == 0) first = property.Value; count++; }
                            if (count == 0) continue;
                            var type = count > 1 ? "duplicate" : first.ValueKind switch
                            {
                                System.Text.Json.JsonValueKind.String => "string", System.Text.Json.JsonValueKind.Number => "number",
                                System.Text.Json.JsonValueKind.True or System.Text.Json.JsonValueKind.False => "boolean",
                                System.Text.Json.JsonValueKind.Null => "null", System.Text.Json.JsonValueKind.Object => "object",
                                System.Text.Json.JsonValueKind.Array => "array", _ => "other"
                            };
                            Add(location, field, type, count, type == "string" ? first.GetString() : null);
                        }
                    }
                    Collect(doc.RootElement, "body");
                    var metadataCount = 0;
                    System.Text.Json.JsonElement metadata = default;
                    foreach (var property in doc.RootElement.EnumerateObject())
                        if (property.NameEquals("metadata")) { if (metadataCount == 0) metadata = property.Value; metadataCount++; }
                    metadataState = metadataCount switch
                    {
                        0 => "missing",
                        > 1 => "duplicate",
                        _ => metadata.ValueKind switch
                        {
                            System.Text.Json.JsonValueKind.Object => "object",
                            System.Text.Json.JsonValueKind.Array => "array",
                            System.Text.Json.JsonValueKind.String => "string",
                            System.Text.Json.JsonValueKind.Number => "number",
                            System.Text.Json.JsonValueKind.True or System.Text.Json.JsonValueKind.False => "boolean",
                            System.Text.Json.JsonValueKind.Null => "null",
                            _ => "other"
                        }
                    };
                    if (metadataState == "object") Collect(metadata, "metadata");
                }
                else bodyState = "non_object";
            }
            catch (System.Text.Json.JsonException) { }
        }
        return $"correlation_v1={string.Join(",", entries)} correlation_body={bodyState} correlation_metadata={metadataState} correlation_scope=headers_allowlist_body_top_metadata_only correlation_unknown=not_checked correlation_digest_policy=uuid_only_opaque_skipped correlation_digest_scope=process_cross_location correlation_truncated={truncated}";
    }

    private static byte[] RequestChatUsage(byte[] payload, RouteRule route)
    {
        // 只为官方端点补默认选项；兼容上游未必支持它，不能为统计而导致请求失败。
        if (!Uri.TryCreate(route.Upstream, UriKind.Absolute, out var uri) || uri.Host != "api.openai.com" || uri.Scheme != "https") return payload;
        try
        {
            if (JsonNode.Parse(payload) is not JsonObject body || body["stream"] is not JsonValue flag || !flag.TryGetValue<bool>(out var stream) || !stream) return payload;
            if (body["stream_options"] is JsonObject options)
            {
                if (options.ContainsKey("include_usage")) return payload;
                options["include_usage"] = true;
            }
            else if (!body.ContainsKey("stream_options")) body["stream_options"] = new JsonObject { ["include_usage"] = true };
            else return payload;
            return Encoding.UTF8.GetBytes(body.ToJsonString());
        }
        catch (Exception ex) when (ex is System.Text.Json.JsonException or ArgumentException or InvalidOperationException) { return payload; }
    }

    internal static long? TokenCount(JsonNode? node)
    {
        if (node is not JsonValue value) return null;
        if (!value.TryGetValue<long>(out var count))
        {
            if (value.TryGetValue<int>(out var small)) count = small;
            else return null;
        }
        // 防止异常上游返回的数量溢出统计累计；不推测或四舍五入。
        return count is >= 0 and <= 1_000_000_000_000 ? count : null;
    }

    private static (long Input, long Output, long CacheRead, long CacheWrite)? ReadUsage(JsonObject? usage)
    {
        if (usage is null) return null;
        var responses = TokenCount(usage["input_tokens"]) is not null && TokenCount(usage["output_tokens"]) is not null;
        var prompt = TokenCount(usage[responses ? "input_tokens" : "prompt_tokens"]);
        var completion = TokenCount(usage[responses ? "output_tokens" : "completion_tokens"]);
        if (prompt is null || completion is null) return null;
        var details = usage[responses ? "input_tokens_details" : "prompt_tokens_details"] as JsonObject;
        var cacheRead = TokenCount(details?["cached_tokens"]) ?? TokenCount(usage["prompt_cache_hit_tokens"]) ?? TokenCount(usage["cache_read_input_tokens"]) ?? 0;
        var cacheWrite = TokenCount(details?["cache_write_tokens"]) ?? TokenCount(usage["cache_creation_input_tokens"]) ?? 0;
        cacheRead = Math.Min(prompt.Value, cacheRead);
        cacheWrite = Math.Min(prompt.Value - cacheRead, cacheWrite);
        return (prompt.Value, completion.Value, cacheRead, cacheWrite);
    }

    /// <summary>把 usage 记进统计。兼容 Responses（input/output）与 Chat（prompt/completion）两种形状。</summary>
    /// <param name="model">展示名：映射名（客户端填的别名），界面按它分组。</param>
    /// <param name="target">真实名：发给上游的模型名，计价用它。</param>
    private static void RecordUsage(string route, string model, string target, JsonObject? usage, long ms, int status,
                                    string conversationId, DateTime startedAt, string client, string traceId,
                                    string dialogId, bool dialogIdMissing,
                                    (string session, string parent, string request, string root, bool invalid) correlation)
    {
        var counts = ReadUsage(usage);
        var (prompt, completion, cacheRead, cacheWrite) = counts.GetValueOrDefault();
        UsageStats.Record(route, model, target, prompt, completion, cacheRead, cacheWrite, ms, status, conversationId, startedAt, client, traceId, dialogId, dialogIdMissing, correlation.session, correlation.parent, correlation.request, correlation.root, correlation.invalid, hasUsage: counts is not null);
    }

    private static void CopyAuth(HttpContext ctx, HttpRequestMessage req, RouteRule route)
    {
        if (ctx.Request.Headers.TryGetValue("User-Agent", out var userAgent))
            req.Headers.TryAddWithoutValidation("User-Agent", userAgent.ToArray());
        var authorization = ctx.Request.Headers.Authorization.ToString();
        if (!string.IsNullOrEmpty(route.ProtectedUpstreamKey))
        {
            var local = SecretProtection.Unprotect(route.ProtectedLocalKey);
            var upstream = SecretProtection.Unprotect(route.ProtectedUpstreamKey);
            if (!string.IsNullOrEmpty(local) && !string.Equals(authorization, "Bearer " + local, StringComparison.Ordinal))
                throw new InvalidOperationException("客户端 API Key 与此上游配置不匹配，已拒绝转发。");
            if (req.RequestUri is not { } destination || (destination.Scheme != Uri.UriSchemeHttps && !(destination.Scheme == Uri.UriSchemeHttp && destination.IsLoopback)))
                throw new InvalidOperationException("已配置上游密钥时只能使用 HTTPS 或本机 HTTP 地址。");
            authorization = "Bearer " + upstream;
        }
        if ((!string.IsNullOrEmpty(authorization) || ctx.Request.Headers.ContainsKey("OpenAI-Organization") || ctx.Request.Headers.ContainsKey("OpenAI-Project"))
            && (req.RequestUri is not { } uri || (uri.Scheme != Uri.UriSchemeHttps && !(uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback))))
            throw new InvalidOperationException("包含认证信息的请求只能发送至 HTTPS 或本机 HTTP 地址。");
        if (!string.IsNullOrEmpty(authorization))
            req.Headers.TryAddWithoutValidation("Authorization", authorization);
        if (ctx.Request.Headers.TryGetValue("OpenAI-Organization", out var org))
            req.Headers.TryAddWithoutValidation("OpenAI-Organization", org.ToString());
        if (ctx.Request.Headers.TryGetValue("OpenAI-Project", out var proj))
            req.Headers.TryAddWithoutValidation("OpenAI-Project", proj.ToString());
    }

    public static string ResolveModel(AppConfig cfg, string alias)
    {
        if (string.IsNullOrWhiteSpace(alias)) return alias;
        // 上游的模型名是区分大小写的，这里不能做不敏感匹配，否则 aa 会命中 AA 的规则
        var hit = cfg.ModelMap.FirstOrDefault(m =>
            string.Equals(m.Alias?.Trim(), alias, StringComparison.Ordinal));
        return string.IsNullOrWhiteSpace(hit?.Target) ? alias : hit!.Target.Trim();
    }

    private static string Combine(string baseUrl, string rest)
    {
        var b = (baseUrl ?? "").TrimEnd('/');
        var r = rest.StartsWith('/') ? rest : "/" + rest;
        if (r.StartsWith("/v1/") && b.EndsWith("/v1", StringComparison.OrdinalIgnoreCase))
            return b + r[3..];
        return b + r;
    }

    private static string Truncate(string s, int n) => s.Length <= n ? s : s[..n] + "…";

    // 只解析协议规定的位置；不会搜索模型输出内的同名字段。超过上限时仍原样转发。
    private sealed class UsageSniffer(bool sse, bool responses) : IDisposable
    {
        private const int MaxBytes = 8 * 1024 * 1024;
        private readonly MemoryStream _line = new();
        private readonly MemoryStream _data = new();
        private string _event = "";
        private bool _lineTooLong, _eventTooLong, _afterCr, _first = true, _hasData, _terminal;
        public JsonObject? Usage { get; private set; }
        public bool Failed { get; private set; }

        public void Feed(ReadOnlySpan<byte> bytes)
        {
            if (!sse) { Append(_data, bytes, ref _eventTooLong); return; }
            foreach (byte b in bytes)
            {
                if (_afterCr) { _afterCr = false; if (b == 10) continue; }
                if (b is 10 or 13) { EndLine(); _afterCr = b == 13; }
                else if (!_lineTooLong)
                {
                    if (_line.Length < MaxBytes) _line.WriteByte(b);
                    else { _lineTooLong = true; _line.SetLength(0); }
                }
            }
        }

        private static void Append(MemoryStream dest, ReadOnlySpan<byte> bytes, ref bool overflow)
        {
            if (overflow) return;
            if (dest.Length + bytes.Length > MaxBytes) { overflow = true; dest.SetLength(0); }
            else dest.Write(bytes);
        }

        private void EndLine()
        {
            var line = _line.GetBuffer().AsSpan(0, (int)_line.Length);
            if (_first && line.StartsWith(new byte[] { 239, 187, 191 })) line = line[3..];
            _first = false;
            if (_lineTooLong) _eventTooLong = true;
            else if (line.IsEmpty)
            {
                if (_hasData && !_eventTooLong) Inspect(_data.GetBuffer().AsSpan(0, (int)_data.Length));
                _data.SetLength(0);
                _hasData = _eventTooLong = false;
                _event = "";
            }
            else
            {
                var colon = line.IndexOf((byte)':');
                var key = colon < 0 ? line : line[..colon];
                var value = colon < 0 ? ReadOnlySpan<byte>.Empty : line[(colon + 1)..];
                if (!value.IsEmpty && value[0] == 32) value = value[1..];
                if (key.SequenceEqual("event"u8)) _event = value.Length <= 80 ? Encoding.UTF8.GetString(value) : "";
                if (key.SequenceEqual("data"u8))
                {
                    if (_hasData) Append(_data, "\n"u8, ref _eventTooLong);
                    Append(_data, value, ref _eventTooLong);
                    _hasData = true;
                }
            }
            _line.SetLength(0);
            _lineTooLong = false;
        }

        private void Inspect(ReadOnlySpan<byte> bytes)
        {
            if (bytes.SequenceEqual("[DONE]"u8)) return;
            try
            {
                if (JsonNode.Parse(bytes) is not JsonObject obj) { if (!sse) Failed = true; return; }
                var kind = obj["type"] is JsonValue type && type.TryGetValue<string>(out var name) ? name : _event;
                var response = sse && responses ? obj["response"] as JsonObject : obj;
                if (kind == "error" || obj["error"] is JsonObject) Failed = true;
                if (responses && sse)
                {
                    if (kind is not ("response.completed" or "response.incomplete" or "response.failed" or "error")) return;
                    _terminal = true;
                    if (kind == "response.failed") Failed = true;
                }
                if (responses && response?["status"] is JsonValue status && status.TryGetValue<string>(out var state) && state is "failed" or "cancelled") Failed = true;
                if (response?["usage"] is JsonObject usage && ReadUsage(usage) is not null) Usage = usage;
            }
            catch (Exception e) when (e is System.Text.Json.JsonException or ArgumentException or InvalidOperationException)
            { if (!sse) Failed = true; }
        }

        public void Complete()
        {
            if (sse)
            {
                // 未完成的 SSE 帧不作为用量证据。
                if (responses && !_terminal) Failed = true;
            }
            else if (!_eventTooLong && _data.Length > 0)
            {
                ReadOnlySpan<byte> bytes = _data.GetBuffer().AsSpan(0, (int)_data.Length);
                if (bytes.StartsWith(new byte[] { 239, 187, 191 })) bytes = bytes[3..];
                Inspect(bytes);
            }
        }

        public void Dispose() { _line.Dispose(); _data.Dispose(); }
    }
}
