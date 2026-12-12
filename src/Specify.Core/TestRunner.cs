using System.Diagnostics;
using System.Globalization;
using System.Xml.Linq;

namespace Specify.Core;

/// <summary>
/// Executes .NET test projects via the standard `dotnet test` infrastructure
/// and collects TRX results. The verification model stays independent of any
/// particular test framework.
/// </summary>
public sealed class TestRunner
{
    private readonly WorkspaceService _ws;
    public TestRunner(WorkspaceService ws) => _ws = ws;

    public async Task<RunRecord> RunAllAsync(CancellationToken ct = default)
    {
        var run = new RunRecord
        {
            Id = Guid.NewGuid().ToString("N"),
            StartedAt = DateTimeOffset.UtcNow,
            SpecRevisions = _ws.LoadSpecs().ToDictionary(s => s.Id, s => s.Revision, StringComparer.OrdinalIgnoreCase),
        };

        var projects = TestProjectDiscovery.Discover(_ws.RootDir);
        var associations = AssociationDiscovery.Scan(_ws.RootDir);
        var tmpRoot = Path.Combine(_ws.ResultsDir, "tmp-" + run.Id[..8]);
        Directory.CreateDirectory(tmpRoot);

        foreach (var project in projects)
        {
            ct.ThrowIfCancellationRequested();
            var (info, entries) = await RunProjectAsync(project, tmpRoot, ct);
            run.Projects.Add(info);
            run.Results.AddRange(entries);
            if (info.Status == "blocked")
            {
                // Tests we know belong to this project could not execute: record them as blocked,
                // never as passing.
                foreach (var testName in associations
                    .Where(a => string.Equals(a.ProjectPath, project, StringComparison.OrdinalIgnoreCase))
                    .Select(a => a.TestName).Distinct(StringComparer.OrdinalIgnoreCase))
                {
                    run.Results.Add(new TestResultEntry
                    {
                        TestName = testName, Outcome = "blocked", ProjectPath = project,
                        ErrorMessage = info.Error ?? "Test project did not run.",
                    });
                }
            }
        }

        run.FinishedAt = DateTimeOffset.UtcNow;
        try { Directory.Delete(tmpRoot, recursive: true); } catch (Exception) { }
        _ws.SaveRun(run);
        return run;
    }

