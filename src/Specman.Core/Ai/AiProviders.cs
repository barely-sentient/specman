using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Specman.Core.Ai;

public sealed record AiChatMessage(string Role, string Content);

public interface IAiProvider
{
    string Name { get; }
    Task<string> ChatAsync(IReadOnlyList<AiChatMessage> messages, CancellationToken ct = default);
    Task<IReadOnlyList<string>> ListModelsAsync(CancellationToken ct = default);
}

public interface IProcessRunner
{
    Task<string> RunAsync(string fileName, IReadOnlyList<string> arguments, string workingDirectory, CancellationToken ct = default);
}

public sealed class SystemProcessRunner : IProcessRunner
{
    /// <summary>
    /// Resolve a command name to something Process.Start can launch without a shell.
    /// Windows npm shims (.cmd/.ps1, e.g. the `opencode` npm package) cannot be started
    /// directly: .exe runs as-is, .ps1 runs via powershell -File, .cmd via cmd.exe /c.
    /// </summary>
    public static (string FileName, string[] PrefixArgs) Resolve(string fileName, IReadOnlyList<string> pathDirs, bool isWindows)
    {
        if (!isWindows || fileName.Contains('/') || fileName.Contains('\\'))
            return (fileName, Array.Empty<string>());

        foreach (var dir in pathDirs)
        {
            if (string.IsNullOrWhiteSpace(dir)) continue;
            var d = dir.Trim('"');
            var exe = Path.Combine(d, fileName + ".exe");
            if (File.Exists(exe)) return (exe, Array.Empty<string>());
            // npm installs of opencode put only .ps1/.cmd shims in the PATH dir, but the real
            // binary lives in node_modules — prefer it (no PowerShell argument mangling).
            if (fileName == "opencode")
            {
                var real = Path.Combine(d, "node_modules", "opencode-ai", "bin", "opencode.exe");
                if (File.Exists(real)) return (real, Array.Empty<string>());
            }
            var ps1 = Path.Combine(d, fileName + ".ps1");
            if (File.Exists(ps1)) return ("powershell", new[] { "-NoProfile", "-NonInteractive", "-File", ps1 });
            var cmd = Path.Combine(d, fileName + ".cmd");
            if (File.Exists(cmd))
            {
                var comSpec = Environment.GetEnvironmentVariable("ComSpec");
                return (string.IsNullOrWhiteSpace(comSpec) ? "cmd.exe" : comSpec, new[] { "/c", cmd });
            }
        }
        return (fileName, Array.Empty<string>());
    }

    public async Task<string> RunAsync(string fileName, IReadOnlyList<string> arguments, string workingDirectory, CancellationToken ct = default)
    {
        var pathDirs = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator);
        var (resolved, prefix) = Resolve(fileName, pathDirs, OperatingSystem.IsWindows());
        var psi = new ProcessStartInfo(resolved)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = workingDirectory,
        };
        foreach (var a in prefix) psi.ArgumentList.Add(a);
        foreach (var a in arguments) psi.ArgumentList.Add(a);
        Process proc;
        try { proc = Process.Start(psi) ?? throw new AiProviderException($"Could not start '{fileName}'."); }
        catch (Exception ex) when (ex is not AiProviderException)
        {
            throw new AiProviderException($"Could not start '{fileName}': {ex.Message} Is it installed and on PATH?");
        }
        using (proc)
        {
            var outTask = proc.StandardOutput.ReadToEndAsync(ct);
            var errTask = proc.StandardError.ReadToEndAsync(ct);
            try { await proc.WaitForExitAsync(ct); }
            catch (OperationCanceledException)
            {
                try { proc.Kill(entireProcessTree: true); } catch (Exception) { }
                throw new AiProviderException($"'{fileName}' timed out.");
            }
            var stdout = await outTask;
            var stderr = await errTask;
            if (proc.ExitCode != 0)
            {
                // opencode reports API errors as JSON events on stdout, not stderr — include both.
                var combined = (stdout + "\n" + stderr).Trim();
                var tail = combined.Length > 800 ? combined[^800..] : combined;
                throw new AiProviderException($"'{fileName}' exited {proc.ExitCode}: {tail}");
            }
            return stdout;
        }
    }
}

