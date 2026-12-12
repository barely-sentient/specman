using System.Text.Json;
using Specman.Core.Ai;

namespace Specman.Cli;

public sealed record SavoSkillInfo(string Name, string? Runtime, string? Pack, bool Installed);

/// <summary>
/// Polls the locally installed Savo CLI for available skills so the editor can offer
/// them as suggestions instead of making the user type skill names from memory.
/// Primary source: `savo skills fetch remote --json` (the SavoCLI org catalogue).
/// Fallback: `savo list --json` (already-installed skills). Results are cached briefly.
/// </summary>
public static class SavoSkillsService
{
    private static readonly object CacheLock = new();
    private static DateTimeOffset _cachedAt = DateTimeOffset.MinValue;
    private static IReadOnlyList<SavoSkillInfo>? _cache;

    public static async Task<IReadOnlyList<SavoSkillInfo>> ListAsync(CancellationToken ct = default)
    {
        lock (CacheLock)
        {
            if (_cache is not null && DateTimeOffset.UtcNow - _cachedAt < TimeSpan.FromMinutes(5))
                return _cache;
        }

        var runner = new SystemProcessRunner();
        IReadOnlyList<SavoSkillInfo> skills = Array.Empty<SavoSkillInfo>();
        string? lastError = null;

        foreach (var args in new[]
        {
            new[] { "skills", "fetch", "remote", "--json" },
            new[] { "list", "--json" },
        })
        {
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromSeconds(30));
                var output = await runner.RunAsync("savo", args, Directory.GetCurrentDirectory(), timeout.Token);
                skills = ParseOutput(output);
                if (skills.Count > 0) break;
            }
            catch (Exception ex)
            {
                lastError = ex.Message;
            }
        }

        if (skills.Count == 0)
            throw new AiProviderException(lastError is null
                ? "Savo CLI returned no skills. Run `savo skills fetch remote` in a terminal to check."
                : $"Could not poll skills from the Savo CLI: {lastError}");

        lock (CacheLock)
        {
            _cache = skills;
            _cachedAt = DateTimeOffset.UtcNow;
        }
        return skills;
    }

    /// <summary>Parse `savo skills fetch remote --json` (and tolerate `savo list --json` shapes).</summary>
    public static IReadOnlyList<SavoSkillInfo> ParseOutput(string json)
    {
        var results = new List<SavoSkillInfo>();
        JsonElement root;
        try { root = JsonSerializer.Deserialize<JsonElement>(json); }
        catch (JsonException) { return results; }

        var items = EnumerateSkillItems(root);
        foreach (var item in items)
        {
            var name = GetStr(item, "name") ?? GetStr(item, "Name");
            if (string.IsNullOrWhiteSpace(name)) continue;
            results.Add(new SavoSkillInfo(
                name,
                GetStr(item, "runtime") ?? GetStr(item, "Runtime"),
                GetStr(item, "pack") ?? GetStr(item, "Pack"),
                GetBool(item, "installed")));
        }
        return results.OrderBy(s => s.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static IEnumerable<JsonElement> EnumerateSkillItems(JsonElement root)
    {
        if (root.ValueKind == JsonValueKind.Array)
            return root.EnumerateArray();
        if (root.ValueKind == JsonValueKind.Object)
        {
            foreach (var key in new[] { "repositories", "skills", "items" })
            {
                if (root.TryGetProperty(key, out var arr) && arr.ValueKind == JsonValueKind.Array)
                    return arr.EnumerateArray();
            }
        }
        return Enumerable.Empty<JsonElement>();
    }

    private static string? GetStr(JsonElement el, string prop) =>
        el.ValueKind == JsonValueKind.Object && el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString()
            : null;

    private static bool GetBool(JsonElement el, string prop) =>
        el.ValueKind == JsonValueKind.Object && el.TryGetProperty(prop, out var v)
            && (v.ValueKind == JsonValueKind.True || (v.ValueKind == JsonValueKind.Array && v.GetArrayLength() > 0));
}
