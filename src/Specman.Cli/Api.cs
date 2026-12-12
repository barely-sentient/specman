using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using System.Threading.Channels;
using System.Text.Json.Nodes;
using Specman.Core;
using Specman.Core.Ai;

namespace Specman.Cli;

public sealed record CreateSpecRequest(
    [property: Required, StringLength(200, MinimumLength = 1)] string Title,
    string? Description);

public sealed record SaveSpecRequest(
    [property: Required, StringLength(200, MinimumLength = 1)] string Title,
    string? Description,
    List<SpecNode> Nodes,
    long? ClientSeq = null,
    ProjectRules? ProjectRules = null);

public sealed record RunRequest;
public sealed record ManualConfirmRequest(bool Confirmed, string? ConfirmedBy);

public sealed record AiConfigRequest(bool Enabled, string Provider, string? Model, string? BaseUrl, string? ApiKeyEnv, string? ApiKey = null);
public sealed record AiChatRequest(List<AiMessageDto> Messages);
public sealed record AiMessageDto(string Role, string Content);
public sealed record AiSuggestCriteriaRequest(string SpecId, string RequirementId);
public sealed record AiDraftRequest(string Prompt, string? SpecId);
public sealed record AiSuggestTestsRequest(string SpecId, string RequirementId);
public sealed record AiSuggestRulesRequest(string SpecId);
public sealed record AiSuggestRequirementsRequest(string SpecId, string GroupId);
public sealed record AiSuggestTextRequest(string Prompt, string? SpecId);
public sealed record AiImproveRequest(string CurrentText, string? Instruction, string? Context);
public sealed record AiSculptRequest(string Overview);

