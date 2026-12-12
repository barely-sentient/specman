namespace Specify.Testing;

/// <summary>
/// Associates a test method (or every test method in a test class) with one or
/// more specification targets: a requirement id such as <c>USR-001</c> or an
/// acceptance-criterion id such as <c>USR-001-A</c>.
/// The attribute is discovered by source scan, so no naming convention is
/// required and the association works with any test framework.
/// </summary>
[AttributeUsage(AttributeTargets.Method | AttributeTargets.Class, AllowMultiple = true, Inherited = true)]
public sealed class SpecificationTestAttribute : Attribute
{
    public SpecificationTestAttribute(params string[] targetIds)
    {
        TargetIds = targetIds ?? Array.Empty<string>();
    }

    /// <summary>Specification requirement or acceptance-criterion ids verified by the test.</summary>
    public string[] TargetIds { get; }
}