/// <summary>
/// One-click OpenCode sign-in: opens a terminal running `opencode`, where the user
/// signs in with /connect (browser OAuth for OpenCode Go/Zen). Credentials are stored
/// by OpenCode itself — Specman never sees or handles them. This is the frictionless
/// alternative to copying API keys into environment variables.
/// </summary>
public static class OpenCodeSignIn
{
    public const string ConsoleUrl = "https://opencode.ai/console";

    public const string Instructions =
        "1. Your browser should open OpenCode — sign in and click Allow.\n" +
        "2. In the terminal window, pick the OpenCode account option if asked (or run /connect there).\n" +
        "3. Come back here — Specman notices automatically. No keys to copy, ever. " +
        "Your password and credentials stay with OpenCode; Specman never sees them.\n" +
        "If nothing opened, run `opencode auth login` yourself and do the same. (Free models work too, no sign-in needed.)";

    /// <summary>Pure launch-plan selection (testable): (fileName, args) per OS. Runs the OAuth login directly.</summary>
    public static (string FileName, string[] Args) LaunchPlan(string os, IReadOnlyList<string> pathDirs)
    {
        switch (os)
        {
            case "windows":
                return ("powershell", new[] { "-NoProfile", "-Command", "opencode auth login -p opencode" });
            case "macos":
                return ("osascript", new[]
                {
                    "-e", "tell application \"Terminal\" to activate",
                    "-e", "tell application \"Terminal\" to do script \"opencode auth login -p opencode\"",
                });
            default:
            {
                foreach (var (bin, args) in new[]
                {
                    ("gnome-terminal", new[] { "--", "opencode", "auth", "login", "-p", "opencode" }),
                    ("konsole", new[] { "-e", "opencode", "auth", "login", "-p", "opencode" }),
                    ("xterm", new[] { "-e", "opencode", "auth", "login", "-p", "opencode" }),
                })
                {
                    if (pathDirs.Any(d => !string.IsNullOrWhiteSpace(d) && File.Exists(Path.Combine(d.Trim('"'), bin))))
                        return (bin, args);
                }
                return ("xterm", new[] { "-e", "opencode", "auth", "login", "-p", "opencode" });
            }
        }
    }

    /// <summary>Open the OpenCode console in the user's browser (where OAuth approval happens).</summary>
    public static bool TryOpenBrowser()
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                using var proc = Process.Start(new ProcessStartInfo(ConsoleUrl) { UseShellExecute = true });
                return proc is not null;
            }
            var (file, args) = OperatingSystem.IsMacOS() ? ("open", new[] { ConsoleUrl }) : ("xdg-open", new[] { ConsoleUrl });
            var psi = new ProcessStartInfo(file) { UseShellExecute = false, CreateNoWindow = true };
            foreach (var a in args) psi.ArgumentList.Add(a);
            using var p = Process.Start(psi);
            return p is not null;
        }
        catch (Exception)
        {
            return false;
        }
    }

    public static (bool Launched, bool BrowserOpened, string Instructions) TryLaunch()
    {
        if (string.Equals(Environment.GetEnvironmentVariable("SPECMAN_AI_DISABLE_EXTERNAL_LAUNCH"), "1", StringComparison.Ordinal))
            return (false, false, Instructions);

        var os = OperatingSystem.IsWindows() ? "windows" : OperatingSystem.IsMacOS() ? "macos" : "linux";
        var dirs = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator);
        var (file, args) = LaunchPlan(os, dirs);
        var launched = false;
        try
        {
            var psi = new ProcessStartInfo(file) { UseShellExecute = true, CreateNoWindow = false };
            foreach (var a in args) psi.ArgumentList.Add(a);
            using var proc = Process.Start(psi);
            launched = proc is not null;
        }
        catch (Exception) { }
        var browserOpened = TryOpenBrowser();
        return (launched, browserOpened, Instructions);
    }
}

/// <summary>Factory turning an <see cref="AiConfig"/> into a concrete provider.</summary>
public static class AiProviderFactory
{
    public static IAiProvider Create(AiConfig config, HttpClient? http = null, IProcessRunner? runner = null, string? workingDirectory = null)
    {
        var preset = AiPresets.For(config.Provider);
        var client = http ?? new HttpClient { Timeout = TimeSpan.FromMinutes(5) };
        var baseUrl = config.EffectiveBaseUrl();

        return config.Provider.ToLowerInvariant() switch
        {
            "ollama" => new OllamaProvider(client, baseUrl, config.Model),
            "opencode-cli" => new OpenCodeCliProvider(runner ?? new SystemProcessRunner(), config.Model, workingDirectory ?? Directory.GetCurrentDirectory()),
            "openai-compatible" when string.IsNullOrWhiteSpace(baseUrl) =>
                throw new AiNotConfiguredException(preset.Guidance),
            _ => new OpenAiCompatibleProvider(client, baseUrl, config.Model, config.ResolveApiKey(),
                preset.ModelsUrl, preset.IsOpenCodeGoFamily, config.Provider),
        };
    }

