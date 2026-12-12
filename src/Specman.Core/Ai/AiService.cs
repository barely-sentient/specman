using System.Text;
using System.Text.Json;

namespace Specman.Core.Ai;

public sealed class AiStatus
{
    public bool Enabled { get; set; }
    public string Provider { get; set; } = "";
    public string? Model { get; set; }
    public string? BaseUrl { get; set; }
    public bool Configured { get; set; }
    public bool Reachable { get; set; }
    public string Message { get; set; } = "";
    public List<string> Models { get; set; } = new();
    public string Guidance { get; set; } = "";
}

public sealed class DraftRequirement
{
    public string Title { get; set; } = "";
    public string Description { get; set; } = "";
    public List<string> Criteria { get; set; } = new();
}

public sealed class TestSuggestion
{
    public string Code { get; set; } = "";
    /// <summary>"ai" | "template"</summary>
    public string Source { get; set; } = "template";
}

/// <summary>
/// AI assistance layered on the specification model: suggest acceptance criteria,
/// draft requirements, suggest tests, explain failures. Every operation builds its
/// prompt from the live spec + verification report, so answers are grounded in the
/// actual project state — and nothing is persisted without the caller applying it.
/// </summary>
public sealed class AiService
{
    private const string SystemPrompt =
        "You are an assistant inside Specman, a specification-driven development tool. " +
        "Requirements have stable IDs (e.g. USR-001) and acceptance criteria (e.g. USR-001-A). " +
        "Tests tagged with those IDs are the evidence a criterion is met. " +
        "Be precise, pragmatic, and brief. Never invent requirement IDs that were not given to you.";

    private readonly WorkspaceService _ws;
    private readonly IAiProvider? _provider;
    private readonly AiConfig _config;

    public AiService(WorkspaceService ws, IAiProvider? provider = null, AiConfig? config = null)
    {
        _ws = ws;
        _config = config ?? AiConfig.Load(ws.RootDir);
        _provider = provider;
    }

    public AiConfig Config => _config;

    public static AiService Create(WorkspaceService ws, HttpClient? http = null)
    {
        var config = AiConfig.Load(ws.RootDir);
        IAiProvider? provider = null;
        if (config.Enabled)
        {
            try { provider = AiProviderFactory.Create(config, http, workingDirectory: ws.RootDir); }
            catch (AiNotConfiguredException) { provider = null; }
        }
        return new AiService(ws, provider, config);
    }

