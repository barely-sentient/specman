using Specman.Cli;
using Specman.Core;
using Xunit;

namespace Specman.Tests;

public class NextTaskTests
{
    private static (WorkspaceService Ws, SpecDocument Doc) Seeded(TempWorkspace tmp)
    {
        var ws = new WorkspaceService(tmp.Root);
        ws.Init();
        var doc = ws.CreateSpec("Seq Spec");
        var g = (GroupNode)doc.Nodes[0];
        g.Children.Add(new RequirementNode
        {
            Id = "X-001", Title = "First thing",
            AcceptanceCriteria = new()
            {
                new AcceptanceCriterion { Id = "X-001-A", Description = "a" },
                new AcceptanceCriterion { Id = "X-001-B", Description = "b" },
            },
        });
        g.Children.Add(new RequirementNode { Id = "X-002", Title = "Second thing" });
        ws.SaveSpec(doc);

        var dir = Path.Combine(tmp.Root, "Sample.Tests");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "T.cs"), """
            using Specman.Testing;
            namespace Sample.Tests;
            public class T
            {
                [SpecificationTest("X-001-A")] public void A1() { }
                [SpecificationTest("X-001-B")] public void B1() { }
                [SpecificationTest("X-002")] public void C1() { }
            }
            """);
        return (ws, doc);
    }

    private static RunRecord Run(double minutesAgo, params (string Test, string Outcome)[] results) => new()
    {
        StartedAt = DateTimeOffset.UtcNow.AddMinutes(-minutesAgo),
        FinishedAt = DateTimeOffset.UtcNow.AddMinutes(-minutesAgo),
        Results = results.Select(r => new TestResultEntry { TestName = r.Test, Outcome = r.Outcome }).ToList(),
    };

    private const string A = "Sample.Tests.T.A1";
    private const string B = "Sample.Tests.T.B1";
    private const string C = "Sample.Tests.T.C1";

    [Fact]
    public void Amendments_SequenceCreatesStructureWithGeneratedIds()
    {
        using var tmp = new TempWorkspace();
        var ws = new WorkspaceService(tmp.Root);
        ws.Init();
        var doc = ws.CreateSpec("Amend Me");

        Amendments.SetProjectRules(ws, doc.Id, new() { ".NET 10" }, null, null, new() { "dotnet-http" }, "Minimal APIs.");
        var (_, groupId) = Amendments.AddGroup(ws, doc.Id, "Accounts", "Sign-up", null);
        var (_, reqId, critIds) = Amendments.AddRequirement(ws, doc.Id, "Users can register", groupId, "Email + password.", new[] { "Valid registration works" });
        var (_, added) = Amendments.AddCriteria(ws, doc.Id, reqId, new[] { "Duplicate email is rejected" });
        Amendments.UpdateRequirement(ws, doc.Id, reqId, "Users can register an account", null);

        var reloaded = ws.LoadSpec(doc.Id)!;
        Assert.Equal(new[] { "dotnet-http" }, reloaded.ProjectRules.Skills);
        var req = SpecTree.Requirements(reloaded.Nodes).Single(r => r.Id == reqId);
        Assert.Equal("Users can register an account", req.Title);
        Assert.Equal(2, req.AcceptanceCriteria.Count);
        Assert.Contains(critIds[0], req.AcceptanceCriteria.Select(c => c.Id));
        Assert.Contains(added[0], req.AcceptanceCriteria.Select(c => c.Id));

        Assert.Throws<SpecNotFoundException>(() =>
            Amendments.AddCriteria(ws, doc.Id, "NOPE-999", new[] { "x" }));
    }

    [Fact]
    public void NextTask_PrioritisesFailedThenUncovered()
    {
        using var tmp = new TempWorkspace();
        var (ws, _) = Seeded(tmp);
        ws.SaveRun(Run(10, (A, "passed"), (B, "passed"), (C, "passed")));
        ws.SaveRun(Run(1, (A, "passed"), (B, "failed"), (C, "passed")));

        var next = NextTaskService.Compute(ws);
        Assert.NotNull(next.Recommendation);
        Assert.Equal("fix-failing", next.Recommendation!.Action);
        Assert.Equal("X-001", next.Recommendation.TargetId);
    }

    [Fact]
    public void NextTask_NoRuns_RecommendsUncoveredFirst()
    {
        using var tmp = new TempWorkspace();
        var (ws, _) = Seeded(tmp);
        var next = NextTaskService.Compute(ws);
        Assert.NotNull(next.Recommendation);
        Assert.Equal("run-tests", next.Recommendation!.Action);
    }

    [Fact]
    public async Task Verify_GateRequiresTargetPassedAndNoRegressions()
    {
        using var tmp = new TempWorkspace();
        var (ws, _) = Seeded(tmp);
        ws.SaveRun(Run(10, (A, "passed"), (B, "passed"), (C, "passed")));
        ws.SaveRun(Run(1, (A, "passed"), (B, "failed"), (C, "passed")));

        // X-001-A itself passed, but X-001-B regressed -> gate fails.
        var a = await VerifyService.VerifyAsync(ws, "X-001-A", runTests: false);
        Assert.True(a.TargetPassed);
        Assert.False(a.Passed);
        Assert.Single(a.Regressions);

        // Clean history: everything passes twice -> gate passes.
        using var tmp2 = new TempWorkspace();
        var (ws2, _) = Seeded(tmp2);
        ws2.SaveRun(Run(10, (A, "passed"), (B, "passed"), (C, "passed")));
        ws2.SaveRun(Run(1, (A, "passed"), (B, "passed"), (C, "passed")));
        var ok = await VerifyService.VerifyAsync(ws2, "X-001", runTests: false);
        Assert.True(ok.Passed);
        Assert.Equal("Passed", ok.State);
    }
}
