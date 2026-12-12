using Specman.Core;

namespace Specman.Cli;

/// <summary>
/// The single write path for specification amendments, shared by MCP tools and the
/// `specman amend` CLI (stdin JSON operations) so every harness — MCP client, shell
/// script, or agent — amends identically: generated stable IDs, validation, revision
/// bumps, and history snapshots all come from WorkspaceService.
/// </summary>
public static class Amendments
{
    public static SpecDocument Load(WorkspaceService ws, string specId) =>
        ws.LoadSpec(specId) ?? throw new SpecNotFoundException(specId);

    public static RequirementNode FindReq(SpecDocument spec, string requirementId) =>
        SpecTree.Requirements(spec.Nodes).FirstOrDefault(r => string.Equals(r.Id, requirementId, StringComparison.OrdinalIgnoreCase))
        ?? throw new SpecNotFoundException(requirementId);

    public static GroupNode? FindGroup(SpecDocument spec, string groupId)
    {
        foreach (var n in SpecTree.AllNodes(spec.Nodes))
            if (n is GroupNode g && string.Equals(g.Id, groupId, StringComparison.OrdinalIgnoreCase)) return g;
        return null;
    }

    public static GroupNode RequireGroup(SpecDocument spec, string groupId) =>
        FindGroup(spec, groupId) ?? throw new SpecNotFoundException(groupId);

    public static SpecDocument SetProjectRules(WorkspaceService ws, string specId,
        List<string>? runtimes, List<string>? libraries, List<string>? tools, List<string>? skills, string? notes)
    {
        var spec = Load(ws, specId);
        if (runtimes is not null) spec.ProjectRules.Runtimes = runtimes;
        if (libraries is not null) spec.ProjectRules.Libraries = libraries;
        if (tools is not null) spec.ProjectRules.Tools = tools;
        if (skills is not null) spec.ProjectRules.Skills = skills;
        if (notes is not null) spec.ProjectRules.Notes = notes;
        return ws.SaveSpec(spec);
    }

    public static (SpecDocument Saved, string GroupId) AddGroup(
        WorkspaceService ws, string specId, string title, string? description, string? parentGroupId)
    {
        var spec = Load(ws, specId);
        var group = new GroupNode { Id = WorkspaceService.NewGroupId(), Title = title, Description = description ?? "" };
        if (parentGroupId is null) spec.Nodes.Add(group);
        else RequireGroup(spec, parentGroupId).Children.Add(group);
        return (ws.SaveSpec(spec), group.Id);
    }

    public static (SpecDocument Saved, string RequirementId, List<string> CriterionIds) AddRequirement(
        WorkspaceService ws, string specId, string title, string? groupId, string? description, IReadOnlyList<string> criteria)
    {
        var spec = Load(ws, specId);
        var req = new RequirementNode
        {
            Id = IdGenerator.NextRequirementId(spec.Id, new[] { spec }),
            Title = title,
            Description = description ?? "",
        };
        var ids = new List<string>();
        foreach (var text in criteria)
        {
            if (string.IsNullOrWhiteSpace(text)) continue;
            var criterion = new AcceptanceCriterion { Id = IdGenerator.NextCriterionId(req), Description = text.Trim() };
            req.AcceptanceCriteria.Add(criterion);
            ids.Add(criterion.Id);
        }
        if (groupId is null) spec.Nodes.Add(req);
        else RequireGroup(spec, groupId).Children.Add(req);
        ws.SaveSpec(spec);
        return (spec, req.Id, ids);
    }

    public static (SpecDocument Saved, List<string> AddedIds) AddCriteria(
        WorkspaceService ws, string specId, string requirementId, IReadOnlyList<string> descriptions)
    {
        var spec = Load(ws, specId);
        var req = FindReq(spec, requirementId);
        var added = new List<string>();
        foreach (var text in descriptions)
        {
            if (string.IsNullOrWhiteSpace(text)) continue;
            var criterion = new AcceptanceCriterion { Id = IdGenerator.NextCriterionId(req), Description = text.Trim() };
            req.AcceptanceCriteria.Add(criterion);
            added.Add(criterion.Id);
        }
        if (added.Count == 0) throw new ArgumentException("At least one non-empty criterion description is required.");
        return (ws.SaveSpec(spec), added);
    }

    public static SpecDocument UpdateRequirement(
        WorkspaceService ws, string specId, string requirementId, string? title, string? description)
    {
        var spec = Load(ws, specId);
        var req = FindReq(spec, requirementId);
        if (title is not null) req.Title = title;
        if (description is not null) req.Description = description;
        return ws.SaveSpec(spec);
    }
}