    public static bool IsOnPath(string binary)
    {
        var pathVar = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var dir in pathVar.Split(Path.PathSeparator))
        {
            if (string.IsNullOrWhiteSpace(dir)) continue;
            var candidate = Path.Combine(dir.Trim('"'), binary);
            if (File.Exists(candidate)) return true;
            if (OperatingSystem.IsWindows() && File.Exists(candidate + ".exe")) return true;
            if (OperatingSystem.IsWindows() && File.Exists(candidate + ".ps1")) return true;
            if (OperatingSystem.IsWindows() && File.Exists(candidate + ".cmd")) return true;
        }
        return false;
    }
}

internal static class AiHttp
{
    public static async Task<JsonElement> SendJsonAsync(HttpClient client, HttpMethod method, string url, object? body, string? apiKey, bool goFamily, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(method, url);
        req.Headers.UserAgent.ParseAdd("specman/1.0");
        if (goFamily)
            req.Headers.TryAddWithoutValidation("x-opencode-session", Environment.MachineName + "-specman");
        if (!string.IsNullOrWhiteSpace(apiKey))
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        if (body is not null)
            req.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");

        HttpResponseMessage res;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(150));
        try { res = await client.SendAsync(req, timeout.Token); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new AiProviderException($"Timed out after 150s calling {url}. Check the provider address (baseUrl) and that the service is running.");
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            throw new AiProviderException($"Could not reach AI provider at {url}: {ex.Message}");
        }
        using (res)
        {
            var text = await res.Content.ReadAsStringAsync(ct);
            if (!res.IsSuccessStatusCode)
            {
                var serverMessage = ExtractServerMessage(text) ?? (text.Length > 300 ? text[..300] : text);
                var hint = text.Contains("FreeUsageLimitError", StringComparison.OrdinalIgnoreCase)
                    ? " (Free direct-API quota exhausted for this account. Use a paid/Go model such as kimi-k3 on OpenCode Go, wait for the reset, or use the OpenCode CLI provider inside the app.)"
                    : "";
                throw new AiProviderException($"AI provider returned {(int)res.StatusCode} {res.ReasonPhrase}: {serverMessage}{hint}");
            }
            try { return JsonSerializer.Deserialize<JsonElement>(text); }
            catch (JsonException) { throw new AiProviderException($"AI provider returned a non-JSON response from {url}."); }
        }
    }

    /// <summary>Pull a human-readable message out of common provider error JSON shapes.</summary>
    public static string? ExtractServerMessage(string body)
    {
        try
        {
            var el = JsonSerializer.Deserialize<JsonElement>(body);
            return GetString(el, "error", "message")
                ?? GetString(el, "error", "data", "message")
                ?? GetString(el, "message");
        }
        catch (JsonException) { return null; }
    }

    public static string? GetString(JsonElement el, params string[] path)
    {
        var cur = el;
        foreach (var p in path)
        {
            if (cur.ValueKind != JsonValueKind.Object || !cur.TryGetProperty(p, out cur)) return null;
        }
        return cur.ValueKind == JsonValueKind.String ? cur.GetString() : null;
    }
}

/// <summary>Ollama native API: POST /api/chat, GET /api/tags.</summary>
public sealed class OllamaProvider : IAiProvider
{
    private readonly HttpClient _http;
    private readonly string _baseUrl;
    private readonly string? _model;

    public OllamaProvider(HttpClient http, string baseUrl, string? model)
    {
        _http = http; _baseUrl = baseUrl.TrimEnd('/'); _model = model;
    }

    public string Name => "ollama";

    public async Task<string> ChatAsync(IReadOnlyList<AiChatMessage> messages, CancellationToken ct = default)
    {
        var model = await ResolveModelAsync(ct);
        var body = new
        {
            model,
            stream = false,
            messages = messages.Select(m => new { role = m.Role, content = m.Content }).ToArray(),
        };
        var res = await AiHttp.SendJsonAsync(_http, HttpMethod.Post, $"{_baseUrl}/api/chat", body, null, false, ct);
        return AiHttp.GetString(res, "message", "content")
            ?? throw new AiProviderException("Ollama response had no message.content.");
    }

