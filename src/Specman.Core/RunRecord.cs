using System.Text.Json.Serialization;

namespace Specman.Core;

public enum TestOutcome { Passed, Failed, Blocked, NotExecuted, Error }

public sealed class TestResultEntry
{
    public string TestName { get; set; } = "";
    public string Outcome { get; set; } = ""; // passed|failed|blocked|notExecuted|error
    public double DurationSeconds { get; set; }
    public string? ErrorMessage { get; set; }
    public string? ErrorStackTrace { get; set; }
    public string? ProjectPath { get; set; }
}

public sealed class ProjectRunInfo
{
    public string ProjectPath { get; set; } = "";
    public string Status { get; set; } = ""; // completed|blocked
    public string? Error { get; set; }
    public int Passed { get; set; }
    public int Failed { get; set; }
    public int Total { get; set; }
}

/// <summary>A persisted test execution, tied to the specification revisions it ran against.</summary>
public sealed class RunRecord
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public DateTimeOffset StartedAt { get; set; }
    public DateTimeOffset FinishedAt { get; set; }
    public List<TestResultEntry> Results { get; set; } = new();
    public List<ProjectRunInfo> Projects { get; set; } = new();
    /// <summary>specId -> revision at time of run.</summary>
    public Dictionary<string, int> SpecRevisions { get; set; } = new();
    // A run with no executed tests is blocked, never "passed": unexecuted evidence is not evidence.
    public string Outcome => Results.Count == 0 ? "blocked"
        : Results.Any(r => r.Outcome == "failed") ? "failed"
        : Projects.Any(p => p.Status == "blocked") ? "blocked" : "passed";
    public int PassedCount => Results.Count(r => r.Outcome == "passed");
    public int FailedCount => Results.Count(r => r.Outcome == "failed");
}