    public async Task<AiStatus> GetStatusAsync(CancellationToken ct = default)
    {
        var preset = AiPresets.For(_config.Provider);
        var status = new AiStatus
        {
            Enabled = _config.Enabled,
            Provider = _config.Provider,
            Model = _config.Model,
            BaseUrl = string.IsNullOrWhiteSpace(_config.EffectiveBaseUrl()) ? null : _config.EffectiveBaseUrl(),
            Guidance = preset.Guidance,
        };

        if (!_config.Enabled)
        {
            status.Message = "AI is disabled in configuration (SPECMAN_AI_ENABLED=false or ai.json enabled:false).";
            return status;
        }
        if (_provider is null)
        {
            status.Message = preset.Guidance;
            return status;
        }

        status.Configured = true;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            status.Models = (await _provider.ListModelsAsync(timeout.Token)).ToList();
            status.Reachable = true;
            status.Model ??= status.Models.FirstOrDefault();
            status.Message = status.Models.Count > 0
                ? $"Provider '{_config.Provider}' is reachable with {status.Models.Count} model(s)."
                : $"Provider '{_config.Provider}' is reachable but lists no models.";
        }
        catch (Exception ex)
        {
            status.Message = $"{preset.Guidance} (error: {ex.Message})";
        }
        return status;
    }

    public Task<IReadOnlyList<string>> ListModelsAsync(CancellationToken ct = default) =>
        RequireProvider().ListModelsAsync(ct);

    public async Task<string> ChatAsync(IReadOnlyList<AiChatMessage> userMessages, CancellationToken ct = default)
    {
        var messages = new List<AiChatMessage>
        {
            new("system", SystemPrompt + "\n\nCurrent project context:\n" + BuildContext()),
        };
        messages.AddRange(userMessages);
        return await RequireProvider().ChatAsync(messages, ct);
    }

    public async Task<List<string>> SuggestCriteriaAsync(string specId, string requirementId, CancellationToken ct = default)
    {
        var (spec, req) = FindRequirement(specId, requirementId);
        var prompt =
            $"For the requirement below, propose acceptance criteria: small, concrete, testable bullet points " +
            $"describing observable behaviour. Do not repeat existing criteria. Return ONLY JSON: {{\"criteria\":[\"...\",\"...\"]}} with 3-6 items.\n\n" +
            $"Requirement {req.Id}: {req.Title}\nDescription: {req.Description}\n" +
            $"Existing criteria:\n{string.Join("\n", req.AcceptanceCriteria.Select(c => $"- {c.Id}: {c.Description}"))}\n" +
            $"Specification: {spec.Title}";
        var raw = await ChatRawAsync(prompt, ct);
        var json = JsonExtraction.ExtractObject(raw);
        try
        {
            using var doc = JsonDocument.Parse(json!);
            if (doc.RootElement.TryGetProperty("criteria", out var arr))
                return arr.EnumerateArray()
                    .Select(e => e.ValueKind == JsonValueKind.String ? e.GetString()!.Trim() : "")
                    .Where(s => s.Length > 0).ToList();
        }
        catch (Exception) { }
        throw new AiProviderException("AI response did not contain a JSON criteria list. Raw response: " + Truncate(raw));
    }

    public async Task<DraftRequirement> DraftRequirementAsync(string userPrompt, string? specId = null, CancellationToken ct = default)
    {
        var specContext = specId is not null
            ? _ws.LoadSpec(specId) is { } s ? $"Specification '{s.Title}' ({s.Id})" : ""
            : "the project specification";
        var prompt =
            $"Draft one new requirement for {specContext} from this intent:\n\"{userPrompt}\"\n\n" +
            $"Return ONLY JSON: {{\"title\":\"short imperative title\",\"description\":\"1-3 sentences\",\"criteria\":[\"testable bullet\",\"...\"]}} " +
            $"with 2-5 acceptance criteria. Criteria must be concrete and independently testable.";
        var raw = await ChatRawAsync(prompt, ct);
        var json = JsonExtraction.ExtractObject(raw);
        try
        {
            using var doc = JsonDocument.Parse(json!);
            var root = doc.RootElement;
            return new DraftRequirement
            {
                Title = root.TryGetProperty("title", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString()! : "",
                Description = root.TryGetProperty("description", out var d) && d.ValueKind == JsonValueKind.String ? d.GetString()! : "",
                Criteria = root.TryGetProperty("criteria", out var arr)
                    ? arr.EnumerateArray().Select(e => e.ValueKind == JsonValueKind.String ? e.GetString()!.Trim() : "").Where(s => s.Length > 0).ToList()
                    : new List<string>(),
            };
        }
        catch (Exception)
        {
            throw new AiProviderException("AI response was not a JSON draft requirement. Raw response: " + Truncate(raw));
        }
    }

    /// <summary>Suggest top-level project rules (runtimes/libraries/tools/skills/notes) for a spec.</summary>
    public async Task<ProjectRules> SuggestProjectRulesAsync(string specId, CancellationToken ct = default)
    {
        var spec = _ws.LoadSpec(specId) ?? throw new SpecNotFoundException(specId);
        var reqs = SpecTree.Requirements(spec.Nodes).Take(20).Select(r => $"- {r.Id}: {r.Title}").ToList();
        var prompt =
            $"Suggest top-level project rules for the specification '{spec.Title}'. " +
            $"Infer likely runtimes, libraries, and tools from the requirements below; leave lists empty rather than inventing specifics. " +
            $"Skills may name relevant Savo skills if obvious. Notes: 1-2 sentences of guidance an AI coding agent should know first.\n\n" +
            $"Requirements:\n{string.Join("\n", reqs)}\n\n" +
            $"Return ONLY JSON: {{\"runtimes\":[\"...\"],\"libraries\":[\"...\"],\"tools\":[\"...\"],\"skills\":[\"...\"],\"notes\":\"...\"}}";
        var raw = await ChatRawAsync(prompt, ct);
        var json = JsonExtraction.ExtractObject(raw);
        try
        {
            using var doc = JsonDocument.Parse(json!);
            var root = doc.RootElement;
            static List<string> Arr(JsonElement r, string name) =>
                r.TryGetProperty(name, out var a) && a.ValueKind == JsonValueKind.Array
                    ? a.EnumerateArray().Select(e => e.ValueKind == JsonValueKind.String ? e.GetString()!.Trim() : "").Where(s => s.Length > 0).ToList()
                    : new List<string>();
            return new ProjectRules
            {
                Runtimes = Arr(root, "runtimes"),
                Libraries = Arr(root, "libraries"),
                Tools = Arr(root, "tools"),
                Skills = Arr(root, "skills"),
                Notes = root.TryGetProperty("notes", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString()! : "",
            };
        }
        catch (Exception)
        {
            throw new AiProviderException("AI response was not a JSON project-rules suggestion. Raw response: " + Truncate(raw));
        }
    }

    /// <summary>Suggest whole requirements (with criteria) for a group/component.</summary>
    public async Task<List<DraftRequirement>> SuggestRequirementsForGroupAsync(string specId, string groupId, CancellationToken ct = default)
    {
        var spec = _ws.LoadSpec(specId) ?? throw new SpecNotFoundException(specId);
        var group = SpecTree.AllNodes(spec.Nodes).OfType<GroupNode>()
            .FirstOrDefault(g => string.Equals(g.Id, groupId, StringComparison.OrdinalIgnoreCase))
            ?? throw new SpecNotFoundException(groupId);
        var existing = SpecTree.Requirements(group.Children).Select(r => $"- {r.Id}: {r.Title}").ToList();
        var prompt =
            $"Suggest up to 4 new requirements for the component/group '{group.Title}' in specification '{spec.Title}'. " +
            $"Do not repeat existing requirements. Each requirement needs a short title, a 1-2 sentence description, and 2-4 testable acceptance criteria.\n\n" +
            $"Existing in this group:\n{(existing.Count > 0 ? string.Join("\n", existing) : "(none yet)")}\n\n" +
            $"Return ONLY JSON: {{\"requirements\":[{{\"title\":\"...\",\"description\":\"...\",\"criteria\":[\"...\",\"...\"]}}]}}";
        var raw = await ChatRawAsync(prompt, ct);
        var json = JsonExtraction.ExtractObject(raw);
        try
        {
            using var doc = JsonDocument.Parse(json!);
            var result = new List<DraftRequirement>();
            if (doc.RootElement.TryGetProperty("requirements", out var arr))
                foreach (var el in arr.EnumerateArray())
                {
                    result.Add(new DraftRequirement
                    {
                        Title = el.TryGetProperty("title", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString()! : "",
                        Description = el.TryGetProperty("description", out var d) && d.ValueKind == JsonValueKind.String ? d.GetString()! : "",
                        Criteria = el.TryGetProperty("criteria", out var c) && c.ValueKind == JsonValueKind.Array
                            ? c.EnumerateArray().Select(e => e.ValueKind == JsonValueKind.String ? e.GetString()!.Trim() : "").Where(s => s.Length > 0).ToList()
                            : new List<string>(),
                    });
                }
            return result.Where(r => !string.IsNullOrWhiteSpace(r.Title)).ToList();
        }
        catch (Exception)
        {
            throw new AiProviderException("AI response was not a JSON requirements list. Raw response: " + Truncate(raw));
        }
    }

    /// <summary>Suggest child groups (detail sections) for a module/group.</summary>
    public async Task<List<DraftRequirement>> SuggestGroupsAsync(string specId, string groupId, CancellationToken ct = default)
    {
        var spec = _ws.LoadSpec(specId) ?? throw new SpecNotFoundException(specId);
        var group = SpecTree.AllNodes(spec.Nodes).OfType<GroupNode>()
            .FirstOrDefault(g => string.Equals(g.Id, groupId, StringComparison.OrdinalIgnoreCase))
            ?? throw new SpecNotFoundException(groupId);
        var existing = group.Children.Select(c => c.Title).Where(t => !string.IsNullOrWhiteSpace(t)).ToList();
        var prompt =
            $"Suggest up to 4 child groups (detail sections) inside '{group.Title}' in specification '{spec.Title}'. " +
            $"Groups organise requirements and hold implementation notes / known issues. Do not repeat existing sections.\n\n" +
            $"Existing sections:\n{(existing.Count > 0 ? string.Join("\n", existing.Select(t => $"- {t}")) : "(none yet)")}\n\n" +
            $"Return ONLY JSON: {{\"groups\":[{{\"title\":\"...\",\"description\":\"...\"}}]}}";
        var raw = await ChatRawAsync(prompt, ct);
        var json = JsonExtraction.ExtractObject(raw);
        try
        {
            using var doc = JsonDocument.Parse(json!);
            var result = new List<DraftRequirement>();
            if (doc.RootElement.TryGetProperty("groups", out var arr))
                foreach (var el in arr.EnumerateArray())
                {
                    result.Add(new DraftRequirement
                    {
                        Title = el.TryGetProperty("title", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString()! : "",
                        Description = el.TryGetProperty("description", out var d) && d.ValueKind == JsonValueKind.String ? d.GetString()! : "",
                    });
                }
            return result.Where(r => !string.IsNullOrWhiteSpace(r.Title)).ToList();
        }
        catch (Exception)
        {
            throw new AiProviderException("AI response was not a JSON groups list. Raw response: " + Truncate(raw));
        }
    }

    /// <summary>Free-form text suggestion (e.g. a module description), grounded in the spec context.</summary>
    public async Task<string> SuggestTextAsync(string prompt, string? specId = null, CancellationToken ct = default)
    {
        var context = "";
        if (specId is not null && _ws.LoadSpec(specId) is { } spec)
            context = $"\n\nProject context: '{spec.Title}'. Rules: " +
                      $"runtimes [{string.Join(", ", spec.ProjectRules.Runtimes)}], libraries [{string.Join(", ", spec.ProjectRules.Libraries)}], " +
                      $"tools [{string.Join(", ", spec.ProjectRules.Tools)}], skills [{string.Join(", ", spec.ProjectRules.Skills)}]. {spec.ProjectRules.Notes}";
        var raw = await ChatRawAsync(prompt + context + "\n\nReply with only the requested text, no preamble.", ct);
        return raw.Trim();
    }

    /// <summary>
    /// Rewrite one piece of text (a title, description, note, checklist item…) per a user
    /// instruction. Returns only the revised text — the caller presents a diff and applies
    /// it explicitly, so the AI never silently overwrites the user's words.
    /// </summary>
    public async Task<string> ImproveTextAsync(string currentText, string? instruction, string? context = null, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(currentText))
            throw new AiNotConfiguredException("There is no text to improve yet. Type something first, then ask AI to improve it.");
        var how = string.IsNullOrWhiteSpace(instruction)
            ? "Improve clarity and precision while preserving the meaning. Keep it the same length roughly."
            : instruction.Trim();
        var prompt =
            $"Rewrite the following text according to this instruction: {how}\n\n" +
            (string.IsNullOrWhiteSpace(context) ? "" : $"Context: {context}\n\n") +
            $"Text:\n{currentText}\n\n" +
            "Reply with ONLY the revised text. No preamble, no quotes, no markdown fences, no explanations.";
        var raw = await ChatRawAsync(prompt, ct);
        var cleaned = JsonExtraction.ExtractCodeBlock(raw) ?? raw.Trim().Trim('"');
        return cleaned.Trim();
    }

    // ---- sculpting a fresh specification from a plain-language overview ----

    public sealed record SculptGroup(string Title, string Description, List<DraftRequirement> Requirements);
    public sealed record SculptModule(string Title, string Description, List<SculptGroup> Groups);

    /// <summary>
    /// Turn a high-level overview ("a TypeScript compiler…") into an editable specification
    /// skeleton with a planner + parallel per-module agents:
    /// stage 1 plans the modules (one fast call, aware of available Savo skills);
    /// stage 2 runs one focused agent per module in parallel (bounded concurrency),
    /// each returning only its groups/requirements — small outputs, so no single
    /// generation ever has to produce the whole spec in one go.
    /// Returns a draft only — the caller edits the suggestion, then applies it.
    /// </summary>
    /// <summary>Progress event emitted while sculpting: planning → planned (with titles) → per-module done/failed.</summary>
    public sealed record SculptProgress(string Stage, int? Index, int? Total, string? Title, bool Failed = false, IReadOnlyList<string>? Titles = null);

    public async Task<List<SculptModule>> SculptSpecificationAsync(string overview, IReadOnlyList<string>? savoSkills = null, CancellationToken ct = default, Action<SculptProgress>? onProgress = null)
    {
        if (string.IsNullOrWhiteSpace(overview))
            throw new AiNotConfiguredException("Describe the project first — one or two sentences is enough.");
        onProgress?.Invoke(new SculptProgress("planning", null, null, null));

        // ---- stage 1: planner ----
        var skillsLine = savoSkills is { Count: > 0 }
            ? $"Savo skills available to this project (reference the relevant ones by name in module descriptions where they fit): {string.Join(", ", savoSkills)}.\n"
            : "";
        var planPrompt =
            $"You are the planning agent for a new software specification — a clean-architecture purist about separation of responsibilities.\nProject overview: \"{overview.Trim()}\"\n{skillsLine}\n" +
            "Think in levels: MODULES are the main parts of the project (e.g. Tokeniser, Parser, UI). " +
            "Plan at most 3 modules. Each module must own ONE clear capability, named for what it does " +
            "(never a layer or dumping ground like Utils, Helpers, Models, Data, Common). Modules must not overlap: " +
            "if two modules would touch the same concern, merge them or draw the boundary explicitly. " +
            "Each module description: one sentence for what it owns, one sentence for what it deliberately does NOT own (and where that lives instead). " +
            "Order modules by dependency flow (foundations first). Cross-cutting concerns get their own module only if substantial. " +
            "Do not write requirements yet — a specialist agent per module does that next.\n\n" +
            "Return ONLY JSON: {\"modules\":[{\"title\":\"...\",\"description\":\"...\"}]}";
        var planRaw = await ChatRawAsync(planPrompt, ct);
        var plan = ParseSculptPlan(planRaw);
        if (plan.Count == 0)
            throw new AiProviderException("AI planner returned no modules. Raw response: " + Truncate(planRaw));
        onProgress?.Invoke(new SculptProgress("planned", null, plan.Count, null, false, plan.Select(m => m.Title).ToList()));

        // ---- stage 2: one specialist agent per module, in parallel (bounded) ----
        var allTitles = string.Join(", ", plan.Select(m => m.Title));
        using var gate = new SemaphoreSlim(3, 3);
        var tasks = plan.Select(async (module, index) =>
        {
            await gate.WaitAsync(ct);
            var failed = false;
            try
            {
                var prompt =
                    $"You are the specialist agent for ONE module of a specification — a clean freak about cohesion: every group and requirement you write must belong to this module's single responsibility and nothing else.\n" +
                    $"Project overview: \"{overview.Trim()}\"\n" +
                    $"Your module: \"{module.Title}\" — {module.Description}\n" +
                    $"Other modules in this project: {allTitles}\n\n" +
                    "Inside this module, propose 1-2 GROUPS, each one cohesive sub-responsibility (a group can hold implementation notes and known issues). " +
                    "Each group gets 1-3 REQUIREMENTS (things the software must do), each atomic — ONE behaviour — with 2-3 testable acceptance criteria, each criterion a single observable outcome. " +
                    "Descriptions: one short sentence each. Stay strictly inside your module: anything belonging to another module is referenced by name, never duplicated or absorbed here. " +
                    "No god-requirements that straddle two modules; no criteria that mix behaviours.\n\n" +
                    "Return ONLY JSON: {\"groups\":[{\"title\":\"...\",\"description\":\"...\",\"requirements\":[{\"title\":\"...\",\"description\":\"...\",\"criteria\":[\"...\",\"...\"]}]}]}";
                var raw = await ChatRawAsync(prompt, ct);
                return new SculptModule(module.Title, module.Description, ParseSculptGroups(raw));
            }
            catch (Exception) when (!ct.IsCancellationRequested)
            {
                // One module failing must not sink the whole sculpt: return it empty for the user to fill in.
                failed = true;
                return new SculptModule(module.Title, module.Description, new List<SculptGroup>());
            }
            finally
            {
                onProgress?.Invoke(new SculptProgress("module", index + 1, plan.Count, module.Title, failed));
                gate.Release();
            }
        }).ToList();

        return (await Task.WhenAll(tasks)).Where(m => !string.IsNullOrWhiteSpace(m.Title)).ToList();
    }

    private static List<(string Title, string Description)> ParseSculptPlan(string raw)
    {
        var result = new List<(string, string)>();
        var json = JsonExtraction.ExtractObject(raw);
        if (json is null) return result;
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("modules", out var mods)) return result;
            foreach (var m in mods.EnumerateArray())
            {
                var title = Str(m, "title");
                if (!string.IsNullOrWhiteSpace(title)) result.Add((title, Str(m, "description")));
            }
        }
        catch (JsonException) { }
        return result;
    }

    private static List<SculptGroup> ParseSculptGroups(string raw)
    {
        var result = new List<SculptGroup>();
        var json = JsonExtraction.ExtractObject(raw);
        if (json is null) return result;
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("groups", out var gs)) return result;
            foreach (var g in gs.EnumerateArray())
            {
                var reqs = new List<DraftRequirement>();
                if (g.TryGetProperty("requirements", out var rs))
                    foreach (var r in rs.EnumerateArray())
                        reqs.Add(new DraftRequirement
                        {
                            Title = Str(r, "title"),
                            Description = Str(r, "description"),
                            Criteria = StrList(r, "criteria"),
                        });
                result.Add(new SculptGroup(Str(g, "title"), Str(g, "description"), reqs));
            }
        }
        catch (JsonException) { }
        return result.Where(g => !string.IsNullOrWhiteSpace(g.Title)).ToList();
    }

    private static string Str(JsonElement el, string prop) =>
        el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()!.Trim() : "";

    private static List<string> StrList(JsonElement el, string prop) =>
        el.TryGetProperty(prop, out var a) && a.ValueKind == JsonValueKind.Array
            ? a.EnumerateArray().Select(e => e.ValueKind == JsonValueKind.String ? e.GetString()!.Trim() : "").Where(s => s.Length > 0).ToList()
            : new List<string>();

    /// <summary>AI-generated test code when a provider is configured; deterministic template stubs otherwise.</summary>
    public async Task<TestSuggestion> SuggestTestsAsync(string specId, string requirementId, CancellationToken ct = default)
    {
        var (spec, req) = FindRequirement(specId, requirementId);
        if (_provider is null || !_config.Enabled)
            return new TestSuggestion { Code = TestStubGenerator.Generate(req), Source = "template" };

        var prompt =
            $"Write xUnit C# test stubs that verify this requirement in '{spec.Title}'. " +
            $"For each acceptance criterion, write one test method with [Fact] and [SpecificationTest(\"<criterion id>\")] exactly. " +
            $"Use Arrange/Act/Assert comments and TODO placeholders where project types are unknown; do not invent APIs, mark them TODO. " +
            $"Return ONLY a single ```csharp code block.\n\n" +
            $"Requirement {req.Id}: {req.Title}\nDescription: {req.Description}\nCriteria:\n" +
            string.Join("\n", req.AcceptanceCriteria.Select(c => $"- {c.Id}: {c.Description}")) +
            (req.AcceptanceCriteria.Count == 0 ? $"- {req.Id} (the requirement itself)" : "");
        var raw = await ChatRawAsync(prompt, ct);
        var code = JsonExtraction.ExtractCodeBlock(raw) ?? raw.Trim();
        return new TestSuggestion { Code = code, Source = "ai" };
    }

    public async Task<string> ExplainFailuresAsync(CancellationToken ct = default)
    {
        var runs = _ws.LoadRuns();
        var latest = runs.LastOrDefault();
        if (latest is null) return "No test runs recorded yet. Run the tests first (specman run).";
        var failures = latest.Results.Where(r => r.Outcome == "failed").ToList();
        var blocked = latest.Projects.Where(p => p.Status == "blocked").ToList();
        if (failures.Count == 0 && blocked.Count == 0)
            return $"Latest run ({latest.StartedAt:g}) had no failures or blocked projects: {latest.PassedCount} passed. Nothing to explain.";

        var report = ReportService.Build(_ws);
        var failureText = new StringBuilder();
        foreach (var f in failures)
        {
            var targets = report.Associations.Where(a => a.TestName.EndsWith(f.TestName.Split('.').Last(), StringComparison.OrdinalIgnoreCase))
                .Select(a => a.TargetId).Distinct().ToList();
            failureText.AppendLine($"- Test {f.TestName}{(targets.Count > 0 ? $" (verifies {string.Join(", ", targets)})" : "")}: {f.ErrorMessage}");
        }
        foreach (var b in blocked)
            failureText.AppendLine($"- Blocked project {b.ProjectPath}: {b.Error}");

        var prompt =
            "Explain these test failures concisely: likely cause per failure, whether it looks like a product bug, " +
            "a test bug, or an environment issue, and the concrete next debugging step. Reference requirement/criterion IDs where given.\n\n" + failureText;
        return await ChatRawAsync(prompt, ct);
    }

    // ---- helpers ----

    private IAiProvider RequireProvider() =>
        _provider ?? throw new AiNotConfiguredException(
            $"AI provider '{_config.Provider}' is not configured/reachable. {AiPresets.For(_config.Provider).Guidance}");

    private async Task<string> ChatRawAsync(string userPrompt, CancellationToken ct)
    {
        var messages = new List<AiChatMessage>
        {
            new("system", SystemPrompt),
            new("user", userPrompt),
        };
        return await RequireProvider().ChatAsync(messages, ct);
    }

    private (SpecDocument Spec, RequirementNode Req) FindRequirement(string specId, string requirementId)
    {
        var spec = _ws.LoadSpec(specId) ?? throw new SpecNotFoundException(specId);
        var req = SpecTree.Requirements(spec.Nodes)
            .FirstOrDefault(r => string.Equals(r.Id, requirementId, StringComparison.OrdinalIgnoreCase))
            ?? throw new SpecNotFoundException(requirementId);
        return (spec, req);
    }

    internal string BuildContext()
    {
        var report = ReportService.Build(_ws);
        var sb = new StringBuilder();
        sb.AppendLine($"Project: {report.ProjectName}; specs: {report.TotalSpecifications}, requirements: {report.TotalRequirements}, criteria: {report.TotalAcceptanceCriteria}.");
        sb.AppendLine($"Verification: {report.Passed} passed, {report.Failed} failed, {report.NotCovered} not covered, {report.NotRun} not run, {report.Blocked} blocked, {report.Manual} manual.");
        foreach (var r in report.Requirements)
            sb.AppendLine($"- {r.RequirementId} [{r.State}] (tests: {r.TestCount})");
        if (report.Regressions.Count > 0)
            sb.AppendLine("Regressions: " + string.Join(", ", report.Regressions.Select(x => x.TargetId)));
        return sb.ToString();
    }

    private static string Truncate(string s) => s.Length > 300 ? s[..300] + "…" : s;
}

