using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;

namespace OAIRouter;

internal static class KimiCodeIdentity
{
    public const string Client = "kimi-code";
    const string MetadataHeader = "X-Msh-Client-Metadata";

    public static bool Matches(IHeaderDictionary headers)
    {
        var agent = headers.UserAgent.ToString();
        var slash = agent.IndexOf('/');
        if (slash > 0 && agent[..slash].ToLowerInvariant() is
            "kimi-code" or "kimi-code-cli" or "kimi-code-desktop" or "kimi-code-vscode" or "kimi-code-desktop-preview") return true;
        return headers.TryGetValue("X-Msh-Platform", out var platform) && platform.Count == 1 &&
            platform[0] is "kimi_code_cli" or "kimi_code_desktop" or "kimi_code_vscode";
    }

    public static (string Id, string Source) Session(byte[]? payload)
    {
        if (payload is not { Length: > 0 }) return ("", "none");
        try
        {
            using var doc = JsonDocument.Parse(payload);
            if (!ReadStrings(doc.RootElement, out var fields, "prompt_cache_key")) return ("", "conflict");
            if (!fields.TryGetValue("prompt_cache_key", out var value)) return ("", "none");
            if (!value.StartsWith("session_", StringComparison.Ordinal) || !TryId(value[8..], out var session))
                return ("", "none");
            return (ForSession(session), "body.cache_key");
        }
        catch (JsonException) { return ("", "none"); }
    }

    public static string Dialog(IHeaderDictionary headers, string session)
    {
        if (session.Length == 0 || !headers.TryGetValue(MetadataHeader, out var values) || values.Count != 1 ||
            values[0] is not { Length: > 0 and <= 4096 } json) return "";
        try
        {
            using var doc = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 8 });
            if (!ReadStrings(doc.RootElement, out var fields, "user_input_id", "agent_role", "turn_trigger", "step_reason", "parent_request_id") ||
                NormalizeInput(fields.GetValueOrDefault("user_input_id")) is not { } input ||
                fields.GetValueOrDefault("step_reason") is not ("turn_start" or "tool_results")) return "";
            var role = fields.GetValueOrDefault("agent_role");
            var trigger = fields.GetValueOrDefault("turn_trigger");
            // Kimi carries the previous user_input_id into background turns too. Require an attributable turn.
            var userTurn = role == "main" && trigger is "user" or "skill" or "plugin_command";
            var childTurn = role is "subagent" or "swarm_member" or "tower_worker" && trigger == "subagent_task" &&
                fields.GetValueOrDefault("parent_request_id") is { Length: > 0 };
            return userTurn || childTurn ? InputDialog(session, input) : "";
        }
        catch (JsonException) { return ""; }
    }

    internal static string ForSession(Guid session) => Digest("kimi-code:session:" + session.ToString("D"));

    internal static string ForWireTurn(string session, string? promptId, long turnId, long started) =>
        NormalizeInput(promptId) is { } input ? InputDialog(session, input) :
            Digest(FormattableString.Invariant($"kimi-code:wire-turn:{session}:{turnId}:{started}"));

    private static string InputDialog(string session, string input) => Digest("kimi-code:dialog:" + session + ":" + input);

    static bool ReadStrings(JsonElement obj, out Dictionary<string, string> fields, params string[] names)
    {
        fields = new(StringComparer.Ordinal);
        if (obj.ValueKind != JsonValueKind.Object) return false;
        foreach (var property in obj.EnumerateObject())
        {
            if (Array.IndexOf(names, property.Name) < 0) continue;
            if (property.Value.ValueKind != JsonValueKind.String || !fields.TryAdd(property.Name, property.Value.GetString()!)) return false;
        }
        return true;
    }

    static string? NormalizeInput(string? value)
    {
        if (TryId(value, out var guid)) return guid.ToString("D");
        if (value is null || !value.StartsWith("msg_", StringComparison.Ordinal)) return null;
        var suffix = value.AsSpan(4);
        // Desktop/Web use 16 random bytes (hex); print mode uses a ULID.
        if (suffix.Length == 32 && suffix.IndexOfAnyExcept("0123456789abcdefABCDEF") < 0) return value;
        if (suffix.Length == 26 && suffix[0] is >= '0' and <= '7' && suffix.IndexOfAnyExcept("0123456789ABCDEFGHJKMNPQRSTVWXYZ") < 0) return value;
        return null;
    }

    static bool TryId(string? value, out Guid id) =>
        (Guid.TryParseExact(value, "D", out id) || Guid.TryParseExact(value, "N", out id)) && id != Guid.Empty;

    static string Digest(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
}
