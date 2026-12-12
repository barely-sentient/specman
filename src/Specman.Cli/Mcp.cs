using System.Text.Json;
using System.Text.Json.Nodes;
using Specman.Core;
using Specman.Core.Ai;

namespace Specman.Cli;

/// <summary>
/// Minimal MCP (Model Context Protocol) server: initialize / ping / tools / resources / prompts.
/// Transport-agnostic — the same handler backs the stdio transport (`specman mcp`,
/// for OpenCode and other local MCP clients) and POST /api/v1/mcp (streamable-HTTP style).
/// Tools let an AI read the specification, add bullet-point criteria, draft requirements,
/// inspect verification state, run tests, and suggest test code.
/// </summary>
public sealed class McpHandler
{
    private static readonly string[] SupportedVersions = { "2025-03-26", "2024-11-05" };
    private readonly WorkspaceService _ws;
    private readonly Func<AiService>? _aiFactory;

    public McpHandler(WorkspaceService ws, Func<AiService>? aiFactory = null)
    {
        _ws = ws;
        _aiFactory = aiFactory;
    }

    /// <returns>The JSON-RPC response, or null for notifications (no reply).</returns>
    public async Task<JsonObject?> HandleAsync(JsonObject request, CancellationToken ct = default)
    {
        var method = request["method"]?.GetValue<string>() ?? "";
        var isNotification = !request.ContainsKey("id") || request["id"] is null;
        var id = request["id"]?.DeepClone();

        try
        {
            var result = method switch
            {
                "initialize" => Initialize(request),
                "ping" => new JsonObject(),
                "tools/list" => ToolsList(),
                "tools/call" => await ToolsCall(request, ct),
                "resources/list" => ResourcesList(),
                "resources/read" => await ResourcesRead(request),
                "prompts/list" => PromptsList(),
                "prompts/get" => PromptsGet(request),
                _ => isNotification ? null : Error(id, -32601, $"Method not found: {method}"),
            };
            if (result is JsonObject err && id is null) return null;
            if (isNotification) return null;
            if (result is null) return null;
            // Error objects already carry jsonrpc/id; success results get wrapped.
            if (result.ContainsKey("error") && result.ContainsKey("id")) return result;
            return new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = id,
                ["result"] = result,
            };
        }
        catch (Exception ex)
        {
            if (isNotification) return null;
            return Error(id, -32603, ex.Message);
        }
    }

    private static JsonObject Error(JsonNode? id, int code, string message) => new()
    {
        ["jsonrpc"] = "2.0",
        ["id"] = id,
        ["error"] = new JsonObject { ["code"] = code, ["message"] = message },
    };

    private JsonObject Initialize(JsonObject request)
    {
        var requested = request["params"]?["protocolVersion"]?.GetValue<string>();
        var version = requested is not null && SupportedVersions.Contains(requested) ? requested : SupportedVersions[0];
        return new JsonObject
        {
            ["protocolVersion"] = version,
            ["capabilities"] = new JsonObject
            {
                ["tools"] = new JsonObject { ["listChanged"] = false },
                ["resources"] = new JsonObject { ["listChanged"] = false },
                ["prompts"] = new JsonObject { ["listChanged"] = false },
            },
            ["serverInfo"] = new JsonObject { ["name"] = "specman", ["version"] = Program.Version },
            ["instructions"] = "Specman exposes the project's specification and its verification state. " +
                               "Use list_uncovered to find criteria without test evidence, add_criteria to draft bullet points, " +
                               "generate_test_stubs to scaffold tests, and run_tests to collect fresh evidence.",
        };
    }

    // ---- tools ----

    private static JsonObject Tool(string name, string description, string schemaJson)
    {
        var schema = JsonNode.Parse(schemaJson)!.AsObject();
        return new JsonObject
        {
            ["name"] = name,
            ["description"] = description,
            ["inputSchema"] = schema,
        };
    }

    private JsonObject ToolsList() => new()
    {
        ["tools"] = new JsonArray(
            Tool("list_specifications", "List specifications in this project (id, title, revision, counts).",
                """{"type":"object","properties":{}}"""),
            Tool("get_specification", "Get one specification document by id, including groups, requirements and criteria.",
                """{"type":"object","properties":{"id":{"type":"string"}},"required":["id"]}"""),
            Tool("create_specification", "Create a new specification.",
                """{"type":"object","properties":{"title":{"type":"string"},"description":{"type":"string"}},"required":["title"]}"""),
            Tool("set_project_rules", "Set the top-level project rules for a specification: runtimes, libraries, tools, Savo skills, and notes — the context an AI/human should read first. Arrays replace the current values when provided.",
                """{"type":"object","properties":{"specId":{"type":"string"},"runtimes":{"type":"array","items":{"type":"string"}},"libraries":{"type":"array","items":{"type":"string"}},"tools":{"type":"array","items":{"type":"string"}},"skills":{"type":"array","items":{"type":"string"}},"notes":{"type":"string"}},"required":["specId"]}"""),
            Tool("add_group", "Add a group (optionally nested under parentGroupId) to a specification.",
                """{"type":"object","properties":{"specId":{"type":"string"},"title":{"type":"string"},"description":{"type":"string"},"parentGroupId":{"type":"string"}},"required":["specId","title"]}"""),
            Tool("add_requirement", "Add a requirement, optionally with acceptance criteria bullet points, to a group (or top level).",
                """{"type":"object","properties":{"specId":{"type":"string"},"groupId":{"type":"string"},"title":{"type":"string"},"description":{"type":"string"},"criteria":{"type":"array","items":{"type":"string"}}},"required":["specId","title"]}"""),
            Tool("add_criterion", "Add one acceptance-criterion bullet point to a requirement.",
                """{"type":"object","properties":{"specId":{"type":"string"},"requirementId":{"type":"string"},"description":{"type":"string"}},"required":["specId","requirementId","description"]}"""),
            Tool("add_criteria", "Add several acceptance-criterion bullet points to a requirement at once.",
                """{"type":"object","properties":{"specId":{"type":"string"},"requirementId":{"type":"string"},"descriptions":{"type":"array","items":{"type":"string"}}},"required":["specId","requirementId","descriptions"]}"""),
            Tool("update_requirement", "Update a requirement's title and/or description (its stable ID never changes).",
                """{"type":"object","properties":{"specId":{"type":"string"},"requirementId":{"type":"string"},"title":{"type":"string"},"description":{"type":"string"}},"required":["specId","requirementId"]}"""),
            Tool("get_report", "Full verification report: counts by state, coverage, regressions, per-requirement states, run history.",
                """{"type":"object","properties":{}}"""),
            Tool("list_uncovered", "List requirements/criteria that lack passing evidence (states: notCovered, notRun, failed, blocked, manual). Use this to find what to work on next.",
                """{"type":"object","properties":{"states":{"type":"array","items":{"type":"string"}}}}"""),
            Tool("get_requirement_status", "Verification detail for one requirement: state, criteria states, associated tests and latest outcomes.",
                """{"type":"object","properties":{"requirementId":{"type":"string"},"specId":{"type":"string"}},"required":["requirementId"]}"""),
            Tool("run_tests", "Discover and execute .NET test projects, record the run, and return results plus any regressions.",
                """{"type":"object","properties":{}}"""),
            Tool("get_run", "Get one recorded test run by id (results, failures, project status, spec revisions).",
                """{"type":"object","properties":{"runId":{"type":"string"}},"required":["runId"]}"""),
            Tool("list_runs", "List recorded test runs, newest first (summary only).",
                """{"type":"object","properties":{}}"""),
            Tool("generate_test_stubs", "Generate deterministic xUnit test stubs ([Fact] + [SpecificationTest]) for a requirement's criteria. No AI required.",
                """{"type":"object","properties":{"specId":{"type":"string"},"requirementId":{"type":"string"}},"required":["specId","requirementId"]}"""),
            Tool("ai_suggest_criteria", "Ask the configured AI provider to suggest acceptance criteria bullet points for a requirement. Requires AI configuration (.specman/ai.json).",
                """{"type":"object","properties":{"specId":{"type":"string"},"requirementId":{"type":"string"}},"required":["specId","requirementId"]}"""),
            Tool("ai_draft_requirement", "Ask the configured AI provider to draft a requirement (title, description, criteria) from a plain-language intent. Does not save anything; review then add_requirement.",
                """{"type":"object","properties":{"prompt":{"type":"string"},"specId":{"type":"string"}},"required":["prompt"]}"""),
            Tool("ai_explain_failures", "Ask the configured AI provider to explain the latest run's failures/blockages and suggest next steps.",
                """{"type":"object","properties":{}}""")
        ),
    };

    private async Task<JsonObject> ToolsCall(JsonObject request, CancellationToken ct)
    {
        var name = request["params"]?["name"]?.GetValue<string>() ?? "";
        var args = request["params"]?["arguments"]?.AsObject() ?? new JsonObject();
        try
        {
            var result = await DispatchToolAsync(name, args, ct);
            return new JsonObject
            {
                ["content"] = new JsonArray(new JsonObject
                {
                    ["type"] = "text",
                    ["text"] = JsonSerializer.Serialize(result, WorkspaceService.Options),
                }),
            };
        }
        catch (Exception ex)
        {
            return new JsonObject
            {
                ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = ex.Message }),
                ["isError"] = true,
            };
        }
    }

    private async Task<object> DispatchToolAsync(string name, JsonObject args, CancellationToken ct)
    {
        string Req(string field) => args[field]?.GetValue<string>()
            ?? throw new ArgumentException($"Missing required argument '{field}'.");
        string? Opt(string field) => args[field] is null ? null : args[field]!.GetValue<string>();

        switch (name)
        {
            case "list_specifications":
                return _ws.LoadSpecs().Select(s => new
                {
                    s.Id, s.Title, s.Revision,
                    Groups = SpecTree.CountGroups(s.Nodes),
                    Requirements = SpecTree.Requirements(s.Nodes).Count(),
                    Criteria = SpecTree.Requirements(s.Nodes).Sum(r => r.AcceptanceCriteria.Count),
                }).ToList();

            case "get_specification":
                return _ws.LoadSpec(Req("id")) ?? throw new SpecNotFoundException(Req("id"));

            case "create_specification":
                return _ws.CreateSpec(Req("title"), Opt("description") ?? "");

            case "set_project_rules":
            {
                var spec = Load(Req("specId"));
                List<string>? ArrOf(string field) => args[field] is JsonArray a
                    ? a.Select(i => i?.GetValue<string>() ?? "").Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s.Trim()).ToList()
                    : null;
                if (ArrOf("runtimes") is { } rt) spec.ProjectRules.Runtimes = rt;
                if (ArrOf("libraries") is { } lib) spec.ProjectRules.Libraries = lib;
                if (ArrOf("tools") is { } tools) spec.ProjectRules.Tools = tools;
                if (ArrOf("skills") is { } skills) spec.ProjectRules.Skills = skills;
                if (Opt("notes") is { } notes) spec.ProjectRules.Notes = notes;
                return _ws.SaveSpec(spec);
            }

            case "add_group":
            {
                var spec = Load(Req("specId"));
                var group = new GroupNode { Id = WorkspaceService.NewGroupId(), Title = Req("title"), Description = Opt("description") ?? "" };
                var parentId = Opt("parentGroupId");
                if (parentId is null) spec.Nodes.Add(group);
                else
                {
                    var parent = FindGroup(spec, parentId) ?? throw new SpecNotFoundException(parentId);
                    parent.Children.Add(group);
                }
                return _ws.SaveSpec(spec);
            }

            case "add_requirement":
            {
                var spec = Load(Req("specId"));
                var req = new RequirementNode
                {
                    Id = IdGenerator.NextRequirementId(spec.Id, new[] { spec }),
                    Title = Req("title"),
                    Description = Opt("description") ?? "",
                };
                if (args["criteria"] is JsonArray arr)
                    foreach (var item in arr)
                    {
                        var text = item?.GetValue<string>()?.Trim();
                        if (!string.IsNullOrWhiteSpace(text))
                            req.AcceptanceCriteria.Add(new AcceptanceCriterion { Id = IdGenerator.NextCriterionId(req), Description = text });
                    }
                var groupId = Opt("groupId");
                if (groupId is null) spec.Nodes.Add(req);
                else (FindGroup(spec, groupId) ?? throw new SpecNotFoundException(groupId)).Children.Add(req);
                _ws.SaveSpec(spec);
                return new { id = req.Id, specId = spec.Id, title = req.Title, criteria = req.AcceptanceCriteria.Select(c => c.Id).ToList() };
            }

            case "add_criterion":
                return AddCriteria(Req("specId"), Req("requirementId"), new[] { Req("description") });

            case "add_criteria":
            {
                var descriptions = args["descriptions"] is JsonArray arr
                    ? arr.Select(i => i?.GetValue<string>() ?? "").Where(s => !string.IsNullOrWhiteSpace(s)).ToList()
                    : new List<string>();
                if (descriptions.Count == 0) throw new ArgumentException("'descriptions' must contain at least one non-empty bullet.");
                return AddCriteria(Req("specId"), Req("requirementId"), descriptions);
            }

            case "update_requirement":
            {
                var spec = Load(Req("specId"));
                var req = FindReq(spec, Req("requirementId"));
                if (Opt("title") is { } t) req.Title = t;
                if (Opt("description") is { } d) req.Description = d;
                return _ws.SaveSpec(spec);
            }

            case "get_report":
                return ReportService.Build(_ws);

            case "list_uncovered":
            {
                var wanted = args["states"] is JsonArray arr
                    ? arr.Select(i => i?.GetValue<string>() ?? "").Where(s => s.Length > 0).ToHashSet(StringComparer.OrdinalIgnoreCase)
                    : new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "notCovered", "notRun" };
                var report = ReportService.Build(_ws);
                return report.Requirements
                    .Where(r => wanted.Contains(r.State))
                    .Select(r => new
                    {
                        requirementId = r.RequirementId, r.Title, specId = r.SpecId, state = r.State, testCount = r.TestCount,
                        uncoveredTargets = r.Targets.Where(t => wanted.Contains(t.State)).Select(t => t.TargetId).ToList(),
                    }).ToList();
            }

            case "get_requirement_status":
            {
                var report = ReportService.Build(_ws);
                var reqId = Req("requirementId");
                var found = report.Requirements.FirstOrDefault(r =>
                    string.Equals(r.RequirementId, reqId, StringComparison.OrdinalIgnoreCase) &&
                    (Opt("specId") is null || string.Equals(r.SpecId, Opt("specId"), StringComparison.OrdinalIgnoreCase)));
                return found ?? throw new SpecNotFoundException(reqId);
            }

            case "run_tests":
            {
                var previous = _ws.LoadRuns().LastOrDefault();
                var run = await new TestRunner(_ws).RunAllAsync(ct);
                var regressions = RegressionDetector.Detect(_ws.LoadSpecs(), AssociationDiscovery.Scan(_ws.RootDir), previous, run);
                return new { run, regressions };
            }

            case "get_run":
                return _ws.LoadRun(Req("runId")) ?? throw new SpecNotFoundException(Req("runId"));

            case "list_runs":
                return ReportService.Build(_ws).Runs;

            case "generate_test_stubs":
            {
                var spec = Load(Req("specId"));
                var req = FindReq(spec, Req("requirementId"));
                return new { code = TestStubGenerator.Generate(req), requirementId = req.Id };
            }

            case "ai_suggest_criteria":
                return new { criteria = await Ai().SuggestCriteriaAsync(Req("specId"), Req("requirementId"), ct) };

            case "ai_draft_requirement":
                return await Ai().DraftRequirementAsync(Req("prompt"), Opt("specId"), ct);

            case "ai_explain_failures":
                return new { explanation = await Ai().ExplainFailuresAsync(ct) };

            default:
                throw new ArgumentException($"Unknown tool '{name}'. See tools/list.");
        }
    }

    private AiService Ai() => (_aiFactory ?? (() => AiService.Create(_ws)))();

    private SpecDocument Load(string id) =>
        _ws.LoadSpec(id) ?? throw new SpecNotFoundException(id);

    private static RequirementNode FindReq(SpecDocument spec, string requirementId) =>
        SpecTree.Requirements(spec.Nodes).FirstOrDefault(r => string.Equals(r.Id, requirementId, StringComparison.OrdinalIgnoreCase))
        ?? throw new SpecNotFoundException(requirementId);

    private static GroupNode? FindGroup(SpecDocument spec, string groupId)
    {
        foreach (var n in SpecTree.AllNodes(spec.Nodes))
            if (n is GroupNode g && string.Equals(g.Id, groupId, StringComparison.OrdinalIgnoreCase)) return g;
        return null;
    }

    private object AddCriteria(string specId, string requirementId, IReadOnlyList<string> descriptions)
    {
        var spec = Load(specId);
        var req = FindReq(spec, requirementId);
        var added = new List<string>();
        foreach (var text in descriptions)
        {
            var criterion = new AcceptanceCriterion { Id = IdGenerator.NextCriterionId(req), Description = text.Trim() };
            req.AcceptanceCriteria.Add(criterion);
            added.Add(criterion.Id);
        }
        _ws.SaveSpec(spec);
        return new { requirementId = req.Id, addedCriteria = added };
    }

    // ---- resources ----

    private JsonObject ResourcesList() => new()
    {
        ["resources"] = new JsonArray(
            Res("specman://specifications", "Specifications", "All specifications (summaries)."),
            Res("specman://report", "Verification report", "Full verification report as JSON."),
            Res("specman://runs", "Test runs", "Recorded test runs, newest first (summaries).")
        ),
    };

    private static JsonObject Res(string uri, string name, string description) => new()
    {
        ["uri"] = uri, ["name"] = name, ["description"] = description, ["mimeType"] = "application/json",
    };

    private Task<JsonObject> ResourcesRead(JsonObject request)
    {
        var uri = request["params"]?["uri"]?.GetValue<string>() ?? "";
        object payload;
        if (uri == "specman://specifications")
            payload = _ws.LoadSpecs().Select(s => new { s.Id, s.Title, s.Revision }).ToList();
        else if (uri == "specman://report")
            payload = ReportService.Build(_ws);
        else if (uri == "specman://runs")
            payload = ReportService.Build(_ws).Runs;
        else if (uri.StartsWith("specman://specifications/", StringComparison.Ordinal))
        {
            var id = uri["specman://specifications/".Length..];
            payload = Load(id);
        }
        else throw new ArgumentException($"Unknown resource '{uri}'. See resources/list; per-spec URIs look like specman://specifications/<id>.");
        return Task.FromResult(new JsonObject
        {
            ["contents"] = new JsonArray(new JsonObject
            {
                ["uri"] = uri,
                ["mimeType"] = "application/json",
                ["text"] = JsonSerializer.Serialize(payload, WorkspaceService.Options),
            }),
        });
    }

    // ---- prompts ----

    private JsonObject PromptsList() => new()
    {
        ["prompts"] = new JsonArray(
            new JsonObject
            {
                ["name"] = "draft_acceptance_criteria",
                ["description"] = "Draft testable acceptance-criteria bullet points for a requirement, then add them with add_criteria.",
                ["arguments"] = new JsonArray(Arg("requirement", "Requirement ID or plain-language requirement text", true)),
            },
            new JsonObject
            {
                ["name"] = "plan_uncovered_work",
                ["description"] = "Plan the next development steps from uncovered/failed criteria in the verification report.",
                ["arguments"] = new JsonArray(),
            },
            new JsonObject
            {
                ["name"] = "write_tests_for_requirement",
                ["description"] = "Write xUnit tests (with [SpecificationTest] tags) verifying a requirement's criteria.",
                ["arguments"] = new JsonArray(Arg("requirementId", "Requirement ID, e.g. USR-001", true))
            }
        ),
    };

    private static JsonObject Arg(string name, string description, bool required) => new()
    {
        ["name"] = name, ["description"] = description, ["required"] = required,
    };

    private JsonObject PromptsGet(JsonObject request)
    {
        var name = request["params"]?["name"]?.GetValue<string>() ?? "";
        var arguments = request["params"]?["arguments"]?.AsObject() ?? new JsonObject();
        string? ArgOf(string f) => arguments[f]?.GetValue<string>();

        string text = name switch
        {
            "draft_acceptance_criteria" =>
                $"Draft 3-6 concrete, independently testable acceptance criteria (bullet points) for this requirement:\n\n{ArgOf("requirement") ?? "(describe the requirement)"}\n\n" +
                "Then call specman_add_criteria (or add_criterion per bullet) to save them. Keep each bullet to one observable behaviour.",
            "plan_uncovered_work" =>
                "Use the specman_get_report and specman_list_uncovered tools to find requirements and criteria without passing evidence. " +
                "Summarise what is uncovered, failed or blocked, prioritise the highest-value next steps, and generate test stubs (generate_test_stubs) for the first few.",
            "write_tests_for_requirement" =>
                $"Write xUnit tests verifying requirement {ArgOf("requirementId") ?? "(given)"}. First fetch it with specman_get_specification / get_requirement_status. " +
                "Tag every test method with [SpecificationTest(\"<criterion id>\")] using the exact criterion IDs, one test per criterion where practical. " +
                "Use TODO comments instead of inventing project APIs, then call run_tests and report which criteria pass.",
            _ => throw new ArgumentException($"Unknown prompt '{name}'."),
        };

        return new JsonObject
        {
            ["description"] = name,
            ["messages"] = new JsonArray(new JsonObject
            {
                ["role"] = "user",
                ["content"] = new JsonObject { ["type"] = "text", ["text"] = text },
            }),
        };
    }
}

/// <summary>Newline-delimited JSON-RPC over stdin/stdout (the local MCP transport).</summary>
public static class McpStdio
{
    public static async Task RunAsync(WorkspaceService ws, TextReader input, TextWriter output, CancellationToken ct = default)
    {
        var handler = new McpHandler(ws);
        string? line;
        while ((line = await input.ReadLineAsync(ct)) is not null)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            JsonObject? request;
            try { request = JsonNode.Parse(line) as JsonObject; }
            catch (JsonException)
            {
                await output.WriteLineAsync("""{"jsonrpc":"2.0","id":null,"error":{"code":-32700,"message":"Parse error"}}""");
                await output.FlushAsync(ct);
                continue;
            }
            if (request is null) continue;
            var response = await handler.HandleAsync(request, ct);
            if (response is not null)
            {
                await output.WriteLineAsync(response.ToJsonString());
                await output.FlushAsync(ct);
            }
        }
    }
}
