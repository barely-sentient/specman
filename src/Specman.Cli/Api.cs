using System.ComponentModel.DataAnnotations;
using Specman.Core;

namespace Specman.Cli;

public sealed record CreateSpecRequest(
    [property: Required, StringLength(200, MinimumLength = 1)] string Title,
    string? Description);

public sealed record SaveSpecRequest(
    [property: Required, StringLength(200, MinimumLength = 1)] string Title,
    string? Description,
    List<SpecNode> Nodes);

public sealed record RunRequest;
public sealed record ManualConfirmRequest(bool Confirmed, string? ConfirmedBy);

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

        api.MapPut("/specifications/{id}", (string id, SaveSpecRequest req, WorkspaceService ws) =>
        {
            var existing = ws.LoadSpec(id) ?? throw new SpecNotFoundException(id);
            var doc = new SpecDocument
            {
                Id = existing.Id,
                Title = req.Title,
                Description = req.Description ?? "",
                Revision = existing.Revision,
                Nodes = req.Nodes ?? new List<SpecNode>(),
            };
            var saved = ws.SaveSpec(doc);
            return TypedResults.Ok(saved);
        }).WithName("SaveSpecification");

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
