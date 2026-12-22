using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using OAIRouter;

internal static class UsageFileRegression
{
    private static void InTempDirectory(Action<string> test)
    {
        var savedDirectory = AppContext.GetData("APP_CONTEXT_BASE_DIRECTORY");
        var savedHome = Environment.GetEnvironmentVariable("KIMI_CODE_HOME");
        var dir = Directory.CreateTempSubdirectory("OAIRouter-UsageRegression-").FullName;
        try
        {
            AppContext.SetData("APP_CONTEXT_BASE_DIRECTORY", dir);
            Environment.SetEnvironmentVariable("KIMI_CODE_HOME", Path.Combine(dir, "kimi"));
            test(dir);
        }
        finally
        {
            AppContext.SetData("APP_CONTEXT_BASE_DIRECTORY", savedDirectory);
            Environment.SetEnvironmentVariable("KIMI_CODE_HOME", savedHome);
            UsageStats.Load();
            Directory.Delete(dir, true);
        }
    }

    private static string Hash(string input) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(input)));

    internal static void Run(Action<bool, string> check) => InTempDirectory(dir =>
    {
        UsageStats.Load();
        var cfg = new AppConfig();
        var defaultPath = UsageStats.FilePath;
        const string sessionId = "session_4fc0fa86-f473-4bed-be7f-09380a44e629";
        const string promptId = "f7147850-a224-4a74-bfb8-ff071234cded";
        const string model = "test-model";
        var session = Hash("kimi-code:session:" + sessionId[8..]);
        var primary = Hash($"kimi-code:dialog:{session}:{promptId}");
        var wire = Path.Combine(dir, "kimi", "sessions", "wm_test", sessionId, "agents", "main", "wire.jsonl");
        Directory.CreateDirectory(Path.GetDirectoryName(wire)!);
        var lines = new List<string>();
        void Row(object value) => lines.Add(JsonSerializer.Serialize(value));
        var epoch = DateTimeOffset.Now.AddMinutes(-1).ToUnixTimeMilliseconds();
        static string Iso(long time) => DateTimeOffset.FromUnixTimeMilliseconds(time).ToLocalTime().ToString("O");
        void Record(long start, long end, int input, int output, int read, string dialog = "", string client = "kimi-code", string? sessionOverride = null, string m = model)
        {
            File.AppendAllText(defaultPath, JsonSerializer.Serialize(new {
                t = DateTimeOffset.FromUnixTimeMilliseconds(end).ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss"),
                startedAt = Iso(start), sessionId = sessionOverride ?? session, client, dialogId = dialog,
                m, p = input, c = output, cr = read, cw = 200, hasUsage = true,
            }) + "\n");
        }
        void Turn(int turnId, int count, string? id, string kind = "user", bool record = true)
        {
            var t = epoch + turnId * 50_000;
            Row(new { type = "turn.prompt", agentId = "main", time = t, turnId, promptId = id, origin = new { kind }, input = "fixture-private-text" });
            for (var step = 1; step <= count; step++)
            {
                var time = t + step * 5000;
                var usage = new { inputOther = 100 + turnId, output = step, inputCacheRead = 9, inputCacheCreation = 0 };
                var owner = turnId.ToString(System.Globalization.CultureInfo.InvariantCulture);
                Row(new { type = "context.append_loop_event", agentId = "main", time, @event = new { type = "step.begin", turnId = owner, step } });
                Row(new { type = "usage.record", agentId = "main", time = time + 1200, usageScope = "turn", usage });
                Row(new { type = "context.append_loop_event", agentId = "main", time = time + 1230, @event = new { type = "step.end", turnId = owner, step, model, usage } });
                if (record) Record(time + 10, time + 1150, 109 + turnId, step, 9, turnId == 1 && step == 1 ? primary : "");
            }
            Row(new { type = "turn.ended", agentId = "main", time = t + count * 5000 + 1250, turnId });
        }
        Turn(0, 0, null);
        Turn(1, 4, promptId);
        Turn(2, 4, null);
        File.WriteAllLines(wire, lines);
        var original = File.ReadAllText(defaultPath);
        UsageStats.Load();
        var group = UsageStats.GroupSessions(cfg, null).Single();
        var csv = UsageStats.ExportCsv(cfg);
        check(group.Total.Requests == 8 && group.Dialogs.Count == 2 && group.Dialogs.All(d => d.Requests == 4 && d.Id.Length != 0) &&
            group.Dialogs.Any(d => d.Id == primary) && group.Dialogs.Sum(d => d.Prompt) == group.Total.Prompt && group.Dialogs.Sum(d => d.Completion) == group.Total.Completion,
            "Kimi 两轮各四步：入站标识与本地记录兼容，缺 promptId 使用稳定轮次摘要");
        check(group.Dialogs.All(d => csv.Contains(d.Id)) && !csv.Contains("fixture-private-text") && !csv.Contains(promptId) &&
            File.ReadAllText(defaultPath) == original, "Kimi 会话与 CSV 的分轮一致，源文件及内容隐私保持不变");
        Record(epoch + 55_010, epoch + 56_150, 110, 1, 9);
        Turn(3, 1, null, "system");
        Record(epoch + 105_010, epoch + 106_150, 111, 1, 9, sessionOverride: new string('0', 64));
        Record(epoch + 105_010, epoch + 106_150, 111, 1, 9, m: "wrong-model");
        File.WriteAllLines(wire, lines);
        UsageStats.Load();
        var groups = UsageStats.GroupSessions(cfg, null);
        check(groups.Single(g => g.Id == session).Dialogs.Single(d => d.Id == "").Requests == 3 && groups.Single(g => g.Id != session).Dialogs.Single().Id == "",
            "Kimi 遇到重复证据、后台、模型不符、其他会话时保留未识别");
        var before = UsageStats.Summary(cfg);
        UsageStats.SaveRepairs(new() { ["fixture"] = new("session", "dialog") });
        var repairsPath = Path.Combine(dir, "usage-repairs.json");
        UsageStats.CreateUsageFile();
        var created = UsageStats.ActiveFile;
        var createdPath = UsageStats.FilePath;
        check(UsageStats.PreviousFile == "usage.jsonl" && UsageStats.Summary(cfg).Requests == 0 && UsageStats.AvailableFiles().Contains(created) &&
            File.Exists(createdPath) && UsageStats.ReadRepairs().Count == 0 && UsageStats.ExportCsv(cfg).Split('\n').Length == 2,
            "新文件在下拉列表中，统计、CSV、修复数据独立");
        UsageStats.Record("route", "new-model", "new-target", 50, 5, 0, 0, 10, 200, hasUsage: true);
        UsageStats.Load();
        check(UsageStats.ActiveFile == created && UsageStats.PreviousFile == "usage.jsonl" && UsageStats.Summary(cfg).Requests == 1 &&
            UsageStats.KnownModels().SequenceEqual(new[] { "new-target" }), "加载后恢复新文件、上一个文件及新用量");
        UsageStats.SwitchToPreviousUsageFile();
        check(UsageStats.FilePath == defaultPath && UsageStats.Summary(cfg) == before && UsageStats.ReadRepairs().ContainsKey("fixture"), "切回后恢复原统计与修复数据");
        UsageStats.SwitchUsageFile(created);
        static bool Rejected(Action action)
        {
            try { action(); return false; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return true; }
        }
        var stateFile = Path.Combine(dir, "usage-selection.json");
        using (File.Open(stateFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            check(Rejected(UsageStats.SwitchToPreviousUsageFile) && UsageStats.ActiveFile == created && UsageStats.Summary(cfg).Requests == 1,
                "状态文件写入失败时保留活动文件和统计");
        check(Rejected(() => UsageStats.SwitchUsageFile("../usage.jsonl")), "统计文件选择拒绝其他路径");
        UsageStats.Clear();
        check(File.ReadAllText(createdPath).Length == 0 && File.Exists(repairsPath) && UsageStats.Summary(cfg).Requests == 0,
            "重置只清空当前文件");
        UsageStats.SwitchToPreviousUsageFile();
        File.Delete(createdPath);
        check(Rejected(UsageStats.SwitchToPreviousUsageFile) && UsageStats.Summary(cfg) == before, "上一个文件丢失时继续保留当前统计");
    });

    internal static int RunSnapshot(Action<bool, string> check)
    {
        try
        {
            var usage = Environment.GetEnvironmentVariable("OAIR_USAGE_SNAPSHOT") ?? throw new IOException("请提供隔离的统计副本。");
            var home = Environment.GetEnvironmentVariable("KIMI_CODE_HOME");
            InTempDirectory(_ =>
            {
                Environment.SetEnvironmentVariable("KIMI_CODE_HOME", home);
                File.Copy(usage, UsageStats.FilePath);
                var cfg = new AppConfig();
                UsageStats.Load();
                var groups = UsageStats.GroupSessions(cfg, null);
                check(groups.Count == 2 && groups.All(g => g.Total.Key.Contains("Kimi Code")), "截图样本中的两组 Kimi 会话均已识别");
                var first = groups.Single(g => g.Total.Requests == 8);
                check(first.Total.Prompt == 137488 && first.Total.Completion == 4472 && first.Dialogs.Count == 2 &&
                    first.Dialogs.All(d => d.Id.Length != 0 && d.Requests == 4) && first.Dialogs.Select(d => d.Prompt).Order().SequenceEqual(new long[] { 59810, 77678 }),
                    $"截图实际用量恢复为两轮，各 4 次；输入 137488、输出 4472（实际分轮：{string.Join(" / ", first.Dialogs.Select(d => $"{d.Id.Length}:{d.Requests}:{d.Prompt}:{d.Completion}"))}）");
                check(groups.Single(g => g.Total.Requests == 1).Dialogs.Single().Id.Length != 0, "截图另一会话的单次请求归入独立用户轮次");
                var csv = UsageStats.ExportCsv(cfg);
                check(groups.SelectMany(g => g.Dialogs).All(d => csv.Contains(d.Id)) && File.ReadAllText(UsageStats.FilePath) == File.ReadAllText(usage),
                    "历史记录实际导出的轮次与界面数据一致，统计源文件保持原样");
            });
            return 0;
        }
        catch (Exception ex) { Console.Error.WriteLine(ex); return 1; }
    }
}
