namespace Specify.Core;

public enum VerificationState { NotCovered, NotRun, Passed, Failed, Blocked, Manual }

public static class VerificationStateNames
{
    public static string ToWire(VerificationState s) => s switch
    {
        VerificationState.NotCovered => "notCovered",
        VerificationState.NotRun => "notRun",
        VerificationState.Passed => "passed",
        VerificationState.Failed => "failed",
        VerificationState.Blocked => "blocked",
        VerificationState.Manual => "manual",
        _ => "notCovered",
    };

    public static VerificationState Parse(string? s) => s?.ToLowerInvariant() switch
    {
        "passed" => VerificationState.Passed,
        "failed" => VerificationState.Failed,
        "blocked" => VerificationState.Blocked,
        "manual" => VerificationState.Manual,
        "notrun" => VerificationState.NotRun,
        _ => VerificationState.NotCovered,
    };
}

public sealed class TargetVerification
{
    public string TargetId { get; set; } = "";
    public string State { get; set; } = "";
    public List<string> TestNames { get; set; } = new();
    /// <summary>Latest outcome per associated test (testName -> outcome), only for tests seen in the latest run.</summary>
    public Dictionary<string, string> LastOutcomes { get; set; } = new();
}

public sealed class RequirementVerification
{
    public string RequirementId { get; set; } = "";
    public string Title { get; set; } = "";
    public string SpecId { get; set; } = "";
    public string State { get; set; } = "";
    public int TestCount { get; set; }
    public List<TargetVerification> Targets { get; set; } = new();
    /// <summary>All associated tests with their latest result detail (for drill-down).</summary>
    public List<TestResultEntry> Tests { get; set; } = new();
}

/// <summary>
/// Pure calculation of verification states from associations + run history.
/// An unexecuted test is never a passing test.
/// </summary>
public static class VerificationCalculator
{
    /// <summary>Normalise a test name for matching (nested-class '+' vs '.').</summary>
    public static string NormaliseTestName(string name) => name.Replace('+', '.');

    public static Dictionary<string, RequirementVerification> Calculate(
        IReadOnlyList<SpecDocument> specs,
        IReadOnlyList<TestAssociation> associations,
        RunRecord? latestRun)
    {
        var byTarget = associations
            .GroupBy(a => a.TargetId, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Select(a => NormaliseTestName(a.TestName)).Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
                StringComparer.OrdinalIgnoreCase);

        var resultByTest = new Dictionary<string, TestResultEntry>(StringComparer.OrdinalIgnoreCase);
        if (latestRun is not null)
            foreach (var r in latestRun.Results)
                resultByTest[NormaliseTestName(r.TestName)] = r;

        TestResultEntry? FindResult(string testName)
        {
            if (resultByTest.TryGetValue(testName, out var exact)) return exact;
            // Fallback: unique suffix match (Class.Method) for framework naming differences.
            TestResultEntry? found = null;
            foreach (var (k, v) in resultByTest)
            {
                if (k.EndsWith("." + testName, StringComparison.OrdinalIgnoreCase) ||
                    testName.EndsWith("." + k.Split('.').Last(), StringComparison.OrdinalIgnoreCase) && k.Contains(testName.Split('.').Reverse().Skip(1).FirstOrDefault() ?? "\0", StringComparison.OrdinalIgnoreCase))
                {
                    if (found is not null) return null; // ambiguous
                    found = v;
                }
            }
            return found;
        }

        var output = new Dictionary<string, RequirementVerification>(StringComparer.OrdinalIgnoreCase);
        foreach (var spec in specs)
        foreach (var req in SpecTree.Requirements(spec.Nodes))
        {
            var rv = new RequirementVerification { RequirementId = req.Id, Title = req.Title, SpecId = spec.Id };
            var targets = req.AcceptanceCriteria.Count > 0
                ? req.AcceptanceCriteria.Select(c => c.Id).ToList()
                : new List<string> { req.Id };
            // Also count tests attached directly to the requirement id itself.
            if (req.AcceptanceCriteria.Count > 0 && byTarget.ContainsKey(req.Id))
                targets.Add(req.Id);

            var targetStates = new List<VerificationState>();
            var allTests = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var targetId in targets)
            {
                var tv = new TargetVerification { TargetId = targetId };
                var isManualTarget = req.AcceptanceCriteria.Count == 0 &&
                    string.Equals(req.VerificationMode, "manual", StringComparison.OrdinalIgnoreCase);

                if (byTarget.TryGetValue(targetId, out var testNames))
                {
                    tv.TestNames = testNames;
                    foreach (var tn in testNames) allTests.Add(tn);
                }

                VerificationState state;
                if (isManualTarget)
                {
                    state = req.ManualVerification?.Confirmed == true ? VerificationState.Passed : VerificationState.Manual;
                }
                else if (tv.TestNames.Count == 0)
                {
                    state = VerificationState.NotCovered;
                }
                else
                {
                    var seen = tv.TestNames.Select(FindResult).ToList();
                    foreach (var (tn, res) in tv.TestNames.Zip(seen))
                        if (res is not null) tv.LastOutcomes[tn] = res.Outcome;
                    if (seen.Any(r => r?.Outcome == "failed")) state = VerificationState.Failed;
                    else if (seen.Any(r => r is null)) state = VerificationState.NotRun;
                    else if (seen.Any(r => r!.Outcome is "blocked" or "error" or "notExecuted")) state = VerificationState.Blocked;
                    else state = VerificationState.Passed;
                    // Special case: some seen+passed and others not yet run stays NotRun (handled above).
                }

                // Manual mode with criteria: criteria are manual-verified as a whole requirement.
                if (req.AcceptanceCriteria.Count > 0 &&
                    string.Equals(req.VerificationMode, "manual", StringComparison.OrdinalIgnoreCase) &&
                    tv.TestNames.Count == 0)
                {
                    state = req.ManualVerification?.Confirmed == true ? VerificationState.Passed : VerificationState.Manual;
                }

                tv.State = VerificationStateNames.ToWire(state);
                rv.Targets.Add(tv);
                targetStates.Add(state);
            }

            rv.State = VerificationStateNames.ToWire(RollUp(targetStates));
            rv.TestCount = allTests.Count;
            foreach (var tn in allTests)
            {
                var res = FindResult(tn);
                rv.Tests.Add(res ?? new TestResultEntry { TestName = tn, Outcome = "notRun" });
            }
            output[req.Id] = rv;
        }
        return output;
    }

    public static VerificationState RollUp(IReadOnlyList<VerificationState> states)
    {
        if (states.Count == 0) return VerificationState.NotCovered;
        if (states.Contains(VerificationState.Failed)) return VerificationState.Failed;
        if (states.Contains(VerificationState.Blocked)) return VerificationState.Blocked;
        if (states.Contains(VerificationState.NotCovered)) return VerificationState.NotCovered;
        if (states.Contains(VerificationState.NotRun)) return VerificationState.NotRun;
        if (states.Contains(VerificationState.Manual)) return VerificationState.Manual;
        return VerificationState.Passed;
    }

    /// <summary>State of a single target in a given run (for regression comparison).</summary>
    public static VerificationState StateInRun(string targetId, IReadOnlyList<TestAssociation> associations, RunRecord? run)
    {
        var tests = associations.Where(a => string.Equals(a.TargetId, targetId, StringComparison.OrdinalIgnoreCase))
            .Select(a => NormaliseTestName(a.TestName)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (tests.Count == 0) return VerificationState.NotCovered;
        if (run is null) return VerificationState.NotRun;
        var byName = run.Results.ToDictionary(r => NormaliseTestName(r.TestName), r => r, StringComparer.OrdinalIgnoreCase);
        var outcomes = tests.Select(t => byName.TryGetValue(t, out var r) ? r.Outcome : null).ToList();
        if (outcomes.Any(o => o == "failed")) return VerificationState.Failed;
        if (outcomes.Any(o => o is null)) return VerificationState.NotRun;
        if (outcomes.Any(o => o is "blocked" or "error" or "notExecuted")) return VerificationState.Blocked;
        return VerificationState.Passed;
    }
}

