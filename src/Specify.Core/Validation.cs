namespace Specify.Core;

public sealed class SpecificationValidationException : Exception
{
    public SpecificationValidationException(IReadOnlyDictionary<string, string[]> errors)
        : base("Specification validation failed.") => Errors = errors;
    public IReadOnlyDictionary<string, string[]> Errors { get; }
}

public sealed class SpecNotFoundException : Exception
{
    public SpecNotFoundException(string id) : base($"Specification '{id}' was not found.") { }
}

/// <summary>Flattens the spec tree and validates identity/structure invariants.</summary>
public static class SpecTree
{
    public static IEnumerable<SpecNode> AllNodes(IEnumerable<SpecNode> nodes)
    {
        foreach (var node in nodes)
        {
            yield return node;
            if (node is GroupNode g)
                foreach (var child in AllNodes(g.Children)) yield return child;
        }
    }

    public static IEnumerable<RequirementNode> Requirements(IEnumerable<SpecNode> nodes) =>
        AllNodes(nodes).OfType<RequirementNode>();

    public static int CountGroups(IEnumerable<SpecNode> nodes) => AllNodes(nodes).OfType<GroupNode>().Count();
}

public static class SpecValidator
{
    /// <summary>Validate one document in isolation. Cross-document uniqueness is checked by callers via <see cref="ValidateAll"/>.</summary>
    public static void ValidateDocument(SpecDocument doc)
    {
        var errors = Collect(doc, null);
        if (errors.Count > 0)
            throw new SpecificationValidationException(errors.ToDictionary(e => e.Key, e => e.Value.ToArray()));
    }

    public static Dictionary<string, List<string>> ValidateAll(IReadOnlyList<SpecDocument> docs)
    {
        Dictionary<string, List<string>>? combined = null;
        void Merge(Dictionary<string, List<string>> e)
        {
            combined ??= new();
            foreach (var (k, v) in e)
            {
                if (!combined.TryGetValue(k, out var list)) combined[k] = list = new();
                list.AddRange(v);
            }
        }
        foreach (var d in docs) Merge(Collect(d, docs));
        return combined ?? new();
    }

    private static Dictionary<string, List<string>> Collect(SpecDocument doc, IReadOnlyList<SpecDocument>? all)
    {
        var errors = new Dictionary<string, List<string>>();
        void Add(string field, string msg)
        {
            if (!errors.TryGetValue(field, out var l)) errors[field] = l = new();
            l.Add(msg);
        }

        if (string.IsNullOrWhiteSpace(doc.Id)) Add("id", "Specification id is required.");
        if (string.IsNullOrWhiteSpace(doc.Title)) Add("title", "Specification title is required.");

        var seen = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        void Register(string id, string path)
        {
            if (string.IsNullOrWhiteSpace(id)) { Add(path, "Id is required."); return; }
            if (!seen.TryAdd(id, path)) Add(path, $"Duplicate id '{id}' (also at {seen[id]}). Ids must be stable and unique.");
        }

        foreach (var node in SpecTree.AllNodes(doc.Nodes))
        {
            var path = $"nodes[{node.Id}]";
            Register(node.Id, path + ".id");
            if (string.IsNullOrWhiteSpace(node.Title)) Add(path + ".title", "Title is required.");
            if (node is RequirementNode req)
            {
                if (!string.Equals(req.VerificationMode, "automated", StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(req.VerificationMode, "manual", StringComparison.OrdinalIgnoreCase))
                    Add(path + ".verificationMode", "Verification mode must be 'automated' or 'manual'.");
                foreach (var c in req.AcceptanceCriteria)
                {
                    Register(c.Id, $"{path}.acceptanceCriteria[{c.Id}].id");
                    if (string.IsNullOrWhiteSpace(c.Description))
                        Add($"{path}.acceptanceCriteria[{c.Id}].description", "Criterion description is required.");
                }
            }
        }

        if (all is not null)
        {
            var global = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var d in all)
            {
                foreach (var node in SpecTree.AllNodes(d.Nodes))
                {
                    var ids = new[] { node.Id }.Concat(node is RequirementNode r ? r.AcceptanceCriteria.Select(c => c.Id) : Array.Empty<string>());
                    foreach (var id in ids)
                        if (!global.Add(id)) Add("nodes", $"Id '{id}' is used in more than one specification.");
                }
            }
        }
        return errors;
    }
}

/// <summary>Generates stable, human-readable ids for new nodes.</summary>
public static class IdGenerator
{
    public static string NextRequirementId(string specId, IEnumerable<SpecDocument> existing)
    {
        var prefix = WorkspaceService.PrefixFor(specId);
        var max = 0;
        foreach (var req in existing.SelectMany(d => SpecTree.Requirements(d.Nodes)))
        {
            var tail = req.Id.Length > prefix.Length ? req.Id[(prefix.Length + 1)..] : "";
            if (req.Id.StartsWith(prefix + "-", StringComparison.OrdinalIgnoreCase) && int.TryParse(tail, out var n))
                max = Math.Max(max, n);
        }
        return $"{prefix}-{(max + 1):000}";
    }

    public static string NextCriterionId(RequirementNode req)
    {
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var c in req.AcceptanceCriteria)
        {
            var suffix = c.Id.Length > req.Id.Length ? c.Id[(req.Id.Length + 1)..] : "";
            if (suffix.Length == 1) used.Add(suffix.ToUpperInvariant());
        }
        for (var ch = 'A'; ch <= 'Z'; ch++)
            if (!used.Contains(ch.ToString())) return $"{req.Id}-{ch}";
        return $"{req.Id}-{(req.AcceptanceCriteria.Count + 1)}";
    }
}
