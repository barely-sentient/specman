namespace Specman.Tests;

/// <summary>Isolated temporary project directory; deleted on dispose. Tests never touch real project data.</summary>
public sealed class TempWorkspace : IDisposable
{
    public string Root { get; }
    public TempWorkspace()
    {
        Root = Path.Combine(Path.GetTempPath(), "specman-tests-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(Root);
    }
    public void Dispose()
    {
        try { Directory.Delete(Root, recursive: true); } catch (Exception) { }
    }
}