    public async Task<IReadOnlyList<string>> ListModelsAsync(CancellationToken ct = default)
    {
        var res = await AiHttp.SendJsonAsync(_http, HttpMethod.Get, $"{_baseUrl}/api/tags", null, null, false, ct);
        var models = new List<string>();
        if (res.TryGetProperty("models", out var arr))
            foreach (var m in arr.EnumerateArray())
            {
                var name = AiHttp.GetString(m, "name");
                if (!string.IsNullOrWhiteSpace(name)) models.Add(name);
            }
        return models;
    }

    private async Task<string> ResolveModelAsync(CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(_model)) return _model;
        var models = await ListModelsAsync(ct);
        return models.FirstOrDefault()
            ?? throw new AiNotConfiguredException("No model configured and Ollama has no pulled models. Run `ollama pull llama3.1` or set SPECMAN_AI_MODEL.");
    }
}

/// <summary>OpenAI-compatible chat completions (OpenAI, OpenCode Go/Zen, LM Studio, llama.cpp, …).</summary>
public sealed class OpenAiCompatibleProvider : IAiProvider
{
    private readonly HttpClient _http;
    private readonly string _baseUrl;
    private readonly string? _model;
    private readonly string? _apiKey;
    private readonly string? _modelsUrl;
    private readonly bool _goFamily;
    private readonly string _name;

    public OpenAiCompatibleProvider(HttpClient http, string baseUrl, string? model, string? apiKey, string? modelsUrl, bool goFamily, string name)
    {
        _http = http; _baseUrl = baseUrl.TrimEnd('/'); _model = NormalizeModel(model); _apiKey = apiKey;
        _modelsUrl = modelsUrl; _goFamily = goFamily; _name = name;
    }

    public string Name => _name;

    // Common mistypes + OpenCode CLI-style "opencode/<model>" prefixes that direct APIs reject.
    private static readonly Dictionary<string, string> ModelAliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["muse-ember-11-free"] = "muse-ember-1.1-free",
        ["muse-ember-1-1-free"] = "muse-ember-1.1-free",
        ["muse-ember-10-free"] = "muse-ember-1.0-free",
    };

    public static string? NormalizeModel(string? model)
    {
        if (string.IsNullOrWhiteSpace(model)) return model;
        var m = model.Trim();
        foreach (var prefix in new[] { "opencode-go/", "opencode/" })
            if (m.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) m = m[prefix.Length..];
        return ModelAliases.TryGetValue(m, out var alias) ? alias : m;
    }

    public async Task<string> ChatAsync(IReadOnlyList<AiChatMessage> messages, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(_model))
            throw new AiNotConfiguredException($"No model configured for provider '{_name}'. Set model in .specman/ai.json or SPECMAN_AI_MODEL (see GET /api/v1/ai/models).");
        var body = new
        {
            model = _model,
            stream = false,
            temperature = 0.2,
            messages = messages.Select(m => new { role = m.Role, content = m.Content }).ToArray(),
        };
        try
        {
            var res = await AiHttp.SendJsonAsync(_http, HttpMethod.Post, $"{_baseUrl}/chat/completions", body, _apiKey, _goFamily, ct);
            return ExtractContent(res) ?? throw new AiProviderException("Provider response had no choices[0].message.content.");
        }
        catch (AiProviderException ex) when (_baseUrl.Contains("/inference/go/", StringComparison.OrdinalIgnoreCase)
                                            && ex.Message.Contains("isn't included in OpenCode Go", StringComparison.OrdinalIgnoreCase))
        {
            // Zen-only models (e.g. muse-ember-1.1-free) aren't in the Go catalogue:
            // retry once against the Zen/Console endpoint with the same key.
            var zenBase = _baseUrl.Replace("/inference/go/openai/v1", "/inference/openai/v1", StringComparison.OrdinalIgnoreCase);
            if (zenBase == _baseUrl) throw;
            var res = await AiHttp.SendJsonAsync(_http, HttpMethod.Post, $"{zenBase}/chat/completions", body, _apiKey, _goFamily, ct);
            return ExtractContent(res) ?? throw new AiProviderException("Provider response had no choices[0].message.content.");
        }
    }

    private static string? ExtractContent(JsonElement res)
    {
        try
        {
            var content = res.GetProperty("choices")[0].GetProperty("message").GetProperty("content");
            if (content.ValueKind == JsonValueKind.String) return content.GetString();
            if (content.ValueKind == JsonValueKind.Array)
                return string.Concat(content.EnumerateArray()
                    .Select(p => p.TryGetProperty("text", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() : "")
                    .Where(s => !string.IsNullOrWhiteSpace(s)));
        }
        catch (Exception) { }
        return null;
    }

    public async Task<IReadOnlyList<string>> ListModelsAsync(CancellationToken ct = default)
    {
        var url = _modelsUrl ?? $"{_baseUrl}/models";
        var res = await AiHttp.SendJsonAsync(_http, HttpMethod.Get, url, null, _apiKey, _goFamily, ct);
        var models = new List<string>();
        if (res.TryGetProperty("data", out var arr))
            foreach (var m in arr.EnumerateArray())
            {
                var id = AiHttp.GetString(m, "id");
                if (!string.IsNullOrWhiteSpace(id)) models.Add(id);
            }
        return models;
    }
}