/// <summary>
/// Thin HTTP layer over Specman.Core services (per Savo dotnet-http: DTOs in/out,
/// no business logic in endpoints, ProblemDetails for errors). Local-first tool:
/// bound to loopback, no auth, same-origin editor only.
/// </summary>
public static class SpecmanApi
{
    public static void MapSpecmanApi(this WebApplication app)
    {
        var api = app.MapGroup("/api/v1").WithTags("Specman");

        api.MapGet("/health", (WorkspaceService ws) => TypedResults.Ok(new
        {
            status = "ok",
            root = ws.RootDir,
            initialised = ws.IsInitialised,
        })).WithName("Health");

        api.MapGet("/workspace", (WorkspaceService ws) =>
        {
            var manifest = ws.IsInitialised ? ws.ReadManifest() : null;
            return TypedResults.Ok(new { root = ws.RootDir, initialised = ws.IsInitialised, name = manifest?.Name ?? new DirectoryInfo(ws.RootDir).Name });
        }).WithName("GetWorkspace");

        api.MapPost("/workspace/init", (WorkspaceService ws) =>
        {
            var m = ws.Init();
            return TypedResults.Ok(new { root = ws.RootDir, name = m.Name, createdAt = m.CreatedAt });
        }).WithName("InitWorkspace");

        api.MapGet("/specifications", (WorkspaceService ws)
            => TypedResults.Ok(ws.LoadSpecs().Select(ToSummary).ToList()))
            .WithName("ListSpecifications");

        api.MapPost("/specifications", (CreateSpecRequest req, WorkspaceService ws) =>
        {
            var doc = ws.CreateSpec(req.Title, req.Description ?? "");
            var summary = ToSummary(doc);
            return TypedResults.Created($"/api/v1/specifications/{doc.Id}", summary);
        }).WithName("CreateSpecification");

        api.MapGet("/specifications/{id}", (string id, WorkspaceService ws) =>
        {
            var doc = ws.LoadSpec(id) ?? throw new SpecNotFoundException(id);
            return TypedResults.Ok(doc);
        }).WithName("GetSpecification");

        IResult SaveSpecHandler(string id, SaveSpecRequest req, WorkspaceService ws)
        {
            var existing = ws.LoadSpec(id) ?? throw new SpecNotFoundException(id);
            var doc = new SpecDocument
            {
                Id = existing.Id,
                Title = req.Title,
                Description = req.Description ?? "",
                Revision = existing.Revision,
                ProjectRules = req.ProjectRules ?? existing.ProjectRules ?? new ProjectRules(),
                Nodes = req.Nodes ?? new List<SpecNode>(),
            };
            var saved = ws.SaveSpec(doc, req.ClientSeq ?? 0);
            return TypedResults.Ok(saved);
        }

        api.MapPut("/specifications/{id}", SaveSpecHandler).WithName("SaveSpecification");
        // POST alias so the editor can flush pending edits via navigator.sendBeacon on tab close
        // (beacons can only POST). Same payload, same handler.
        api.MapPost("/specifications/{id}/save", SaveSpecHandler).WithName("SaveSpecificationBeacon");

        api.MapDelete("/specifications/{id}", (string id, WorkspaceService ws) =>
        {
            if (!ws.DeleteSpec(id)) throw new SpecNotFoundException(id);
            return TypedResults.NoContent();
        }).WithName("DeleteSpecification");

        api.MapPost("/specifications/{id}/requirements/{requirementId}/manual-confirmation",
            (string id, string requirementId, ManualConfirmRequest req, WorkspaceService ws) =>
            {
                var doc = ws.LoadSpec(id) ?? throw new SpecNotFoundException(id);
                var requirement = SpecTree.Requirements(doc.Nodes)
                    .FirstOrDefault(r => string.Equals(r.Id, requirementId, StringComparison.OrdinalIgnoreCase))
                    ?? throw new SpecNotFoundException(requirementId);
                requirement.VerificationMode = "manual";
                requirement.ManualVerification = new ManualConfirmation
                {
                    Confirmed = req.Confirmed,
                    ConfirmedAt = req.Confirmed ? DateTimeOffset.UtcNow : null,
                    ConfirmedBy = req.ConfirmedBy ?? "local",
                };
                return TypedResults.Ok(ws.SaveSpec(doc));
            }).WithName("ConfirmManualVerification");

        api.MapGet("/report", (WorkspaceService ws) => TypedResults.Ok(ReportService.Build(ws)))
            .WithName("GetReport");

        api.MapGet("/runs", (WorkspaceService ws) => TypedResults.Ok(ReportService.Build(ws).Runs))
            .WithName("ListRuns");

        api.MapGet("/runs/{runId}", (string runId, WorkspaceService ws) =>
        {
            var run = ws.LoadRun(runId) ?? throw new SpecNotFoundException(runId);
            return TypedResults.Ok(run);
        }).WithName("GetRun");

        api.MapGet("/test-projects", (WorkspaceService ws) =>
            TypedResults.Ok(TestProjectDiscovery.Discover(ws.RootDir)
                .Select(p => Path.GetRelativePath(ws.RootDir, p)).ToList()))
            .WithName("ListTestProjects");

        api.MapGet("/associations", (WorkspaceService ws) =>
            TypedResults.Ok(AssociationDiscovery.Scan(ws.RootDir)))
            .WithName("ListAssociations");

        api.MapPost("/runs", async (WorkspaceService ws, CancellationToken ct) =>
        {
            var runner = new TestRunner(ws);
            var run = await runner.RunAllAsync(ct);
            return TypedResults.Ok(run);
        }).WithName("RunTests");

        // ---- AI assistance (provider configured in .specman/ai.json / SPECMAN_AI_* env) ----

        api.MapGet("/ai/status", async (WorkspaceService ws, HttpClient http, CancellationToken ct) =>
            TypedResults.Ok(await AiService.Create(ws, http).GetStatusAsync(ct)))
            .WithName("AiStatus");

        api.MapGet("/ai/models", async (WorkspaceService ws, HttpClient http, CancellationToken ct) =>
            TypedResults.Ok(await AiService.Create(ws, http).ListModelsAsync(ct)))
            .WithName("AiModels");

        api.MapPost("/ai/opencode-signin", () =>
        {
            var (launched, browserOpened, instructions) = OpenCodeSignIn.TryLaunch();
            return TypedResults.Ok(new { launched, browserOpened, instructions });
        }).WithName("AiOpenCodeSignIn");

        api.MapPut("/ai/config", (AiConfigRequest req, WorkspaceService ws) =>
        {
            var existing = AiConfig.Load(ws.RootDir);
            var config = new AiConfig
            {
                Enabled = req.Enabled,
                Provider = req.Provider,
                Model = req.Model,
                BaseUrl = req.BaseUrl,
                ApiKeyEnv = req.ApiKeyEnv,
                // Blank/absent key in the request preserves the stored one (form fields resubmit empty).
                ApiKey = !string.IsNullOrWhiteSpace(req.ApiKey) ? req.ApiKey : existing.ApiKey,
            };
            _ = AiPresets.For(config.Provider); // validates provider name (AiNotConfigured -> 400)
            config.Save(ws.RootDir);
            return TypedResults.Ok(new { config.Provider, config.Model, config.BaseUrl, config.Enabled });
        }).WithName("SaveAiConfig");

        api.MapPost("/ai/chat", async (AiChatRequest req, WorkspaceService ws, HttpClient http, CancellationToken ct) =>
        {
            var reply = await AiService.Create(ws, http).ChatAsync(
                req.Messages.Select(m => new AiChatMessage(m.Role, m.Content)).ToList(), ct);
            return TypedResults.Ok(new { reply });
        }).WithName("AiChat");

        api.MapPost("/ai/suggest-criteria", async (AiSuggestCriteriaRequest req, WorkspaceService ws, HttpClient http, CancellationToken ct) =>
        {
            var criteria = await AiService.Create(ws, http).SuggestCriteriaAsync(req.SpecId, req.RequirementId, ct);
            return TypedResults.Ok(new { criteria });
        }).WithName("AiSuggestCriteria");

        api.MapPost("/ai/draft-requirement", async (AiDraftRequest req, WorkspaceService ws, HttpClient http, CancellationToken ct) =>
        {
            var draft = await AiService.Create(ws, http).DraftRequirementAsync(req.Prompt, req.SpecId, ct);
            return TypedResults.Ok(draft);
        }).WithName("AiDraftRequirement");

        api.MapPost("/ai/suggest-tests", async (AiSuggestTestsRequest req, WorkspaceService ws, HttpClient http, CancellationToken ct) =>
        {
            var suggestion = await AiService.Create(ws, http).SuggestTestsAsync(req.SpecId, req.RequirementId, ct);
            return TypedResults.Ok(suggestion);
        }).WithName("AiSuggestTests");

        api.MapPost("/ai/suggest-project-rules", async (AiSuggestRulesRequest req, WorkspaceService ws, HttpClient http, CancellationToken ct) =>
        {
            var rules = await AiService.Create(ws, http).SuggestProjectRulesAsync(req.SpecId, ct);
            return TypedResults.Ok(rules);
        }).WithName("AiSuggestProjectRules");

        api.MapPost("/ai/suggest-requirements", async (AiSuggestRequirementsRequest req, WorkspaceService ws, HttpClient http, CancellationToken ct) =>
        {
            var requirements = await AiService.Create(ws, http).SuggestRequirementsForGroupAsync(req.SpecId, req.GroupId, ct);
            return TypedResults.Ok(new { requirements });
        }).WithName("AiSuggestRequirementsForGroup");

        api.MapPost("/ai/suggest-groups", async (AiSuggestRequirementsRequest req, WorkspaceService ws, HttpClient http, CancellationToken ct) =>
        {
            var groups = await AiService.Create(ws, http).SuggestGroupsAsync(req.SpecId, req.GroupId, ct);
            return TypedResults.Ok(new { groups });
        }).WithName("AiSuggestGroups");

        api.MapPost("/ai/suggest-text", async (AiSuggestTextRequest req, WorkspaceService ws, HttpClient http, CancellationToken ct) =>
        {
            var text = await AiService.Create(ws, http).SuggestTextAsync(req.Prompt, req.SpecId, ct);
            return TypedResults.Ok(new { text });
        }).WithName("AiSuggestText");

        api.MapGet("/savo/skills", async (CancellationToken ct) =>
            TypedResults.Ok(await SavoSkillsService.ListAsync(ct)))
            .WithName("ListSavoSkills");

        api.MapPost("/ai/sculpt", async (AiSculptRequest req, WorkspaceService ws, HttpClient http, CancellationToken ct) =>
        {
            // Give the planner the live Savo catalogue so it can reference real skill names.
            IReadOnlyList<string> savoSkills = Array.Empty<string>();
            try { savoSkills = (await SavoSkillsService.ListAsync(ct)).Select(s => s.Name).ToList(); }
            catch (Exception) { /* Savo CLI optional — sculpting still works without it */ }
            var modules = await AiService.Create(ws, http).SculptSpecificationAsync(req.Overview, savoSkills, ct);
            return TypedResults.Ok(new { modules });
        }).WithName("AiSculptSpecification");

        // Streaming sculpt: NDJSON progress events (planning/planned/module) then a final result/error line.
        api.MapGet("/ai/sculpt/stream", async (string overview, WorkspaceService ws, HttpClient http, HttpContext httpContext, CancellationToken ct) =>
        {
            IReadOnlyList<string> savoSkills = Array.Empty<string>();
            try { savoSkills = (await SavoSkillsService.ListAsync(ct)).Select(s => s.Name).ToList(); }
            catch (Exception) { /* Savo CLI optional */ }

            httpContext.Response.ContentType = "application/x-ndjson";
            httpContext.Response.Headers.CacheControl = "no-cache";

            var channel = Channel.CreateUnbounded<AiService.SculptProgress>();
            List<AiService.SculptModule>? modules = null;
            string? error = null;
            var sculptTask = Task.Run(async () =>
            {
                try
                {
                    modules = await AiService.Create(ws, http).SculptSpecificationAsync(overview, savoSkills, ct, p => channel.Writer.TryWrite(p));
                }
                catch (Exception ex) { error = ex.Message; }
                finally { channel.Writer.TryComplete(); }
            });

            await using var writer = new StreamWriter(httpContext.Response.Body);
            // NDJSON needs compact single-line JSON (WorkspaceService.Options indents for files).
            var compact = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
            try
            {
                await foreach (var p in channel.Reader.ReadAllAsync(ct))
                {
                    await writer.WriteLineAsync(JsonSerializer.Serialize(
                        new { type = p.Stage, index = p.Index, total = p.Total, title = p.Title, failed = p.Failed, titles = p.Titles }, compact));
                    await writer.FlushAsync(ct);
                }
                await sculptTask;
                if (error is not null)
                    await writer.WriteLineAsync(JsonSerializer.Serialize(new { type = "error", message = error }, compact));
                else
                    await writer.WriteLineAsync(JsonSerializer.Serialize(new { type = "result", modules }, compact));
                await writer.FlushAsync(ct);
            }
            catch (OperationCanceledException) { /* client cancelled (Cancel button / tab close) */ }
        }).WithName("AiSculptStream");

        api.MapPost("/ai/improve", async (AiImproveRequest req, WorkspaceService ws, HttpClient http, CancellationToken ct) =>
        {
            var suggestedText = await AiService.Create(ws, http).ImproveTextAsync(req.CurrentText, req.Instruction, req.Context, ct);
            return TypedResults.Ok(new { suggestedText });
        }).WithName("AiImproveText");

        api.MapPost("/ai/explain-failures", async (WorkspaceService ws, HttpClient http, CancellationToken ct) =>
        {
            var explanation = await AiService.Create(ws, http).ExplainFailuresAsync(ct);
            return TypedResults.Ok(new { explanation });
        }).WithName("AiExplainFailures");

        // ---- MCP over HTTP (same handler as the stdio `specman mcp` transport) ----

        api.MapPost("/mcp", async (JsonElement body, WorkspaceService ws, HttpClient http, CancellationToken ct) =>
        {
            var handler = new McpHandler(ws, () => AiService.Create(ws, http));
            var request = JsonNode.Parse(body.GetRawText()) as JsonObject
                ?? throw new JsonException("MCP request must be a JSON object.");
            var response = await handler.HandleAsync(request, ct);
            if (response is null) return Results.Accepted();
            return Results.Json(response);
        }).WithName("McpHttp");
    }

    private static SpecSummary ToSummary(SpecDocument doc)
    {
        var reqs = SpecTree.Requirements(doc.Nodes).ToList();
        return new SpecSummary
        {
            Id = doc.Id,
            Title = doc.Title,
            Revision = doc.Revision,
            Groups = SpecTree.CountGroups(doc.Nodes),
            Requirements = reqs.Count,
            Criteria = reqs.Sum(r => r.AcceptanceCriteria.Count),
        };
    }
}
