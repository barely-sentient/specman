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
        // Deliberately no configured model: the provider must auto-pick a working free model
        // instead of inheriting the machine's (possibly dead) default.
        var provider = new OpenCodeCliProvider(
            new SystemProcessRunner(),
            null,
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
    public void PickModel_PrefersFreeOpenCodeModels()
    {
        Assert.Equal("opencode/big-pickle",
            OpenCodeCliProvider.PickModel(new[] { "ollama/qwen3.8", "opencode/deepseek-v4.1-flash-free", "opencode/big-pickle" }));
        Assert.Equal("opencode/deepseek-v4.1-flash-free",
            OpenCodeCliProvider.PickModel(new[] { "ollama/qwen3.8", "opencode/deepseek-v4.1-flash-free" }));
        Assert.Equal("opencode/some-model",
            OpenCodeCliProvider.PickModel(new[] { "ollama/qwen3.8", "opencode/some-model" }));
        // Non-opencode models are never auto-picked (a dead local default caused hangs).
        Assert.Null(OpenCodeCliProvider.PickModel(new[] { "ollama/qwen3.8" }));
        Assert.Null(OpenCodeCliProvider.PickModel(Array.Empty<string>()));
    }

    [Fact]
    public void ProcessRunnerResolve_FindsRealExeInNpmNodeModules()
    {
        using var tmp = new TempWorkspace();
        var binDir = Path.Combine(tmp.Root, "node_modules", "opencode-ai", "bin");
        Directory.CreateDirectory(binDir);
        var real = Path.Combine(binDir, "opencode.exe");
        File.WriteAllText(real, "");
        File.WriteAllText(Path.Combine(tmp.Root, "opencode.ps1"), "# shim");
        var (file, prefix) = SystemProcessRunner.Resolve("opencode", new[] { tmp.Root }, isWindows: true);
        Assert.Equal(real, file);
        Assert.Empty(prefix);
    }

    [Fact]
    public void ResolveApiKey_FileValueBeatsNamedEnv_EnvOverrideBeatsFile()
    {
        var prevDirect = Environment.GetEnvironmentVariable("SPECMAN_AI_API_KEY");
        var prevNamed = Environment.GetEnvironmentVariable("OPENCODE_API_KEY");
        try
        {
            Environment.SetEnvironmentVariable("SPECMAN_AI_API_KEY", null);
            Environment.SetEnvironmentVariable("OPENCODE_API_KEY", "from-env");
            var cfg = new AiConfig { Provider = "opencode-go", ApiKey = "from-file" };
            Assert.Equal("from-file", cfg.ResolveApiKey());

            Environment.SetEnvironmentVariable("SPECMAN_AI_API_KEY", "direct-env");
            Assert.Equal("direct-env", cfg.ResolveApiKey());

            Environment.SetEnvironmentVariable("SPECMAN_AI_API_KEY", null);
            var noFileKey = new AiConfig { Provider = "opencode-go" };
            Assert.Equal("from-env", noFileKey.ResolveApiKey());
        }
        finally
        {
            Environment.SetEnvironmentVariable("SPECMAN_AI_API_KEY", prevDirect);
            Environment.SetEnvironmentVariable("OPENCODE_API_KEY", prevNamed);
        }
    }

    [Fact]
    public void OrderedCandidates_PrefersBigPickleThenFreeThenOpencode()
    {
        var ordered = OpenCodeCliProvider.OrderedCandidates(new[]
        {
            "ollama/qwen3.8", "opencode/deepseek-v4.1-flash-free", "opencode/big-pickle", "opencode/gpt-5.5",
        });
        Assert.Equal("opencode/big-pickle", ordered[0]);
        Assert.Equal("opencode/deepseek-v4.1-flash-free", ordered[1]);
        Assert.Equal("opencode/gpt-5.5", ordered[2]);
        Assert.DoesNotContain("ollama/qwen3.8", ordered);
    }

    [Fact]
    public void ExtractErrorDetail_ReadsOpencodeErrorEvent()
    {
        var stdout = """
            {"type":"step_start"}
            {"type":"error","error":{"name":"APIError","data":{"message":"This API key can't call models","statusCode":403}}}
            """;
        Assert.Equal("This API key can't call models", OpenCodeCliProvider.ExtractErrorDetail(stdout));
        Assert.Null(OpenCodeCliProvider.ExtractErrorDetail("no json here"));
    }

    [Fact]
    public void NormalizeModel_FixesPrefixesAndMistypes()
    {
        Assert.Equal("muse-ember-1.1-free", OpenAiCompatibleProvider.NormalizeModel("muse-ember-11-free"));
        Assert.Equal("muse-ember-1.1-free", OpenAiCompatibleProvider.NormalizeModel("opencode/muse-ember-1.1-free"));
        Assert.Equal("kimi-k3", OpenAiCompatibleProvider.NormalizeModel("opencode-go/kimi-k3"));
        Assert.Equal("gpt-5.4", OpenAiCompatibleProvider.NormalizeModel("gpt-5.4"));
        Assert.Null(OpenAiCompatibleProvider.NormalizeModel(null));
    }

    private sealed class SequencedHandler : HttpMessageHandler
    {
        private readonly Queue<(HttpStatusCode Status, string Body)> _responses;
        public List<HttpRequestMessage> Requests { get; } = new();
        public SequencedHandler(params (HttpStatusCode, string)[] responses) => _responses = new(responses);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request);
            var (status, body) = _responses.Dequeue();
            return Task.FromResult(new HttpResponseMessage(status)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
                ReasonPhrase = status.ToString(),
            });
        }
    }

    [Fact]
    public async Task OpenAiProvider_GoExcludedModel_RetriesViaZenEndpoint()
    {
        var handler = new SequencedHandler(
            (HttpStatusCode.BadRequest, """{"error":{"type":"server_error","message":"Model muse-ember-1.1-free isn't included in OpenCode Go. See the models it includes at https://opencode.ai/console/go."}}"""),
            (HttpStatusCode.OK, """{"choices":[{"message":{"content":"from zen"}}]}"""));
        using var http = new HttpClient(handler);
        var provider = new OpenAiCompatibleProvider(http, "https://opencode.ai/inference/go/openai/v1",
            "muse-ember-11-free", apiKey: "k", modelsUrl: null, goFamily: true, name: "opencode-go");

        var reply = await provider.ChatAsync(new[] { new AiChatMessage("user", "hi") });
        Assert.Equal("from zen", reply);
        Assert.Equal(2, handler.Requests.Count);
        Assert.Contains("/inference/go/openai/v1/", handler.Requests[0].RequestUri!.AbsolutePath);
        Assert.Contains("/inference/openai/v1/", handler.Requests[1].RequestUri!.AbsolutePath);
        Assert.DoesNotContain("/inference/go/", handler.Requests[1].RequestUri!.AbsolutePath);
    }

    [Fact]
    public async Task ImproveText_CleansFencesAndUsesInstruction()
    {
        using var tmp = new TempWorkspace();
        var (ws, doc) = SeededWorkspace(tmp);
        var ai = new AiService(ws, new FakeAiProvider { Reply = "```text\nUsers can register with a valid email.\n```" });
        var improved = await ai.ImproveTextAsync("Users can register", "mention valid email", "Requirement USR-001");
        Assert.Equal("Users can register with a valid email.", improved);
    }

    private sealed class SequencedAiProvider : IAiProvider
    {
        private readonly Queue<string> _replies;
        public List<string> Prompts { get; } = new();
        public SequencedAiProvider(params string[] replies) => _replies = new Queue<string>(replies);
        public string Name => "sequenced-fake";
        public Task<string> ChatAsync(IReadOnlyList<AiChatMessage> messages, CancellationToken ct = default)
        {
            Prompts.Add(messages.Last().Content);
            return Task.FromResult(_replies.Count > 0 ? _replies.Dequeue() : "{}");
        }
        public Task<IReadOnlyList<string>> ListModelsAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<string>>(new[] { "fake-model" });
    }

    [Fact]
    public async Task SculptSpecification_PlansThenFillsEachModule()
    {
        using var tmp = new TempWorkspace();
        var (ws, _) = SeededWorkspace(tmp);
        var provider = new SequencedAiProvider(
            // planner reply: modules only
            """{"modules":[{"title":"Tokeniser","description":"Splits source into tokens"},{"title":"Parser","description":"Builds the AST"}]}""",
            // module agent reply for Tokeniser
            """{"groups":[{"title":"Lexer rules","description":"Keywords","requirements":[{"title":"Keywords tokenise","description":"const becomes a keyword token","criteria":["const tokenises as KeywordConst"]}]}]}""",
            // module agent reply for Parser
            """{"groups":[{"title":"Grammar","description":"Core grammar","requirements":[{"title":"Expressions parse","description":"Binary expressions build nodes","criteria":["1 + 2 builds a BinaryExpr node"]}]}]}""");
        var ai = new AiService(ws, provider);

        var modules = await ai.SculptSpecificationAsync("a TypeScript compiler", new[] { "dotnet-http", "ecma-vite-react" });

        Assert.Equal(2, modules.Count);
        Assert.Equal("Tokeniser", modules[0].Title);
        Assert.Equal("Keywords tokenise", Assert.Single(Assert.Single(modules[0].Groups).Requirements).Title);
        Assert.Equal("Expressions parse", Assert.Single(Assert.Single(modules[1].Groups).Requirements).Title);
        // Planner saw the overview + available Savo skills; 1 plan + 2 module calls total.
        Assert.Equal(3, provider.Prompts.Count);
        Assert.Contains("dotnet-http", provider.Prompts[0]);
        Assert.Contains("does NOT own", provider.Prompts[0]); // clean-freak planner: explicit boundaries
        Assert.Contains("Tokeniser", provider.Prompts[1]);
        Assert.Contains("single responsibility", provider.Prompts[1]); // clean-freak module agents
    }

    [Fact]
    public void SavoSkills_ParseOutput_ReadsRemoteCatalogue()
    {
        var json = """{"organization":"SavoCLI","repositories":[{"name":"dotnet-http","runtime":"dotnet","pack":"http"},{"name":"ecma-vite-react","runtime":"ecma","pack":"vite-react"}]}""";
        var skills = Specman.Cli.SavoSkillsService.ParseOutput(json);
        Assert.Equal(new[] { "dotnet-http", "ecma-vite-react" }, skills.Select(s => s.Name).ToArray());
        Assert.Equal("dotnet", skills[0].Runtime);
    }

    [Fact]
    public void JsonExtraction_FindsObjectAndCodeFence()
    {
        Assert.Equal("""{"a":1}""", JsonExtraction.ExtractObject("noise {\"a\":1} tail"));
        Assert.Equal("code here", JsonExtraction.ExtractCodeBlock("x\n```csharp\ncode here\n```\ny"));
        Assert.Null(JsonExtraction.ExtractObject("no json"));
    }
}
