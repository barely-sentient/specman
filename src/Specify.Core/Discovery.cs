using System.Xml.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Specify.Core;

public sealed class TestAssociation
{
    /// <summary>Requirement or criterion id, e.g. USR-001 or USR-001-A.</summary>
    public string TargetId { get; set; } = "";
    /// <summary>Fully qualified test name as reported by the test runner (Namespace.Class.Method).</summary>
    public string TestName { get; set; } = "";
    public string? ProjectPath { get; set; }
    public string? SourceFile { get; set; }
}

/// <summary>
/// Discovers [SpecificationTest(...)] associations by parsing C# sources with Roslyn.
/// No naming convention is required; the attribute may sit on a method or on its class.
/// </summary>
public sealed class AssociationDiscovery
{
    private static readonly string[] SkipDirs = { "bin", "obj", ".specification", ".savo", "node_modules", ".git" };

    public static IReadOnlyList<TestAssociation> Scan(string rootDir)
    {
        var results = new List<TestAssociation>();
        foreach (var file in EnumerateSources(rootDir))
        {
            try { ScanFile(file, results); }
            catch (Exception) { /* a single unparsable file must not break discovery */ }
        }
        return results
            .OrderBy(a => a.TargetId, StringComparer.OrdinalIgnoreCase)
            .ThenBy(a => a.TestName, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public static IEnumerable<string> EnumerateSources(string rootDir) =>
        Directory.EnumerateFiles(rootDir, "*.cs", SearchOption.AllDirectories)
            .Where(f => !IsSkipped(f, rootDir));

    private static bool IsSkipped(string path, string root)
    {
        var rel = Path.GetRelativePath(root, path);
        return rel.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            .Any(seg => SkipDirs.Contains(seg, StringComparer.OrdinalIgnoreCase));
    }

    private static void ScanFile(string file, List<TestAssociation> results)
    {
        var tree = CSharpSyntaxTree.ParseText(File.ReadAllText(file), path: file);
        var root = tree.GetRoot();
        var projectPath = FindOwningProject(file);

        foreach (var cls in root.DescendantNodes().OfType<ClassDeclarationSyntax>())
        {
            var classTargets = AttributeTargets(cls.AttributeLists);
            var className = FullyQualifiedTypeName(cls);
            foreach (var method in cls.Members.OfType<MethodDeclarationSyntax>())
            {
                var methodTargets = AttributeTargets(method.AttributeLists);
                var targets = classTargets.Concat(methodTargets).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                if (targets.Count == 0) continue;
                var testName = $"{className}.{method.Identifier.Text}";
                foreach (var t in targets)
                    results.Add(new TestAssociation { TargetId = t, TestName = testName, ProjectPath = projectPath, SourceFile = file });
            }
        }
    }

    private static List<string> AttributeTargets(SyntaxList<AttributeListSyntax> lists)
    {
        var targets = new List<string>();
        foreach (var attr in lists.SelectMany(l => l.Attributes))
        {
            var name = attr.Name.ToString();
            var simple = name[(name.LastIndexOf('.') + 1)..];
            if (!simple.Equals("SpecificationTest", StringComparison.OrdinalIgnoreCase) &&
                !simple.Equals("SpecificationTestAttribute", StringComparison.OrdinalIgnoreCase))
                continue;
            if (attr.ArgumentList is null) continue;
            foreach (var arg in attr.ArgumentList.Arguments)
            {
                if (arg.Expression is LiteralExpressionSyntax lit && lit.Token.Value is string s && !string.IsNullOrWhiteSpace(s))
                    targets.Add(s.Trim());
            }
        }
        return targets;
    }

    private static string FullyQualifiedTypeName(ClassDeclarationSyntax cls)
    {
        // Namespace (either form) + enclosing type chain (nested classes joined with '.').
        var parts = new List<string>();
        var ns = cls.Ancestors().OfType<NamespaceDeclarationSyntax>().FirstOrDefault()?.Name.ToString()
              ?? cls.Ancestors().OfType<FileScopedNamespaceDeclarationSyntax>().FirstOrDefault()?.Name.ToString();
        if (!string.IsNullOrEmpty(ns)) parts.Add(ns!);
        var typeChain = cls.Ancestors().OfType<TypeDeclarationSyntax>().Select(t => t.Identifier.Text).Reverse();
        parts.AddRange(typeChain);
        parts.Add(cls.Identifier.Text);
        return string.Join(".", parts);
    }

    private static string? FindOwningProject(string sourceFile)
    {
        var dir = Path.GetDirectoryName(sourceFile);
        while (dir is not null)
        {
            var csproj = Directory.EnumerateFiles(dir, "*.csproj").FirstOrDefault();
            if (csproj is not null) return csproj;
            dir = Path.GetDirectoryName(dir);
        }
        return null;
    }
}

/// <summary>Finds .NET test projects under a workspace root.</summary>
public static class TestProjectDiscovery
{
    public static IReadOnlyList<string> Discover(string rootDir)
    {
        var found = new List<string>();
        foreach (var proj in Directory.EnumerateFiles(rootDir, "*.csproj", SearchOption.AllDirectories))
        {
            var rel = Path.GetRelativePath(rootDir, proj);
            if (rel.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                    .Any(s => s.Equals(".specification", StringComparison.OrdinalIgnoreCase) ||
                              s.Equals(".savo", StringComparison.OrdinalIgnoreCase) ||
                              s.Equals("bin", StringComparison.OrdinalIgnoreCase) ||
                              s.Equals("obj", StringComparison.OrdinalIgnoreCase)))
                continue;
            if (!IsTestProject(proj)) continue;
            found.Add(proj);
        }
        return found.OrderBy(p => p, StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static bool IsTestProject(string csproj)
    {
        try
        {
            var doc = XDocument.Load(csproj);
            foreach (var el in doc.Descendants())
            {
                if (el.Name.LocalName == "IsTestProject" && bool.TryParse(el.Value, out var b) && b) return true;
                if (el.Name.LocalName == "PackageReference")
                {
                    var inc = (string?)el.Attribute("Include") ?? "";
                    if (inc.Contains("Microsoft.NET.Test.Sdk", StringComparison.OrdinalIgnoreCase) ||
                        inc.Contains("xunit", StringComparison.OrdinalIgnoreCase) ||
                        inc.Contains("NUnit", StringComparison.Ordinal) ||
                        inc.Contains("MSTest", StringComparison.OrdinalIgnoreCase))
                        return true;
                }
            }
        }
        catch (Exception) { return false; }
        return false;
    }
}
