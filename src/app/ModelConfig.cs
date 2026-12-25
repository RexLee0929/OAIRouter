using System.Text.Json.Serialization;

namespace OAIRouter;

/// <summary>
/// 模型配置：在模型库的基础上，为单个模型绑定上游、接口地址与能力开关。
/// 存在 config.json 的 ModelConfigs 里；界面由「模型配置」窗口维护。
/// </summary>
public sealed class ModelConfig
{
    /// <summary>模型名称（模型库里的名字，也可直接填写）</summary>
    public string Name { get; set; } = "";
    /// <summary>上游前缀（对应 RouteRule.Prefix）</summary>
    public string Route { get; set; } = "";
    /// <summary>接口地址；选择上游时按上游地址与模式自动填写</summary>
    public string Endpoint { get; set; } = "";
    /// <summary>自动模型映射（前缀模式）：把模型原名映射为「上游前缀-模型原名」。与 AutoVendor 互斥</summary>
    public bool AutoMap { get; set; }
    /// <summary>自动供应商（供应商模式）：把模型原名映射为「上游名称/模型原名」。与 AutoMap 互斥</summary>
    public bool AutoVendor { get; set; }
    public bool SupportsTools { get; set; } = true;
    public bool SupportsVision { get; set; }
    /// <summary>思考模式</summary>
    public bool Thinking { get; set; }
    /// <summary>仅思考模式（只在开启思考模式时有意义）</summary>
    public bool OnlyThinking { get; set; }
    /// <summary>允许关闭思考</summary>
    public bool AllowDisableThinking { get; set; } = true;
    /// <summary>默认思考强度：自动 / 低 / 中 / 高 / 超高 / 极致</summary>
    public string DefaultThinking { get; set; } = ModelConfigRules.ThinkingAuto;
    /// <summary>支持的思考强度（低 / 中 / 高 / 超高 / 极致）</summary>
    public string[] ThinkingLevels { get; set; } = { "低", "中", "高" };
    /// <summary>输入限制（token）；null 表示使用上游默认值</summary>
    public int? InputLimit { get; set; }
    /// <summary>输出限制（token）；null 表示使用上游默认值</summary>
    public int? OutputLimit { get; set; }

    /// <summary>深拷贝：窗口里改的是副本，点保存才写回配置。</summary>
    public ModelConfig Clone() => new()
    {
        Name = Name,
        Route = Route,
        Endpoint = Endpoint,
        AutoMap = AutoMap,
        AutoVendor = AutoVendor,
        SupportsTools = SupportsTools,
        SupportsVision = SupportsVision,
        Thinking = Thinking,
        OnlyThinking = OnlyThinking,
        AllowDisableThinking = AllowDisableThinking,
        DefaultThinking = DefaultThinking,
        ThinkingLevels = (ThinkingLevels ?? Array.Empty<string>()).ToArray(),
        InputLimit = InputLimit,
        OutputLimit = OutputLimit,
    };

    /// <summary>是否启用自动映射（两种模式二选一；旧配置同时为 true 时按供应商模式处理）。</summary>
    [JsonIgnore]
    public bool HasAutoMapping => AutoMap || AutoVendor;

    /// <summary>列表「映射类型」列：无映射 / 前缀-原名 / 供应商/原名。</summary>
    [JsonIgnore]
    public string MappingTypeText => AutoVendor ? "供应商/原名" : AutoMap ? "前缀-原名" : "无映射";

    [JsonIgnore]
    public string InputLimitText => InputLimit is int n && n > 0 ? NumberText.Count(n) : "以上游设置为准";

    [JsonIgnore]
    public string OutputLimitText => OutputLimit is int n && n > 0 ? NumberText.Count(n) : "以上游设置为准";

    /// <summary>能力摘要：工具 / 图片 / 思考（含仅思考、可关闭思考、强度）。</summary>
    [JsonIgnore]
    public string CapabilityText
    {
        get
        {
            var parts = new List<string>();
            if (SupportsTools) parts.Add("工具");
            if (SupportsVision) parts.Add("图片");
            if (Thinking)
            {
                var think = "思考";
                if (OnlyThinking) think += "·仅思考";
                if (AllowDisableThinking) think += "·可关闭";
                if (!string.IsNullOrWhiteSpace(DefaultThinking) && DefaultThinking != ModelConfigRules.ThinkingAuto)
                    think += $"·默认{DefaultThinking}";
                if (ThinkingLevels is { Length: > 0 }) think += $"（{string.Join("/", ThinkingLevels)}）";
                parts.Add(think);
            }
            return parts.Count == 0 ? "无" : string.Join(" · ", parts);
        }
    }
}

/// <summary>模型配置相关的取值与派生规则（默认思考强度、上下文预设、自动映射别名、接口地址）。</summary>
public static class ModelConfigRules
{
    public const string ThinkingAuto = "自动";

