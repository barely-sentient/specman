namespace Specman.Core.Ai;

/// <summary>
/// AI provider configuration, stored in .specman/ai.json. API keys are never
/// stored in this file: <see cref="ApiKeyEnv"/> names an environment variable
/// to read the key from. Environment variables override the file:
/// SPECMAN_AI_PROVIDER, SPECMAN_AI_MODEL, SPECMAN_AI_BASE_URL, SPECMAN_AI_API_KEY.
/// </summary>
public sealed class AiConfig
{
    public bool Enabled { get; set; } = true;
    /// <summary>ollama | opencode-go | opencode-zen | openai | openai-compatible | opencode-cli.
    /// Defaults to opencode-cli when `opencode` is on PATH (zero-config sign-in), else ollama.</summary>
    public string Provider { get; set; } = AiProviderFactory.IsOnPath("opencode") ? "opencode-cli" : "ollama";
    public string? Model { get; set; }
    public string? BaseUrl { get; set; }
    public string? ApiKeyEnv { get; set; }
    /// <summary>
    /// Optional API key stored directly in ai.json (convenient, but this file can be committed —
    /// prefer an environment variable; if you use this, gitignore .specman/ai.json).
    /// Precedence: SPECMAN_AI_API_KEY env &gt; this value &gt; env var named by ApiKeyEnv/preset.
    /// </summary>
    public string? ApiKey { get; set; }

    public static AiConfig Load(string rootDir)
    {
        var config = new AiConfig();
        var path = Path.Combine(rootDir, ".specman", "ai.json");
        if (File.Exists(path))
        {
            try
            {
                var parsed = System.Text.Json.JsonSerializer.Deserialize<AiConfig>(
                    File.ReadAllText(path), WorkspaceService.Options);
                if (parsed is not null) config = parsed;
            }
            catch (Exception) { /* malformed config: fall back to defaults/env */ }
        }

        if (Environment.GetEnvironmentVariable("SPECMAN_AI_ENABLED") is { } enabled)
            config.Enabled = !string.Equals(enabled, "false", StringComparison.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("SPECMAN_AI_PROVIDER")))
            config.Provider = Environment.GetEnvironmentVariable("SPECMAN_AI_PROVIDER")!;
        if (!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("SPECMAN_AI_MODEL")))
            config.Model = Environment.GetEnvironmentVariable("SPECMAN_AI_MODEL");
        if (!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("SPECMAN_AI_BASE_URL")))
            config.BaseUrl = Environment.GetEnvironmentVariable("SPECMAN_AI_BASE_URL");
        return config;
    }

    public void Save(string rootDir)
    {
        var path = Path.Combine(rootDir, ".specman", "ai.json");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, System.Text.Json.JsonSerializer.Serialize(this, WorkspaceService.Options));
        File.Move(tmp, path, overwrite: true);
    }

    /// <summary>Resolve the API key: SPECMAN_AI_API_KEY env, then ai.json apiKey, then the configured/preset env var name.</summary>
    public string? ResolveApiKey()
    {
        var direct = Environment.GetEnvironmentVariable("SPECMAN_AI_API_KEY");
        if (!string.IsNullOrWhiteSpace(direct)) return direct;
        if (!string.IsNullOrWhiteSpace(ApiKey)) return ApiKey;
        var envName = ApiKeyEnv ?? AiPresets.For(Provider).DefaultApiKeyEnv;
        if (string.IsNullOrWhiteSpace(envName)) return null;
        var value = Environment.GetEnvironmentVariable(envName);
        return string.IsNullOrWhiteSpace(value) ? null : value;
    }

    public string EffectiveBaseUrl()
    {
        var preset = AiPresets.For(Provider);
        return (string.IsNullOrWhiteSpace(BaseUrl) ? preset.BaseUrl : BaseUrl!.TrimEnd('/')) ?? "";
    }
}

public sealed class AiPreset
{
    public required string Name { get; init; }
    public string? BaseUrl { get; init; }
    public string? ModelsUrl { get; init; }
    public string? DefaultApiKeyEnv { get; init; }
    public bool IsOpenCodeGoFamily { get; init; }
    public string Guidance { get; init; } = "";
}

public static class AiPresets
{
    public static readonly IReadOnlyDictionary<string, AiPreset> All =
        new Dictionary<string, AiPreset>(StringComparer.OrdinalIgnoreCase)
        {
            ["ollama"] = new()
            {
                Name = "ollama", BaseUrl = "http://localhost:11434",
                DefaultApiKeyEnv = null,
                Guidance = "Run Ollama locally (https://ollama.com), pull a model (e.g. `ollama pull llama3.1`), and make sure it is serving on the base URL.",
            },
            ["opencode-go"] = new()
            {
                Name = "opencode-go", BaseUrl = "https://opencode.ai/inference/go/openai/v1",
                ModelsUrl = "https://opencode.ai/inference/go/v1/models",
                DefaultApiKeyEnv = "OPENCODE_API_KEY", IsOpenCodeGoFamily = true,
                Guidance = "OpenCode Go: create a personal API key in the OpenCode console and set OPENCODE_API_KEY in your environment.",
            },
            ["opencode-zen"] = new()
            {
                Name = "opencode-zen", BaseUrl = "https://opencode.ai/inference/openai/v1",
                ModelsUrl = "https://opencode.ai/inference/v1/models",
                DefaultApiKeyEnv = "OPENCODE_API_KEY", IsOpenCodeGoFamily = true,
                Guidance = "OpenCode Zen (Console pay-as-you-go): set OPENCODE_API_KEY from the OpenCode console.",
            },
            ["openai"] = new()
            {
                Name = "openai", BaseUrl = "https://api.openai.com/v1",
                DefaultApiKeyEnv = "OPENAI_API_KEY",
                Guidance = "Set OPENAI_API_KEY in your environment.",
            },
            ["openai-compatible"] = new()
            {
                Name = "openai-compatible", BaseUrl = null,
                Guidance = "Set baseUrl in ai.json (or SPECMAN_AI_BASE_URL) to any OpenAI-compatible endpoint, e.g. a local LM Studio / llama.cpp server, and apiKeyEnv if it needs a key.",
            },
            ["opencode-cli"] = new()
            {
                Name = "opencode-cli", BaseUrl = null,
                Guidance = "OpenCode CLI needs no API key: use the Sign in button (opens `opencode`, then /connect for browser OAuth) — credentials stay in OpenCode. Just make sure `opencode` is on PATH; free models work without signing in.",
            },
        };

    public static AiPreset For(string provider) =>
        All.TryGetValue(provider ?? "", out var preset)
            ? preset
            : throw new AiNotConfiguredException(
                $"Unknown AI provider '{provider}'. Known providers: {string.Join(", ", All.Keys)}.");
}

public sealed class AiNotConfiguredException : Exception
{
    public AiNotConfiguredException(string message) : base(message) { }
}

public sealed class AiProviderException : Exception
{
    public AiProviderException(string message) : base(message) { }
}
