namespace Specman.Core;

public sealed record NextTaskOption(string Action, string? TargetId, string? SpecId, string? Title, string Reason);

public sealed record NextTaskResult(NextTaskOption? Recommendation, IReadOnlyList<NextTaskOption> Options);

/// <summary>
/// Computes the single most useful next task from live verification state, so any
/// harness (human or agent) can ask "what should I tackle first?" and get a
/// grounded, ordered answer instead of guessing from a wall of requirements.
/// Priority: failed → blocked → not covered → not run → manual → empty project rules → done.
/// </summary>
public static class NextTaskService
{
    public static NextTaskResult Compute(WorkspaceService ws)
    {
        var report = ReportService.Build(ws);
        var options = new List<NextTaskOption>();

        void AddOption(string action, RequirementVerification r, string reason) =>
            options.Add(new NextTaskOption(action, r.RequirementId, r.SpecId, r.Title, reason));

        foreach (var r in report.Requirements.Where(r => r.State == "failed"))
            AddOption("fix-failing", r, "Tagged tests are failing — fix the product or the test, then re-run.");
        foreach (var r in report.Requirements.Where(r => r.State == "blocked"))
            AddOption("unblock", r, "Verification could not complete (build/harness) — fix the blockage first.");
        foreach (var r in report.Requirements.Where(r => r.State == "notCovered"))
            AddOption("add-tests", r, "No tagged tests exist for this requirement yet — write tests tagged to its criteria.");
        foreach (var r in report.Requirements.Where(r => r.State == "notRun"))
            AddOption("run-tests", r, "Tests exist but have not run — execute them to get evidence.");
        foreach (var r in report.Requirements.Where(r => r.State == "manual"))
            AddOption("human-check", r, "Marked for manual verification — a human needs to check and confirm it.");

        var firstSpec = ws.LoadSpecs().FirstOrDefault();
        if (firstSpec is not null && report.Requirements.Count == 0)
        {
            options.Add(new NextTaskOption("sculpt-specification", null, firstSpec.Id, firstSpec.Title,
                "This specification has no requirements yet — describe the project and let AI sculpt the modules, or add them by hand."));
        }
        else if (firstSpec is not null && IsRulesEmpty(firstSpec.ProjectRules))
        {
            options.Add(new NextTaskOption("fill-project-rules", null, firstSpec.Id, firstSpec.Title,
                "Project rules are empty — runtimes, libraries, tools and Savo skills give every future session the right context."));
        }

        return new NextTaskResult(options.FirstOrDefault(), options);
    }

    private static bool IsRulesEmpty(ProjectRules rules) =>
        rules.Runtimes.Count == 0 && rules.Libraries.Count == 0 && rules.Tools.Count == 0
        && rules.Skills.Count == 0 && string.IsNullOrWhiteSpace(rules.Notes);
}

public sealed record VerifyResult(
    string TargetId,
    bool Passed,
    string State,
    bool TargetPassed,
    IReadOnlyList<RegressionInfo> Regressions,
    string? RunId);

/// <summary>
/// The completion gate: optionally run the tests, then check one target (a requirement
/// or a single criterion) against the evidence. Passed means the target's state is
/// `passed` in the latest run AND no regressions were detected against the previous run.
/// Exit-code friendly for harnesses: callers map Passed → 0 / non-zero.
/// </summary>
public static class VerifyService
{
    public static async Task<VerifyResult> VerifyAsync(
        WorkspaceService ws, string targetId, bool runTests = true, CancellationToken ct = default)
    {
        var specs = ws.LoadSpecs();
        var associations = AssociationDiscovery.Scan(ws.RootDir);
        var previous = ws.LoadRuns().LastOrDefault();

        RunRecord? run;
        if (runTests)
        {
            run = await new TestRunner(ws).RunAllAsync(ct);
        }
        else
        {
            run = previous;
            previous = ws.LoadRuns().Count >= 2 ? ws.LoadRuns()[^2] : null;
        }

        var regressions = RegressionDetector.Detect(specs, associations, previous, run);
        var state = StateOfTarget(specs, associations, run, targetId);
        var targetPassed = state == VerificationState.Passed;
        return new VerifyResult(targetId, targetPassed && regressions.Count == 0, state.ToString(),
            targetPassed, regressions, run?.Id);
    }

    private static VerificationState StateOfTarget(
        IReadOnlyList<SpecDocument> specs, IReadOnlyList<TestAssociation> associations, RunRecord? run, string targetId)
    {
        // Criterion target (has direct associations or a parent requirement prefix match)?
        // Requirement targets roll up their criteria; direct criterion targets use their own tests.
        var verification = VerificationCalculator.Calculate(specs, associations, run);
        if (verification.TryGetValue(targetId, out var reqVerification))
            return VerificationStateNames.Parse(reqVerification.State);
        return VerificationCalculator.StateInRun(targetId, associations, run);
    }
}