/// <summary>
/// Runs the locally installed OpenCode CLI headlessly (`opencode run`), reusing the
/// user's own OpenCode authentication — including an OpenCode Go subscription —
/// without Specman ever seeing a key.
/// </summary>
public sealed class OpenCodeCliProvider : IAiProvider
{
    private static readonly Regex ModelPattern = new("^[A-Za-z0-9][A-Za-z0-9._:/-]*$", RegexOptions.Compiled);
    private readonly IProcessRunner _runner;
    private readonly string? _model;
    public OpenCodeCliProvider(IProcessRunner runner, string? model, string workingDirectory)
    {
        // workingDirectory is accepted for compatibility but intentionally not used for runs:
        // ChatAsync/ListModelsAsync execute in a clean temp dir (see CleanWorkingDirectory).
        _ = workingDirectory;
        _runner = runner; _model = model;
    }

    public string Name => "opencode-cli";

    /// <summary>Choose a model that works out of the box: prefer free OpenCode models over the
    /// user's configured default (which may point at a dead local provider, e.g. Ollama not running).</summary>
    public static string? PickModel(IReadOnlyList<string> models) =>
        OrderedCandidates(models).FirstOrDefault();

    /// <summary>Models to try in order: big-pickle, then free models, then other opencode models.</summary>
    public static IReadOnlyList<string> OrderedCandidates(IReadOnlyList<string> models)
    {
        var ordered = new List<string>();
        void Add(string? m) { if (!string.IsNullOrWhiteSpace(m) && !ordered.Contains(m)) ordered.Add(m); }
        Add(models.FirstOrDefault(m => m == "opencode/big-pickle"));
        foreach (var m in models.Where(m => m.Contains("-free", StringComparison.OrdinalIgnoreCase))) Add(m);
        foreach (var m in models.Where(m => m.StartsWith("opencode/", StringComparison.OrdinalIgnoreCase))) Add(m);
        return ordered;
    }

    /// <summary>Extract OpenCode's own error message from its JSON event stream, if present.</summary>
    public static string? ExtractErrorDetail(string text)
    {
        foreach (var line in text.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var brace = line.IndexOf('{');
            if (brace < 0) continue;
            var trimmed = line[brace..].Trim();
            try
            {
                var el = JsonSerializer.Deserialize<JsonElement>(trimmed);
                if (AiHttp.GetString(el, "type") == "error")
                {
                    var msg = AiHttp.GetString(el, "error", "data", "message")
                        ?? AiHttp.GetString(el, "error", "message");
                    if (!string.IsNullOrWhiteSpace(msg)) return msg;
                }
            }
            catch (JsonException) { }
        }
        return null;
    }

    private string? _resolvedModel;

    private static string CleanWorkingDirectory()
    {
        // Run in an empty temp dir: no project opencode.json / MCP servers / plugins to stall or interfere.
        // Our prompt is fully self-contained, and global auth (~/.config/opencode) still applies.
        var dir = Path.Combine(Path.GetTempPath(), "specman-ai");
        Directory.CreateDirectory(dir);
        return dir;
    }

