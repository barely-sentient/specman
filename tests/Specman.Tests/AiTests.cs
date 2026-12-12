using System.Net;
using System.Text;
using Specman.Core;
using Specman.Core.Ai;
using Xunit;

namespace Specman.Tests;

public class AiTests
{
    private sealed class StubHandler : HttpMessageHandler
    {
        public required Func<HttpRequestMessage, string> Responder { get; init; }
        public List<HttpRequestMessage> Requests { get; } = new();
        public List<string> Bodies { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            Bodies.Add(request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken));
            var body = Responder(request);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
            };
        }
    }

    private static RequirementNode SampleReq() => new()
    {
        Id = "USR-001",
        Title = "Users can register",
        Description = "Register with email.",
        AcceptanceCriteria = new() { new AcceptanceCriterion { Id = "USR-001-A", Description = "Valid registration creates account" } },
    };

    [Fact]
    public async Task OllamaProvider_ChatAndModels()
    {
        var handler = new StubHandler
        {
            Responder = req => req.RequestUri!.AbsolutePath.Contains("tags")
                ? """{"models":[{"name":"llama3.1"},{"name":"qwen2.5"}]}"""
                : """{"message":{"role":"assistant","content":"hello from ollama"}}""",
        };
        using var http = new HttpClient(handler);
        var provider = new OllamaProvider(http, "http://localhost:11434", "llama3.1");

        var reply = await provider.ChatAsync(new[] { new AiChatMessage("user", "hi") });
        Assert.Equal("hello from ollama", reply);
        Assert.Contains("llama3.1", handler.Bodies[0]);
        Assert.EndsWith("/api/chat", handler.Requests[0].RequestUri!.AbsolutePath);

        var models = await provider.ListModelsAsync();
        Assert.Equal(new[] { "llama3.1", "qwen2.5" }, models);
    }

    [Fact]
    public async Task OllamaProvider_PicksFirstModelWhenUnconfigured()
    {
        var handler = new StubHandler
        {
            Responder = req => req.RequestUri!.AbsolutePath.Contains("tags")
                ? """{"models":[{"name":"only-model"}]}"""
                : """{"message":{"content":"ok"}}""",
        };
        using var http = new HttpClient(handler);
        var provider = new OllamaProvider(http, "http://localhost:11434/", null);
        await provider.ChatAsync(new[] { new AiChatMessage("user", "hi") });
        Assert.Contains("only-model", handler.Bodies[1]);
    }

    [Fact]
    public async Task OpenAiCompatible_SendsAuthAndParsesChoices()
    {
        var handler = new StubHandler
        {
            Responder = _ => """{"choices":[{"message":{"content":"structured"}}]}""",
        };
        using var http = new HttpClient(handler);
        var provider = new OpenAiCompatibleProvider(http, "https://opencode.ai/inference/go/openai/v1",
            "kimi-k3", apiKey: "secret-key", modelsUrl: null, goFamily: true, name: "opencode-go");

        var reply = await provider.ChatAsync(new[] { new AiChatMessage("user", "hi") });
        Assert.Equal("structured", reply);
        var req = handler.Requests[0];
        Assert.Equal("Bearer", req.Headers.Authorization?.Scheme);
        Assert.Equal("secret-key", req.Headers.Authorization?.Parameter);
        Assert.True(req.Headers.Contains("x-opencode-session"));
        Assert.StartsWith("specman/", req.Headers.UserAgent.ToString());
    }

    [Fact]
    public void Presets_HaveExpectedEndpoints()
    {
        Assert.Equal("http://localhost:11434", AiPresets.For("ollama").BaseUrl);
        Assert.Equal("https://opencode.ai/inference/go/openai/v1", AiPresets.For("opencode-go").BaseUrl);
        Assert.Equal("https://opencode.ai/inference/go/v1/models", AiPresets.For("opencode-go").ModelsUrl);
        Assert.Equal("OPENCODE_API_KEY", AiPresets.For("opencode-zen").DefaultApiKeyEnv);
        Assert.Throws<AiNotConfiguredException>(() => AiPresets.For("nope"));
    }

    private sealed class FakeRunner : IProcessRunner
    {
        public required string Output { get; init; }
        public List<string> LastArgs { get; private set; } = new();

        public Task<string> RunAsync(string fileName, IReadOnlyList<string> arguments, string workingDirectory, CancellationToken ct = default)
        {
            LastArgs = arguments.ToList();
            return Task.FromResult(Output);
        }
    }

    [Fact]
    public async Task OpenCodeCliProvider_ParsesJsonEventsAndPassesModel()
    {
        var runner = new FakeRunner
        {
            Output = """
                {"type":"step_start","sessionID":"x"}
                {"type":"text","part":{"type":"text","text":"Hello "}}
                {"type":"text","part":{"type":"text","text":"world"}}
                not json noise
                """,
        };
        var provider = new OpenCodeCliProvider(runner, "opencode-go/kimi-k3", Directory.GetCurrentDirectory());
        var reply = await provider.ChatAsync(new[]
        {
            new AiChatMessage("system", "Be brief."),
            new AiChatMessage("user", "Say hello"),
        });
        Assert.Equal("Hello world", reply);
        Assert.Contains("run", runner.LastArgs);
        Assert.Contains("--format", runner.LastArgs);
        Assert.Contains("opencode-go/kimi-k3", runner.LastArgs);
        Assert.Contains(runner.LastArgs, a => a.Contains("Say hello"));
    }

    [Fact]
    public async Task OpenCodeCliProvider_RejectsFlagLikeModel()
    {
        var runner = new FakeRunner { Output = "" };
        var provider = new OpenCodeCliProvider(runner, "--evil", Directory.GetCurrentDirectory());
        await Assert.ThrowsAsync<AiNotConfiguredException>(
            () => provider.ChatAsync(new[] { new AiChatMessage("user", "x") }));
    }

    private sealed class FakeAiProvider : IAiProvider
    {
        public required string Reply { get; init; }
        public string Name => "fake";
        public Task<string> ChatAsync(IReadOnlyList<AiChatMessage> messages, CancellationToken ct = default) => Task.FromResult(Reply);
        public Task<IReadOnlyList<string>> ListModelsAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<string>>(new[] { "fake-model" });
    }

    private static (Specman.Core.WorkspaceService Ws, SpecDocument Doc) SeededWorkspace(TempWorkspace tmp)
    {
        var ws = new WorkspaceService(tmp.Root);
        ws.Init();
        var doc = ws.CreateSpec("User Management");
        ((GroupNode)doc.Nodes[0]).Children.Add(SampleReq());
        ws.SaveSpec(doc);
        return (ws, doc);
    }

    [Fact]
    public async Task SuggestCriteria_ParsesFencedJson()
    {
        using var tmp = new TempWorkspace();
        var (ws, doc) = SeededWorkspace(tmp);
        var ai = new AiService(ws, new FakeAiProvider
        {
            Reply = "Here you go:\n```json\n{\"criteria\":[\"Empty email is rejected\",\"Weak password is rejected\"]}\n```",
        });
        var criteria = await ai.SuggestCriteriaAsync(doc.Id, "USR-001");
        Assert.Equal(2, criteria.Count);
        Assert.Equal("Empty email is rejected", criteria[0]);
    }

    [Fact]
    public async Task DraftRequirement_ParsesFields()
    {
        using var tmp = new TempWorkspace();
        var (ws, doc) = SeededWorkspace(tmp);
        var ai = new AiService(ws, new FakeAiProvider
        {
            Reply = """{"title":"Reset password","description":"Via emailed link.","criteria":["Link expires in 30 minutes"]}""",
        });
        var draft = await ai.DraftRequirementAsync("users can reset password", doc.Id);
        Assert.Equal("Reset password", draft.Title);
        Assert.Single(draft.Criteria);
    }

    [Fact]
    public async Task SuggestProjectRules_ParsesJson()
    {
        using var tmp = new TempWorkspace();
        var (ws, doc) = SeededWorkspace(tmp);
        var ai = new AiService(ws, new FakeAiProvider
        {
            Reply = """{"runtimes":[".NET 10"],"libraries":["EF Core"],"tools":["Docker"],"skills":["dotnet-http"],"notes":"Minimal APIs."}""",
        });
        var rules = await ai.SuggestProjectRulesAsync(doc.Id);
        Assert.Equal(new[] { ".NET 10" }, rules.Runtimes);
        Assert.Equal(new[] { "dotnet-http" }, rules.Skills);
        Assert.Equal("Minimal APIs.", rules.Notes);
    }

    [Fact]
    public async Task SuggestRequirementsForGroup_ParsesJson()
    {
        using var tmp = new TempWorkspace();
        var (ws, doc) = SeededWorkspace(tmp);
        var groupId = doc.Nodes[0].Id;
        var ai = new AiService(ws, new FakeAiProvider
        {
            Reply = """{"requirements":[{"title":"Users can log in","description":"Login works.","criteria":["Valid login succeeds"]}]}""",
        });
        var drafts = await ai.SuggestRequirementsForGroupAsync(doc.Id, groupId);
        var draft = Assert.Single(drafts);
        Assert.Equal("Users can log in", draft.Title);
        Assert.Single(draft.Criteria);
    }

    [Fact]
    public async Task SuggestTests_FallsBackToTemplateWithoutProvider()
    {
        using var tmp = new TempWorkspace();
        var (ws, doc) = SeededWorkspace(tmp);
        var ai = new AiService(ws, provider: null);
        var suggestion = await ai.SuggestTestsAsync(doc.Id, "USR-001");
        Assert.Equal("template", suggestion.Source);
        Assert.Contains("[SpecificationTest(\"USR-001-A\")]", suggestion.Code);
        Assert.Contains("[Fact]", suggestion.Code);
    }

    [Fact]
    public async Task SuggestCriteria_WithoutProvider_ThrowsGuidance()
    {
        using var tmp = new TempWorkspace();
        var (ws, doc) = SeededWorkspace(tmp);
        var ai = new AiService(ws, provider: null, new AiConfig { Provider = "ollama" });
        var ex = await Assert.ThrowsAsync<AiNotConfiguredException>(
            () => ai.SuggestCriteriaAsync(doc.Id, "USR-001"));
        Assert.Contains("ollama", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Status_ReportsProviderAndModels()
    {
        using var tmp = new TempWorkspace();
        var (ws, _) = SeededWorkspace(tmp);
        var ai = new AiService(ws, new FakeAiProvider { Reply = "" });
        var status = await ai.GetStatusAsync();
        Assert.True(status.Configured);
        Assert.True(status.Reachable);
        Assert.Contains("fake-model", status.Models);
    }

    [Fact]
    public void TestStubGenerator_UsesCriterionIds()
    {
        var code = TestStubGenerator.Generate(SampleReq());
        Assert.Contains("class USR_001Tests", code);
        Assert.Contains("[SpecificationTest(\"USR-001-A\")]", code);
        Assert.Contains("Valid registration creates account", code);
    }

    /// <summary>Live smoke test against the real OpenCode CLI. Opt-in: SPECMAN_E2E_OPENCODE=1 (skipped otherwise, incl. CI).</summary>
    [Fact]
    public async Task OpenCodeCliProvider_LiveSmoke()
    {
        if (!string.Equals(Environment.GetEnvironmentVariable("SPECMAN_E2E_OPENCODE"), "1", StringComparison.Ordinal))
            return;
        var provider = new OpenCodeCliProvider(
            new SystemProcessRunner(),
            Environment.GetEnvironmentVariable("SPECMAN_E2E_MODEL") ?? "opencode/muse-ember-1.1-free",
            Directory.GetCurrentDirectory());
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        var reply = await provider.ChatAsync(
            new[] { new AiChatMessage("user", "Reply with exactly the word: pong") }, cts.Token);
        Assert.Contains("pong", reply, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Live: real model suggests criteria through AiService + OpenCode CLI provider. Opt-in, hard timeout.</summary>
    [Fact]
    public async Task SuggestCriteria_LiveViaOpenCodeCli()
    {
        if (!string.Equals(Environment.GetEnvironmentVariable("SPECMAN_E2E_OPENCODE"), "1", StringComparison.Ordinal))
            return;
        using var tmp = new TempWorkspace();
        var (ws, doc) = SeededWorkspace(tmp);
        var provider = new OpenCodeCliProvider(
            new SystemProcessRunner(),
            Environment.GetEnvironmentVariable("SPECMAN_E2E_MODEL") ?? "opencode/muse-ember-1.1-free",
            tmp.Root);
        var ai = new AiService(ws, provider);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(120));
        var criteria = await ai.SuggestCriteriaAsync(doc.Id, "USR-001", cts.Token);
        Assert.True(criteria.Count >= 1, "Expected at least one suggested criterion.");
    }

    [Fact]
    public void ProcessRunnerResolve_FindsPs1ShimOnWindows()
    {
        using var tmp = new TempWorkspace();
        var ps1 = Path.Combine(tmp.Root, "opencode.ps1");
        File.WriteAllText(ps1, "# shim");
        var (file, prefix) = SystemProcessRunner.Resolve("opencode", new[] { tmp.Root }, isWindows: true);
        Assert.Equal("powershell", file);
        Assert.Equal(ps1, prefix[3]);
    }

    [Fact]
    public void ProcessRunnerResolve_PrefersExe()
    {
        using var tmp = new TempWorkspace();
        File.WriteAllText(Path.Combine(tmp.Root, "opencode.exe"), "");
        File.WriteAllText(Path.Combine(tmp.Root, "opencode.ps1"), "");
        var (file, prefix) = SystemProcessRunner.Resolve("opencode", new[] { tmp.Root }, isWindows: true);
        Assert.EndsWith("opencode.exe", file);
        Assert.Empty(prefix);
    }

    [Fact]
    public void SignInLaunchPlan_PerOs()
    {
        var win = OpenCodeSignIn.LaunchPlan("windows", Array.Empty<string>());
        Assert.Equal("powershell", win.FileName);
        Assert.Contains(win.Args, a => a.Contains("opencode auth login"));

        var mac = OpenCodeSignIn.LaunchPlan("macos", Array.Empty<string>());
        Assert.Equal("osascript", mac.FileName);

        using var tmp = new TempWorkspace();
        File.WriteAllText(Path.Combine(tmp.Root, "konsole"), "");
        var linux = OpenCodeSignIn.LaunchPlan("linux", new[] { tmp.Root });
        Assert.Equal("konsole", linux.FileName);
    }

    [Fact]
    public void ConfigDefault_ProviderIsOllamaOrOpenCodeCli()
    {
        using var tmp = new TempWorkspace();
        var config = AiConfig.Load(tmp.Root);
        Assert.Contains(config.Provider, new[] { "ollama", "opencode-cli" });
    }

    [Fact]
    public void JsonExtraction_FindsObjectAndCodeFence()
    {
        Assert.Equal("""{"a":1}""", JsonExtraction.ExtractObject("noise {\"a\":1} tail"));
        Assert.Equal("code here", JsonExtraction.ExtractCodeBlock("x\n```csharp\ncode here\n```\ny"));
        Assert.Null(JsonExtraction.ExtractObject("no json"));
    }
}
