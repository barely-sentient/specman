using System.Text.Json.Serialization;

namespace Specify.Core;

/// <summary>One specification document stored as a single JSON file.</summary>
public sealed class SpecDocument
{
    public int SchemaVersion { get; set; } = 1;
    public string Id { get; set; } = "";
    public string Title { get; set; } = "";
    public string Description { get; set; } = "";
    /// <summary>Increments on every save; stored with each run/result for traceability.</summary>
    public int Revision { get; set; } = 1;
    public DateTimeOffset UpdatedAt { get; set; }
    public List<SpecNode> Nodes { get; set; } = new();
}

/// <summary>Base for a node in the specification tree. Serialised with a "type" discriminator.</summary>
[JsonPolymorphic(TypeDiscriminatorPropertyName = "type")]
[JsonDerivedType(typeof(GroupNode), "group")]
[JsonDerivedType(typeof(RequirementNode), "requirement")]
public abstract class SpecNode
{
    public string Id { get; set; } = "";
    public string Title { get; set; } = "";
}

public sealed class GroupNode : SpecNode
{
    public string Description { get; set; } = "";
    public List<SpecNode> Children { get; set; } = new();
}

public sealed class RequirementNode : SpecNode
{
    public string Description { get; set; } = "";
    public List<AcceptanceCriterion> AcceptanceCriteria { get; set; } = new();
    /// <summary>"automated" (default) or "manual".</summary>
    public string VerificationMode { get; set; } = "automated";
    public ManualConfirmation? ManualVerification { get; set; }
}

public sealed class ManualConfirmation
{
    public bool Confirmed { get; set; }
    public DateTimeOffset? ConfirmedAt { get; set; }
    public string? ConfirmedBy { get; set; }
}

public sealed class AcceptanceCriterion
{
    public string Id { get; set; } = "";
    public string Description { get; set; } = "";
}

/// <summary>.specification/project.json</summary>
public sealed class ProjectManifest
{
    public int SchemaVersion { get; set; } = 1;
    public string Name { get; set; } = "";
    public DateTimeOffset CreatedAt { get; set; }
}