    public async Task<string> ChatAsync(IReadOnlyList<AiChatMessage> messages, CancellationToken ct = default)
    {
        if (!string.IsNullOrWhiteSpace(_model) && !ModelPattern.IsMatch(_model))
            throw new AiNotConfiguredException($"Invalid model name '{_model}'. Use provider/model form, e.g. opencode-go/kimi-k3.");

        var prompt = new StringBuilder();
        foreach (var m in messages)
        {
            if (m.Role == "system") prompt.AppendLine($"SYSTEM: {m.Content}\n");
            else if (m.Role == "assistant") prompt.AppendLine($"ASSISTANT: {m.Content}\n");
            else prompt.AppendLine(m.Content);
        }
        prompt.AppendLine("\nReply directly to the last user request. Do not modify any files; this is a read-only question.");

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(45));

        // Never inherit the user's default model blindly: it may point at a dead local
        // provider (e.g. Ollama not running) and retry forever. Auto-pick a free model.
        var candidates = new List<string>();
        if (!string.IsNullOrWhiteSpace(_model)) candidates.Add(_model);
        else if (_resolvedModel is not null) candidates.Add(_resolvedModel);
        else
        {
            var models = await ListModelsAsync(timeout.Token);
            candidates.AddRange(OrderedCandidates(models).Take(3));
            if (candidates.Count == 0)
                throw new AiNotConfiguredException("`opencode models` returned no models. Is OpenCode installed? Run `opencode models` in a terminal to check.");
        }

        AiProviderException? lastError = null;
        foreach (var model in candidates)
        {
            if (!ModelPattern.IsMatch(model))
                throw new AiNotConfiguredException($"OpenCode returned an unusable model name '{model}'.");
            var args = new List<string> { "run", "--format", "json", "--pure", "--model", model };
            args.Add(prompt.ToString().Trim());
            try
            {
                var stdout = await _runner.RunAsync("opencode", args, CleanWorkingDirectory(), timeout.Token);
                _resolvedModel = model;
                return ParseTextEvents(stdout);
            }
            catch (AiProviderException ex)
            {
                var detail = ExtractErrorDetail(ex.Message) ?? ex.Message;
                lastError = new AiProviderException(detail);
            }
        }

        var message = lastError?.Message ?? "All candidate models failed.";
        if (message.Contains("timed out", StringComparison.OrdinalIgnoreCase))
        {
            message += " (The OpenCode shared server may be busy with another session. For instant responses, switch AI settings to OpenCode Zen/Go with your API key instead of the CLI provider.)";
        }
        else if (message.Contains("can't call models", StringComparison.OrdinalIgnoreCase) ||
                 message.Contains("403", StringComparison.OrdinalIgnoreCase) ||
                 message.Contains("Invalid credential", StringComparison.OrdinalIgnoreCase) ||
                 message.Contains("Unexpected server error", StringComparison.OrdinalIgnoreCase))
        {
            message += " (Your stored OpenCode credential was rejected. Either remove it with `opencode auth logout` to use the free models, " +
                       "sign in again with Connect OpenCode, or switch AI settings to OpenCode Zen/Go and paste your API key there.)";
        }
        throw new AiProviderException(message);
    }

    public async Task<IReadOnlyList<string>> ListModelsAsync(CancellationToken ct = default)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(30));
            var output = await _runner.RunAsync("opencode", new[] { "models" }, CleanWorkingDirectory(), timeout.Token);
            return output
                .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Where(l => l.Contains('/'))
                .ToArray();
        }
        catch (Exception)
        {
            return Array.Empty<string>();
        }
    }

    /// <summary>Extract assistant text from `opencode run --format json` event lines (tolerant of shape drift).</summary>
    public static string ParseTextEvents(string stdout)
    {
        var sb = new StringBuilder();
        foreach (var line in stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var trimmed = line.Trim();
            if (!trimmed.StartsWith('{')) continue;
            try
            {
                var el = JsonSerializer.Deserialize<JsonElement>(trimmed);
                var type = AiHttp.GetString(el, "type");
                string? text = null;
                if (el.TryGetProperty("part", out var part))
                {
                    var partType = AiHttp.GetString(part, "type");
                    if (partType is null or "text") text = AiHttp.GetString(part, "text");
                }
                if (text is null && type == "text") text = AiHttp.GetString(el, "text");
                if (!string.IsNullOrEmpty(text)) sb.Append(text);
            }
            catch (JsonException) { /* skip non-JSON noise lines */ }
        }
        var result = sb.ToString().Trim();
        return result.Length > 0 ? result : stdout.Trim();
    }
}