    public static readonly string[] ThinkingDefaults = { ThinkingAuto, "低", "中", "高", "超高", "极致" };
    public static readonly string[] ThinkingLevels = { "低", "中", "高", "超高", "极致" };

    /// <summary>输入限制预设：32K / 64K / 128K / 272,000 / 300K / 600K / 1M。</summary>
    public static readonly (string Label, int Value)[] InputPresets =
    {
        ("32K", 32000), ("64K", 64000), ("128K", 128000), ("272,000", 272000),
        ("300K", 300000), ("600K", 600000), ("1M", 1000000),
    };

    /// <summary>输出限制预设：8K / 16K / 32K / 64K / 128K。</summary>
    public static readonly (string Label, int Value)[] OutputPresets =
    {
        ("8K", 8000), ("16K", 16000), ("32K", 32000), ("64K", 64000), ("128K", 128000),
    };

    /// <summary>
    /// 自动映射的目标名（实际发给上游的模型名）：把模型原名映射为带前缀或供应商名的形式。
    /// 前缀模式「上游前缀-模型原名」；供应商模式「上游名称/模型原名」（上游名称为空时退回前缀）。
    /// </summary>
    public static string AutoMapTarget(string routePrefix, string routeName, string modelName, bool vendor)
    {
        var name = modelName.Trim();
        var prefix = routePrefix.Trim().Trim('/');
        if (!vendor) return $"{prefix}-{name}";
        var vendorName = string.IsNullOrWhiteSpace(routeName) ? prefix : routeName.Trim();
        return $"{vendorName}/{name}";
    }

    /// <summary>
    /// 程序内对该上游映射后的接口地址：本机监听地址 + 路由前缀 + /v1，
    /// 例如 http://127.0.0.1:8787/newapi/v1。客户端按这个地址把请求发给本程序，再由程序转发到上游。
    /// 前缀为空或 *（默认路由）时不带前缀段。
    /// </summary>
    public static string EndpointFor(RouteRule? route, int port)
    {
        if (route is null) return "";
        var prefix = (route.Prefix ?? "").Trim().Trim('/');
        var baseUrl = $"http://127.0.0.1:{port}";
        if (prefix.Length > 0 && prefix != "*") baseUrl += "/" + prefix;
        return baseUrl + "/v1";
    }
}

/// <summary>
/// 模型库与上游的对应关系：模型库中每个模型可以勾选若干上游（也可以不勾选）。
/// 模型配置选模型后按这里的对应关系自动选上游；模型映射的别名下拉按这里的对应关系分组。
/// </summary>
public static class ModelLibrary
{
    public static string NormalizePrefix(string? prefix) => (prefix ?? "").Trim().Trim('/');

    /// <summary>该模型勾选的上游前缀，按上游配置顺序返回；只保留仍然存在的上游。</summary>
    public static string[] RoutesFor(AppConfig cfg, string? modelName)
    {
        var name = (modelName ?? "").Trim();
        if (name.Length == 0 || cfg.ModelRoutes is null || cfg.ModelRoutes.Count == 0) return Array.Empty<string>();

        string[]? linked = null;
        if (!cfg.ModelRoutes.TryGetValue(name, out linked))
        {
            foreach (var pair in cfg.ModelRoutes)
            {
                if (!string.Equals(pair.Key, name, StringComparison.OrdinalIgnoreCase)) continue;
                linked = pair.Value;
                break;
            }
        }
        if (linked is null || linked.Length == 0) return Array.Empty<string>();

        var selected = new HashSet<string>(
            linked.Where(p => !string.IsNullOrWhiteSpace(p)).Select(NormalizePrefix),
            StringComparer.OrdinalIgnoreCase);
        return cfg.Routes
            .Select(r => NormalizePrefix(r.Prefix))
            .Where(p => p.Length > 0 && selected.Contains(p))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    /// <summary>写入模型勾选的上游；传空集合表示不限定上游（移除记录）。</summary>
    public static void SetRoutes(AppConfig cfg, string modelName, IEnumerable<string>? prefixes)
    {
        var name = (modelName ?? "").Trim();
        if (name.Length == 0) return;
        cfg.ModelRoutes ??= new();
        Remove(cfg, name);

        var list = (prefixes ?? Array.Empty<string>())
            .Select(NormalizePrefix)
            .Where(p => p.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (list.Length > 0) cfg.ModelRoutes[name] = list;
    }

    /// <summary>移除该模型的对应关系（模型从模型库删除时调用）。</summary>
    public static void Remove(AppConfig cfg, string modelName)
    {
        var name = (modelName ?? "").Trim();
        if (name.Length == 0 || cfg.ModelRoutes is null) return;
        foreach (var key in cfg.ModelRoutes.Keys
                     .Where(k => string.Equals(k, name, StringComparison.OrdinalIgnoreCase))
                     .ToArray())
            cfg.ModelRoutes.Remove(key);
    }
}
