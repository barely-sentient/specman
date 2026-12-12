using Specman.Core;
using Xunit;

namespace Specman.Tests;

public class VerificationTests
{
    private static SpecDocument SampleDoc() => new()
    {
        Id = "user-management",
        Title = "User Management",
        Revision = 3,
        Nodes = new List<SpecNode>
        {
            new GroupNode
            {
                Id = "g1", Title = "Registration",
                Children = new List<SpecNode>
                {
                    new RequirementNode
                    {
                        Id = "USR-001", Title = "Users can register",
                        AcceptanceCriteria = new()
                        {
                            new AcceptanceCriterion { Id = "USR-001-A", Description = "Valid registration creates an account" },
                            new AcceptanceCriterion { Id = "USR-001-B", Description = "Account can be retrieved" },
                        },
                    },
                    new RequirementNode { Id = "USR-002", Title = "Emails unique" },
                    new RequirementNode { Id = "USR-003", Title = "Manual check", VerificationMode = "manual" },
                    new RequirementNode { Id = "USR-004", Title = "No tests at all" },
                },
            },
        },
    };

    private static List<TestAssociation> Associations = new()
    {
        new() { TargetId = "USR-001-A", TestName = "Sample.Tests.RegistrationTests.ValidRegistrationCreatesUser" },
        new() { TargetId = "USR-001-B", TestName = "Sample.Tests.RegistrationTests.AccountCanBeRetrieved" },
        new() { TargetId = "USR-002", TestName = "Sample.Tests.RegistrationTests.UniqueEmail" },
    };

    private static RunRecord Run(string outcome1, string outcome2, string outcome3) => new()
    {
        StartedAt = DateTimeOffset.UtcNow, FinishedAt = DateTimeOffset.UtcNow,
        Results = new()
        {
            new TestResultEntry { TestName = "Sample.Tests.RegistrationTests.ValidRegistrationCreatesUser", Outcome = outcome1 },
            new TestResultEntry { TestName = "Sample.Tests.RegistrationTests.AccountCanBeRetrieved", Outcome = outcome2 },
            new TestResultEntry { TestName = "Sample.Tests.RegistrationTests.UniqueEmail", Outcome = outcome3 },
        },
    };

    [Fact]
    public void UnexecutedTests_AreNeverPassed()
    {
        var v = VerificationCalculator.Calculate(new[] { SampleDoc() }, Associations, latestRun: null);
        Assert.Equal("notRun", v["USR-001"].State);
        Assert.Equal("notRun", v["USR-002"].State);
        Assert.Equal("manual", v["USR-003"].State);
        Assert.Equal("notCovered", v["USR-004"].State);
    }

    [Fact]
    public void States_PassedFailedAndPartial()
    {
        var allPass = VerificationCalculator.Calculate(new[] { SampleDoc() }, Associations, Run("passed", "passed", "passed"));
        Assert.Equal("passed", allPass["USR-001"].State);
        Assert.Equal("passed", allPass["USR-002"].State);

        var oneFails = VerificationCalculator.Calculate(new[] { SampleDoc() }, Associations, Run("passed", "failed", "passed"));
        Assert.Equal("failed", oneFails["USR-001"].State); // criterion B failed -> requirement failed
        Assert.Equal("passed", oneFails["USR-002"].State);

        // Test exists but did not run in latest run -> NotRun, not Passed.
        var partial = Run("passed", "passed", "passed");
        partial.Results.RemoveAt(2);
        var v = VerificationCalculator.Calculate(new[] { SampleDoc() }, Associations, partial);
        Assert.Equal("notRun", v["USR-002"].State);
    }

    [Fact]
    public void ManualConfirmation_PassesOnlyWhenConfirmed()
    {
        var doc = SampleDoc();
        var req = SpecTree.Requirements(doc.Nodes).Single(r => r.Id == "USR-003");
        req.ManualVerification = new ManualConfirmation { Confirmed = true, ConfirmedAt = DateTimeOffset.UtcNow };
        var v = VerificationCalculator.Calculate(new[] { doc }, Associations, Run("passed", "passed", "passed"));
        Assert.Equal("passed", v["USR-003"].State);
    }

    [Fact]
    public void BlockedOutcome_Propagates()
    {
        var v = VerificationCalculator.Calculate(new[] { SampleDoc() }, Associations, Run("blocked", "passed", "passed"));
        Assert.Equal("blocked", v["USR-001"].State);
    }

    [Fact]
    public void Regression_RequiresPreviouslyPassingNowFailing()
    {
        var specs = new[] { SampleDoc() };
        var prev = Run("passed", "passed", "passed");
        var curr = Run("passed", "failed", "passed");
        var regs = RegressionDetector.Detect(specs, Associations, prev, curr);
        Assert.Single(regs);
        Assert.Equal("USR-001-B", regs[0].TargetId);

        // Failed -> failed is not a regression.
        var stillFailing = RegressionDetector.Detect(specs, Associations, curr, Run("passed", "failed", "passed"));
        Assert.Empty(stillFailing);

        // No previous run -> no regressions.
        Assert.Empty(RegressionDetector.Detect(specs, Associations, null, curr));
    }

    [Fact]
    public void EmptyRun_IsBlockedNeverPassed()
    {
        var empty = new RunRecord();
        Assert.Equal("blocked", empty.Outcome);
        var passing = Run("passed", "passed", "passed");
        Assert.Equal("passed", passing.Outcome);
        var failing = Run("passed", "failed", "passed");
        Assert.Equal("failed", failing.Outcome);
    }

    [Fact]
    public void Report_CountsAreConsistent()
    {
        using var tmp = new TempWorkspace();
        var ws = new WorkspaceService(tmp.Root);
        ws.Init();
        var doc = SampleDoc();
        ws.SaveSpec(doc);
        // Write an actual passing run for USR-001-A only.
        ws.SaveRun(new RunRecord
        {
            StartedAt = DateTimeOffset.UtcNow, FinishedAt = DateTimeOffset.UtcNow,
            Results = new() { new TestResultEntry { TestName = "Sample.Tests.RegistrationTests.ValidRegistrationCreatesUser", Outcome = "passed" } },
        });
        // Associations are discovered from source, so this workspace (no sources) reports NotCovered.
        // The calculation-level tests above cover association-driven states; here we assert totals shape.
        var report = ReportService.Build(ws);
        Assert.Equal(1, report.TotalSpecifications);
        Assert.Equal(4, report.TotalRequirements);
        Assert.Equal(2, report.TotalAcceptanceCriteria);
        Assert.Equal(1, report.TotalGroups);
        Assert.Equal(report.TotalRequirements,
            report.Passed + report.Failed + report.Blocked + report.NotCovered + report.NotRun + report.Manual);
    }
}
