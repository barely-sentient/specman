namespace Specify.Core;

public sealed class SpecSummary
{
    public string Id { get; set; } = "";
    public string Title { get; set; } = "";
    public int Revision { get; set; }
    public int Groups { get; set; }
    public int Requirements { get; set; }
    public int Criteria { get; set; }
    public int Passed { get; set; }
    public int Failed { get; set; }
    public int Blocked { get; set; }
    public int NotCovered { get; set; }
    public int NotRun { get; set; }
    public int Manual { get; set; }
    public int WithTests { get; set; }
}

public sealed class RunSummary
{
    public string Id { get; set; } = "";
    public DateTimeOffset StartedAt { get; set; }
    public DateTimeOffset FinishedAt { get; set; }
    public string Outcome { get; set; } = "";
    public int Passed { get; set; }
    public int Failed { get; set; }
    public int Total { get; set; }
    public int BlockedProjects { get; set; }
    public int Regressions { get; set; }
}

public sealed class Report
{
    public string ProjectName { get; set; } = "";
    public int TotalSpecifications { get; set; }
    public int TotalGroups { get; set; }
    public int TotalRequirements { get; set; }
    public int TotalAcceptanceCriteria { get; set; }
    public int RequirementsWithTests { get; set; }
    public int RequirementsWithoutTests { get; set; }
    public int Passed { get; set; }
    public int Failed { get; set; }
    public int Blocked { get; set; }
    public int NotCovered { get; set; }
    public int NotRun { get; set; }
    public int Manual { get; set; }
    /// <summary>Passed / total requirements, as a percentage. This is verification progress, not implementation progress.</summary>
    public double VerificationProgressPercent { get; set; }
    public double CoveragePercent { get; set; }
    public List<SpecSummary> Specifications { get; set; } = new();
    public List<RequirementVerification> Requirements { get; set; } = new();
    public List<RegressionInfo> Regressions { get; set; } = new();
    public List<RunSummary> Runs { get; set; } = new();
    public RunRecord? LatestRun { get; set; }
    public List<TestAssociation> Associations { get; set; } = new();
    public List<string> TestProjects { get; set; } = new();
}

public static class ReportService
{
    public static Report Build(WorkspaceService ws)
    {
        var specs = ws.LoadSpecs();
        var associations = AssociationDiscovery.Scan(ws.RootDir);
        var runs = ws.LoadRuns();
        var latest = runs.LastOrDefault();
        var previous = runs.Count >= 2 ? runs[^2] : null;

        var verification = VerificationCalculator.Calculate(specs, associations, latest);
        var regressions = RegressionDetector.Detect(specs, associations, previous, latest);

        var report = new Report
        {
            ProjectName = SafeManifestName(ws),
            TotalSpecifications = specs.Count,
            TotalGroups = specs.Sum(s => SpecTree.CountGroups(s.Nodes)),
            TotalRequirements = specs.Sum(s => SpecTree.Requirements(s.Nodes).Count()),
            TotalAcceptanceCriteria = specs.SelectMany(s => SpecTree.Requirements(s.Nodes)).Sum(r => r.AcceptanceCriteria.Count),
            Regressions = regressions,
            LatestRun = latest,
            Associations = associations.ToList(),
            TestProjects = TestProjectDiscovery.Discover(ws.RootDir).Select(p => Path.GetRelativePath(ws.RootDir, p)).ToList(),
        };

        foreach (var spec in specs)
        {
            var sum = new SpecSummary { Id = spec.Id, Title = spec.Title, Revision = spec.Revision };
            var reqs = SpecTree.Requirements(spec.Nodes).ToList();
            sum.Groups = SpecTree.CountGroups(spec.Nodes);
            sum.Requirements = reqs.Count;
            sum.Criteria = reqs.Sum(r => r.AcceptanceCriteria.Count);
            foreach (var req in reqs)
            {
                var v = verification[req.Id];
                if (v.TestCount > 0) { sum.WithTests++; report.RequirementsWithTests++; }
                else report.RequirementsWithoutTests++;
                switch (v.State)
                {
                    case "passed": sum.Passed++; report.Passed++; break;
                    case "failed": sum.Failed++; report.Failed++; break;
                    case "blocked": sum.Blocked++; report.Blocked++; break;
                    case "notCovered": sum.NotCovered++; report.NotCovered++; break;
                    case "notRun": sum.NotRun++; report.NotRun++; break;
                    case "manual": sum.Manual++; report.Manual++; break;
                }
                report.Requirements.Add(v);
            }
            report.Specifications.Add(sum);
        }

        if (report.TotalRequirements > 0)
        {
            report.VerificationProgressPercent = Math.Round(100.0 * report.Passed / report.TotalRequirements, 1);
            report.CoveragePercent = Math.Round(100.0 * report.RequirementsWithTests / report.TotalRequirements, 1);
        }

        report.Runs = runs.Select((r, i) =>
        {
            var regCount = 0;
            if (i > 0)
            {
                var regs = RegressionDetector.Detect(specs, associations, runs[i - 1], r);
                regCount = regs.Count;
            }
            return new RunSummary
            {
                Id = r.Id, StartedAt = r.StartedAt, FinishedAt = r.FinishedAt, Outcome = r.Outcome,
                Passed = r.PassedCount, Failed = r.FailedCount, Total = r.Results.Count,
                BlockedProjects = r.Projects.Count(p => p.Status == "blocked"),
                Regressions = regCount,
            };
        }).Reverse().ToList();

        return report;
    }

    private static string SafeManifestName(WorkspaceService ws)
    {
        try { return ws.ReadManifest().Name; } catch (Exception) { return new DirectoryInfo(ws.RootDir).Name; }
    }
}
