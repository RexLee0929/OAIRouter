using System.IO;
using System.Text.Json;

namespace OAIRouter;

internal static class KimiCodeWireEvidence
{
    private const int MaxLogs = 64;
    private const long MaxBytes = 64L * 1024 * 1024;
    private static readonly object Gate = new();
    private static string _root = "";
    private static DateTime _nextScan;
    private static Dictionary<string, string> _sessions = new(StringComparer.Ordinal);
    private static readonly Dictionary<string, CachedLog> Logs = new(StringComparer.OrdinalIgnoreCase);

    private sealed record CachedLog(long Length, DateTime LastWrite, List<Step> Entries);
    private sealed record Turn(long Id, long Started, string Dialog);
    private sealed record OpenStep(long Index, long Started, Sample? Usage = null, bool Ambiguous = false);
    private sealed record Sample(long Time, Tokens Tokens);
    private readonly record struct Tokens(long Input, long Output, long CacheRead);
    private sealed record Step(string Dialog, string Model, long Started, Sample Usage);

    internal static List<UsageRecord> Enrich(List<UsageRecord> records, string? home = null)
    {
        if (!records.Any(r => r.DialogId.Length == 0 && Eligible(r))) return records;
        home ??= Environment.GetEnvironmentVariable("KIMI_CODE_HOME");
        if (string.IsNullOrWhiteSpace(home))
            home = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".kimi-code");
        var root = Path.Combine(home, "sessions");
        var result = records.ToList();
        lock (Gate)
        {
            if (!string.Equals(root, _root, StringComparison.OrdinalIgnoreCase))
            {
                _root = root;
                _nextScan = default;
                Logs.Clear();
            }
            if (DateTime.UtcNow >= _nextScan)
            {
                _sessions = IndexSessions(root);
                _nextScan = DateTime.UtcNow.AddSeconds(5);
            }
            foreach (var group in records.Select((r, i) => (Record: r, Index: i)).Where(x => Eligible(x.Record)).GroupBy(x => x.Record.SessionId))
            {
                if (!group.Any(x => x.Record.DialogId.Length == 0) || !_sessions.TryGetValue(group.Key, out var path)) continue;
                var steps = Load(path, group.Key).ToLookup(s => s.Usage.Tokens);
                var matches = new List<(int Index, Step Step)>();
                var claims = new Dictionary<Step, int>(ReferenceEqualityComparer.Instance);
                foreach (var (record, index) in group)
                {
                    var started = new DateTimeOffset(record.StartedAt!.Value).ToUnixTimeMilliseconds();
                    var finished = new DateTimeOffset(record.Time).ToUnixTimeMilliseconds();
                    var candidates = steps[new Tokens(record.Prompt, record.Completion, record.CacheRead)].Where(s =>
                        (s.Model == record.Model || s.Model == record.Target) &&
                        started >= s.Started - 1000 && started <= s.Usage.Time && Math.Abs(finished - s.Usage.Time) <= 3000).ToList();
                    foreach (var step in candidates) claims[step] = claims.GetValueOrDefault(step) + 1;
                    if (candidates.Count == 1 && record.DialogId.Length == 0) matches.Add((index, candidates[0]));
                }
                foreach (var (index, step) in matches)
                    if (claims[step] == 1)
                        result[index] = LegacyUsageEvidence.WithRepair(records[index], group.Key, step.Dialog);
            }
        }
        return result;
    }

    private static bool Eligible(UsageRecord r) => r.Client == KimiCodeIdentity.Client && r.SessionId.Length == 64 &&
        r.StartedAt is not null && r.HasUsage != false && r.Status is >= 200 and < 300 && (r.Prompt > 0 || r.Completion > 0);

    private static Dictionary<string, string> IndexSessions(string root)
    {
        var options = new EnumerationOptions { IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint };
        var paths = new Dictionary<string, string>(StringComparer.Ordinal);
        var duplicates = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            foreach (var project in Directory.EnumerateDirectories(root, "wm_*", options))
                foreach (var session in Directory.EnumerateDirectories(project, "session_*", options))
                {
                    var name = Path.GetFileName(session);
                    if (name.Length != 44 || !Guid.TryParseExact(name[8..], "D", out var id) || id == Guid.Empty) continue;
                    var key = KimiCodeIdentity.ForSession(id);
                    if (!paths.TryAdd(key, Path.Combine(session, "agents", "main", "wire.jsonl"))) duplicates.Add(key);
                }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { }
        foreach (var key in duplicates) paths.Remove(key);
        return paths;
    }

    private static List<Step> Load(string path, string session)
    {
        try
        {
            var file = new FileInfo(path);
            if (!file.Exists || file.Length > MaxBytes || file.Attributes.HasFlag(FileAttributes.ReparsePoint)) return [];
            var length = file.Length;
            var lastWrite = file.LastWriteTimeUtc;
            if (Logs.TryGetValue(path, out var cached) && cached.Length == length && cached.LastWrite == lastWrite) return cached.Entries;
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var entries = ReadSteps(stream, session);
            if (Logs.Count >= MaxLogs && !Logs.ContainsKey(path)) Logs.Remove(Logs.Keys.First());
            Logs[path] = new(length, lastWrite, entries);
            return entries;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return []; }
    }

    private static List<Step> ReadSteps(Stream stream, string session)
    {
        var steps = new List<Step>();
        Turn? turn = null;
        OpenStep? open = null;
        using var reader = new StreamReader(stream);
        while (reader.ReadLine() is { } line)
        {
            try
            {
                using var doc = JsonDocument.Parse(line);
                var row = doc.RootElement;
                if (Text(row, "agentId") != "main" || !Number(row, "time", out var time) || time > 253402300799999L) continue;
                switch (Text(row, "type"))
                {
                    case "turn.prompt":
                        turn = null;
                        open = null;
                        if (row.TryGetProperty("origin", out var origin) && Text(origin, "kind") == "user" && Number(row, "turnId", out var turnId))
                            turn = new(turnId, time, KimiCodeIdentity.ForWireTurn(session, Text(row, "promptId"), turnId, time));
                        break;
                    case "turn.ended":
                    case "context.clear":
                    case "context.undo":
                        turn = null;
                        open = null;
                        break;
                    case "usage.record" when open is not null && Text(row, "usageScope") == "turn":
                        open = open.Usage is null && TryTokens(row, out var usage) && time >= open.Started
                            ? open with { Usage = new(time, usage) } : open with { Ambiguous = true };
                        break;
                    case "context.append_loop_event" when turn is not null && row.TryGetProperty("event", out var evt) &&
                        TurnNumber(evt, out var owner) && owner == turn.Id && Number(evt, "step", out var index):
                        switch (Text(evt, "type"))
                        {
                            case "step.begin":
                                open = time >= turn.Started ? new(index, time) : null;
                                break;
                            case "step.end":
                                if (open is { Usage: { } sample, Ambiguous: false } && open.Index == index && time >= sample.Time &&
                                    Text(evt, "model") is { Length: > 0 and <= 256 } model && TryTokens(evt, out var tokens) && tokens == sample.Tokens)
                                    steps.Add(new(turn.Dialog, model, open.Started, sample));
                                open = null;
                                break;
                        }
                        break;
                }
            }
            catch (JsonException) { open = null; }
        }
        return steps;
    }

    private static bool TryTokens(JsonElement row, out Tokens tokens)
    {
        tokens = default;
        if (!row.TryGetProperty("usage", out var u) || !Number(u, "inputOther", out var other) ||
            !Number(u, "output", out var output) || !Number(u, "inputCacheRead", out var read) ||
            !Number(u, "inputCacheCreation", out var write) || other > long.MaxValue - read || other + read > long.MaxValue - write) return false;
        tokens = new(other + read + write, output, read);
        return true;
    }

    private static bool TurnNumber(JsonElement evt, out long value) => Number(evt, "turnId", out value) ||
        long.TryParse(Text(evt, "turnId"), System.Globalization.NumberStyles.None,
            System.Globalization.CultureInfo.InvariantCulture, out value);

    private static bool Number(JsonElement obj, string name, out long value)
    {
        value = 0;
        return obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out value) && value >= 0;
    }

    private static string? Text(JsonElement obj, string name) => obj.ValueKind == JsonValueKind.Object &&
        obj.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