public sealed class RegressionInfo
{
    public string TargetId { get; set; } = "";
    public string PreviousState { get; set; } = "";
    public string CurrentState { get; set; } = "";
    public string PreviousRunId { get; set; } = "";
    public string CurrentRunId { get; set; } = "";
    public int? PreviousSpecRevision { get; set; }
    public int? CurrentSpecRevision { get; set; }
}

/// <summary>Regression = previously Passed verification that now Fails. Failed->Failed is not a regression.</summary>
public static class RegressionDetector
{
    public static List<RegressionInfo> Detect(
        IReadOnlyList<SpecDocument> specs,
        IReadOnlyList<TestAssociation> associations,
        RunRecord? previous,
        RunRecord? current)
    {
        var regressions = new List<RegressionInfo>();
        if (previous is null || current is null) return regressions;

        var targetIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var spec in specs)
        foreach (var req in SpecTree.Requirements(spec.Nodes))
        {
            targetIds.Add(req.Id);
            foreach (var c in req.AcceptanceCriteria) targetIds.Add(c.Id);
        }

        foreach (var targetId in targetIds)
        {
            var prev = VerificationCalculator.StateInRun(targetId, associations, previous);
            var curr = VerificationCalculator.StateInRun(targetId, associations, current);
            if (prev == VerificationState.Passed && curr == VerificationState.Failed)
            {
                regressions.Add(new RegressionInfo
                {
                    TargetId = targetId,
                    PreviousState = VerificationStateNames.ToWire(prev),
                    CurrentState = VerificationStateNames.ToWire(curr),
                    PreviousRunId = previous.Id,
                    CurrentRunId = current.Id,
                });
            }
            // Requirement-level regression implied by criterion regressions is derivable in UI;
            // targets above include both requirement ids (when tests attach directly) and criteria.
        }
        // De-duplicate: if a criterion regressed, the parent requirement roll-up also regressed;
        // keep criterion entries and drop requirement entries that merely echo them when the
        // requirement has criteria but no direct tests.
        return regressions
            .GroupBy(r => r.TargetId, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First())
            .OrderBy(r => r.TargetId, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }
}