    private async Task<(ProjectRunInfo Info, List<TestResultEntry> Entries)> RunProjectAsync(string project, string tmpRoot, CancellationToken ct)
    {
        var info = new ProjectRunInfo { ProjectPath = project, Status = "completed" };
        var resultsDir = Path.Combine(tmpRoot, Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(resultsDir);
        var trxPath = Path.Combine(resultsDir, "result.trx");

        var psi = new ProcessStartInfo("dotnet")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        psi.ArgumentList.Add("test");
        psi.ArgumentList.Add(project);
        psi.ArgumentList.Add("--nologo");
        psi.ArgumentList.Add("--logger");
        psi.ArgumentList.Add($"trx;LogFileName={trxPath}");
        psi.ArgumentList.Add("--results-directory");
        psi.ArgumentList.Add(resultsDir);

        string stdout, stderr;
        try
        {
            using var proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start dotnet test.");
            var outTask = proc.StandardOutput.ReadToEndAsync(ct);
            var errTask = proc.StandardError.ReadToEndAsync(ct);
            await proc.WaitForExitAsync(ct);
            stdout = await outTask; stderr = await errTask;
        }
        catch (Exception ex)
        {
            info.Status = "blocked";
            info.Error = $"Could not run tests: {ex.Message}";
            return (info, new List<TestResultEntry>());
        }

        if (!File.Exists(trxPath))
        {
            info.Status = "blocked";
            var tail = (stderr.Length > 0 ? stderr : stdout);
            info.Error = tail.Length > 2000 ? tail[^2000..] : tail;
            if (string.IsNullOrWhiteSpace(info.Error)) info.Error = "dotnet test produced no results (build failure?).";
            return (info, new List<TestResultEntry>());
        }

        var entries = TrxParser.Parse(trxPath, project);
        if (entries.Count == 0)
        {
            // dotnet test can exit 0 having discovered no tests at all. That is not a pass.
            info.Status = "blocked";
            info.Error = "dotnet test completed but no tests were discovered or executed. " +
                         "Check the project contains discoverable tests (e.g. [Fact]/[Test] methods).";
        }
        info.Total = entries.Count;
        info.Passed = entries.Count(e => e.Outcome == "passed");
        info.Failed = entries.Count(e => e.Outcome == "failed");
        return (info, entries);
    }

    /// <summary>Parse a TRX file into test result entries.</summary>
    public static IReadOnlyList<TestResultEntry> ParseTrx(string trxPath, string? projectPath = null) =>
        TrxParser.Parse(trxPath, projectPath);

    internal static class TrxParser
    {
        public static List<TestResultEntry> Parse(string trxPath, string? projectPath)
        {
            var doc = XDocument.Load(trxPath);
            var ns = doc.Root?.Name.Namespace;
            XName Q(string local) => ns is null || ns.NamespaceName.Length == 0 ? local : ns + local;

            // Map executionId -> (testName, className)
            var tests = new Dictionary<string, (string Name, string Class)>(StringComparer.OrdinalIgnoreCase);
            foreach (var ut in doc.Descendants(Q("UnitTest")))
            {
                var id = (string?)ut.Attribute("id");
                var name = (string?)ut.Attribute("name") ?? "";
                var method = ut.Descendants(Q("TestMethod")).FirstOrDefault();
                var cls = method is null ? "" : ((string?)method.Attribute("className") ?? "");
                if (id is not null) tests[id] = (name, cls);
            }

            var results = new List<TestResultEntry>();
            foreach (var r in doc.Descendants(Q("UnitTestResult")))
            {
                var execId = (string?)r.Attribute("executionId");
                var testName = (string?)r.Attribute("testName") ?? "";
                if (execId is not null && tests.TryGetValue(execId, out var t))
                {
                    if (!string.IsNullOrEmpty(t.Class) && !testName.Contains('.'))
                        testName = $"{t.Class}.{t.Name}";
                    else if (!string.IsNullOrEmpty(t.Class) && !testName.StartsWith(t.Class, StringComparison.Ordinal))
                        testName = $"{t.Class}.{t.Name}";
                }
                var outcomeRaw = (string?)r.Attribute("outcome") ?? "";
                var outcome = outcomeRaw.ToLowerInvariant() switch
                {
                    "passed" => "passed",
                    "failed" => "failed",
                    "notexecuted" => "notExecuted",
                    "error" => "error",
                    _ => "blocked",
                };
                var dur = 0.0;
                if (double.TryParse((string?)r.Attribute("duration"), NumberStyles.Any, CultureInfo.InvariantCulture, out var d))
                    dur = d; // TRX duration is "hh:mm:ss.fffffff" sometimes; parse best-effort below.
                if (dur == 0 && (string?)r.Attribute("duration") is { } durStr)
                    dur = ParseTrxDuration(durStr);

                var entry = new TestResultEntry
                {
                    TestName = testName,
                    Outcome = outcome,
                    DurationSeconds = dur,
                    ProjectPath = projectPath,
                    ErrorMessage = r.Descendants(Q("Message")).FirstOrDefault()?.Value,
                    ErrorStackTrace = r.Descendants(Q("StackTrace")).FirstOrDefault()?.Value,
                };
                results.Add(entry);
            }
            return results;
        }

        private static double ParseTrxDuration(string s)
        {
            // TRX durations look like "00:00:01.2345678"
            if (TimeSpan.TryParse(s, CultureInfo.InvariantCulture, out var ts)) return ts.TotalSeconds;
            return 0;
        }
    }
}