/// <summary>Deterministic xUnit stubs per criterion — useful with or without an AI provider.</summary>
public static class TestStubGenerator
{
    public static string Generate(RequirementNode req)
    {
        var targets = req.AcceptanceCriteria.Count > 0
            ? req.AcceptanceCriteria.Select(c => (c.Id, c.Description)).ToList()
            : new List<(string, string)> { (req.Id, req.Title) };
        var className = Sanitize(req.Id) + "Tests";
        var sb = new StringBuilder();
        sb.AppendLine("// Generated by Specman from the specification. Fill in the Arrange/Act/Assert bodies");
        sb.AppendLine("// with your project's types, then run: specman run");
        sb.AppendLine("using Specman.Testing;");
        sb.AppendLine("using Xunit;");
        sb.AppendLine();
        sb.AppendLine($"public class {className}");
        sb.AppendLine("{");
        foreach (var (id, description) in targets)
        {
            var method = "Verify_" + Sanitize(id);
            sb.AppendLine($"    // {description}");
            sb.AppendLine("    [Fact]");
            sb.AppendLine($"    [SpecificationTest(\"{id}\")]");
            sb.AppendLine($"    public void {method}()");
            sb.AppendLine("    {");
            sb.AppendLine("        // Arrange");
            sb.AppendLine();
            sb.AppendLine("        // Act");
            sb.AppendLine();
            sb.AppendLine("        // Assert");
            sb.AppendLine($"        Assert.Fail(\"TODO: implement verification for {id} — {description}\");");
            sb.AppendLine("    }");
            sb.AppendLine();
        }
        sb.AppendLine("}");
        return sb.ToString().TrimEnd();
    }

    private static string Sanitize(string id) =>
        new string(id.Select(c => char.IsLetterOrDigit(c) ? c : '_').ToArray()).Trim('_');
}

/// <summary>Tolerant extraction of JSON objects / code fences from model output.</summary>
public static class JsonExtraction
{
    public static string? ExtractObject(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var start = text.IndexOf('{');
        var end = text.LastIndexOf('}');
        if (start < 0 || end <= start) return null;
        return text[start..(end + 1)];
    }

    public static string? ExtractCodeBlock(string text)
    {
        var start = text.IndexOf("```", StringComparison.Ordinal);
        if (start < 0) return null;
        var nl = text.IndexOf('\n', start);
        if (nl < 0) return null;
        var end = text.IndexOf("```", nl, StringComparison.Ordinal);
        if (end < 0) return null;
        return text[(nl + 1)..end].Trim();
    }
}
