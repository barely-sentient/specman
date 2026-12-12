using Specman.Core;
using Xunit;

namespace Specman.Tests;

public class WorkspaceTests
{
    [Fact]
    public void Init_CreatesWorkspaceStructure()
    {
        using var tmp = new TempWorkspace();
        var ws = new WorkspaceService(tmp.Root);
        ws.Init();
        Assert.True(File.Exists(Path.Combine(tmp.Root, ".specman", "project.json")));
        Assert.True(Directory.Exists(Path.Combine(tmp.Root, ".specman", "specifications")));
        Assert.True(Directory.Exists(Path.Combine(tmp.Root, ".specman", "results")));
        Assert.True(Directory.Exists(Path.Combine(tmp.Root, ".specman", "history")));
        Assert.Equal(new DirectoryInfo(tmp.Root).Name, ws.ReadManifest().Name);
    }

    [Fact]
    public void Discovery_FindsWorkspaceFromNestedDirectory()
    {
        using var tmp = new TempWorkspace();
        var ws = new WorkspaceService(tmp.Root);
        ws.Init();
        var nested = Path.Combine(tmp.Root, "src", "deep", "deeper");
        Directory.CreateDirectory(nested);
        Assert.Equal(tmp.Root, WorkspaceService.FindWorkspaceRoot(nested));
    }

    [Fact]
    public void CreateAndLoadSpec_RoundTrips()
    {
        using var tmp = new TempWorkspace();
        var ws = new WorkspaceService(tmp.Root);
        ws.Init();
        var created = ws.CreateSpec("User Management");
        Assert.Equal("user-management", created.Id);

        var req = new RequirementNode
        {
            Id = "USR-001",
            Title = "Users can register",
            Description = "Users must be able to register.",
            AcceptanceCriteria = new()
            {
                new AcceptanceCriterion { Id = "USR-001-A", Description = "A valid registration creates an account." },
                new AcceptanceCriterion { Id = "USR-001-B", Description = "The account can be retrieved." },
            },
        };
        var group = (GroupNode)created.Nodes[0];
        group.Children.Add(req);
        var saved = ws.SaveSpec(created);
        Assert.Equal(2, saved.Revision);

        var loaded = ws.LoadSpec("user-management");
        Assert.NotNull(loaded);
        var loadedReq = SpecTree.Requirements(loaded!.Nodes).Single();
        Assert.Equal("USR-001", loadedReq.Id);
        Assert.Equal(2, loadedReq.AcceptanceCriteria.Count);
        // History snapshot of previous revision exists.
        Assert.True(Directory.EnumerateFiles(Path.Combine(tmp.Root, ".specman", "history"), "*", SearchOption.AllDirectories).Any());
    }

    [Fact]
    public void StableIdentity_SurvivesRenameAndReorder()
    {
        using var tmp = new TempWorkspace();
        var ws = new WorkspaceService(tmp.Root);
        ws.Init();
        var doc = ws.CreateSpec("Auth");
        var g = (GroupNode)doc.Nodes[0];
        g.Children.Add(new RequirementNode { Id = "AUTH-001", Title = "Users can authenticate" });
        g.Children.Add(new RequirementNode { Id = "AUTH-002", Title = "Invalid credentials rejected" });
        ws.SaveSpec(doc);

        var loaded = ws.LoadSpec(doc.Id)!;
        var lg = (GroupNode)loaded.Nodes[0];
        lg.Title = "Authentication (renamed group)";
        lg.Children.Reverse();
        lg.Children[0].Title = "Renamed requirement";
        ws.SaveSpec(loaded);

        var again = ws.LoadSpec(doc.Id)!;
        var ids = SpecTree.Requirements(again.Nodes).Select(r => r.Id).ToList();
        Assert.Equal(new[] { "AUTH-002", "AUTH-001" }, ids); // reordered, ids unchanged
    }

    [Fact]
    public void Validation_RejectsDuplicateIds_ButAllowsDraftEmptyTitles()
    {
        using var tmp = new TempWorkspace();
        var ws = new WorkspaceService(tmp.Root);
        ws.Init();
        var doc = ws.CreateSpec("Dupes");
        var g = (GroupNode)doc.Nodes[0];
        g.Children.Add(new RequirementNode { Id = "X-001", Title = "One" });
        g.Children.Add(new RequirementNode { Id = "X-001", Title = "Two" });
        var ex = Assert.Throws<SpecificationValidationException>(() => ws.SaveSpec(doc));
        Assert.Contains(ex.Errors.Values.SelectMany(v => v), m => m.Contains("Duplicate id"));

        // Drafts: empty titles/descriptions at every level must save (autosave while writing).
        var doc2 = ws.LoadSpec(doc.Id)!;
        ((GroupNode)doc2.Nodes[0]).Children.Clear();
        ((GroupNode)doc2.Nodes[0]).Title = "";
        ((GroupNode)doc2.Nodes[0]).Children.Add(new RequirementNode
        {
            Id = "X-002",
            Title = "",
            AcceptanceCriteria = new() { new AcceptanceCriterion { Id = "X-002-A", Description = "" } },
        });
        var saved = ws.SaveSpec(doc2);
        Assert.True(saved.Revision >= 2);
    }

    [Fact]
    public void DraftNodes_PersistAtEveryLevel()
    {
        using var tmp = new TempWorkspace();
        var ws = new WorkspaceService(tmp.Root);
        ws.Init();
        var doc = ws.CreateSpec("Drafts");
        var outer = (GroupNode)doc.Nodes[0];
        outer.Title = "";
        var inner = new GroupNode { Id = "grp-inner", Title = "", Children = new() };
        inner.Children.Add(new RequirementNode
        {
            Id = "D-001",
            Title = "",
            AcceptanceCriteria = new() { new AcceptanceCriterion { Id = "D-001-A", Description = "" } },
        });
        outer.Children.Add(inner);
        ws.SaveSpec(doc);

        var reloaded = ws.LoadSpec(doc.Id)!;
        var req = SpecTree.Requirements(reloaded.Nodes).Single();
        Assert.Equal("D-001", req.Id);
        Assert.Equal("", req.Title);
        Assert.Single(req.AcceptanceCriteria);
        Assert.Equal(2, SpecTree.CountGroups(reloaded.Nodes));
    }

    [Fact]
    public void SaveSpec_StaleClientSequenceIsIgnored()
    {
        using var tmp = new TempWorkspace();
        var ws = new WorkspaceService(tmp.Root);
        ws.Init();
        var doc = ws.CreateSpec("Seq");

        var newer = ws.LoadSpec(doc.Id)!;
        newer.Title = "Newer content";
        ws.SaveSpec(newer, clientSeq: 200);

        // A slower, older save landing afterwards must not overwrite the newer content.
        var stale = ws.LoadSpec(doc.Id)!;
        stale.Title = "Stale content";
        var result = ws.SaveSpec(stale, clientSeq: 100);

        Assert.Equal("Newer content", result.Title);
        Assert.Equal("Newer content", ws.LoadSpec(doc.Id)!.Title);

        // A genuinely newer sequence applies.
        var fresh = ws.LoadSpec(doc.Id)!;
        fresh.Title = "Freshest content";
        ws.SaveSpec(fresh, clientSeq: 300);
        Assert.Equal("Freshest content", ws.LoadSpec(doc.Id)!.Title);
    }

    [Fact]
    public void ProjectRules_PersistInSpecDocument()
    {
        using var tmp = new TempWorkspace();
        var ws = new WorkspaceService(tmp.Root);
        ws.Init();
        var doc = ws.CreateSpec("Rules");
        doc.ProjectRules = new ProjectRules
        {
            Runtimes = new() { ".NET 10", "Node 20" },
            Libraries = new() { "Entity Framework Core" },
            Tools = new() { "Docker" },
            Skills = new() { "dotnet-http" },
            Notes = "Prefer minimal APIs.",
        };
        ws.SaveSpec(doc);

        var reloaded = ws.LoadSpec(doc.Id)!;
        Assert.Equal(new[] { ".NET 10", "Node 20" }, reloaded.ProjectRules.Runtimes);
        Assert.Equal(new[] { "dotnet-http" }, reloaded.ProjectRules.Skills);
        Assert.Equal("Prefer minimal APIs.", reloaded.ProjectRules.Notes);
    }

    [Fact]
    public void NestedGroups_AreFlattenedForCounts()
    {
        var doc = new SpecDocument
        {
            Id = "nested", Title = "Nested",
            Nodes = new List<SpecNode>
            {
                new GroupNode { Id = "g1", Title = "Outer", Children = new List<SpecNode>
                {
                    new GroupNode { Id = "g2", Title = "Inner", Children = new List<SpecNode>
                    {
                        new RequirementNode { Id = "N-001", Title = "Deep requirement" },
                        new RequirementNode { Id = "N-002", Title = "Another", AcceptanceCriteria = new()
                        {
                            new AcceptanceCriterion { Id = "N-002-A", Description = "c" },
                        }},
                    }},
                    new RequirementNode { Id = "N-003", Title = "Shallow" },
                }},
            },
        };
        Assert.Equal(2, SpecTree.CountGroups(doc.Nodes));
        Assert.Equal(3, SpecTree.Requirements(doc.Nodes).Count());
    }

    [Fact]
    public void IdGenerator_ContinuesSequence()
    {
        var specs = new List<SpecDocument>
        {
            new()
            {
                Id = "user-management", Title = "UM",
                Nodes = new List<SpecNode>
                {
                    new GroupNode { Id = "g", Title = "G", Children = new List<SpecNode>
                    {
                        new RequirementNode { Id = "UM-001", Title = "a" },
                        new RequirementNode { Id = "UM-007", Title = "b" },
                    }},
                },
            },
        };
        Assert.Equal("UM-008", IdGenerator.NextRequirementId("user-management", specs));
        var req = new RequirementNode { Id = "UM-008", AcceptanceCriteria = new() { new AcceptanceCriterion { Id = "UM-008-B", Description = "x" } } };
        Assert.Equal("UM-008-A", IdGenerator.NextCriterionId(req));
    }

    [Fact]
    public void RunHistory_PersistsAndLoadsInOrder()
    {
        using var tmp = new TempWorkspace();
        var ws = new WorkspaceService(tmp.Root);
        ws.Init();
        var r1 = new RunRecord { StartedAt = DateTimeOffset.UtcNow.AddMinutes(-5), FinishedAt = DateTimeOffset.UtcNow.AddMinutes(-4) };
        var r2 = new RunRecord { StartedAt = DateTimeOffset.UtcNow, FinishedAt = DateTimeOffset.UtcNow };
        ws.SaveRun(r1);
        ws.SaveRun(r2);
        var loaded = ws.LoadRuns();
        Assert.Equal(2, loaded.Count);
        Assert.Equal(r1.Id, loaded[0].Id);
        Assert.Equal(r2.Id, loaded[1].Id);
        Assert.NotNull(ws.LoadRun(r2.Id));
    }
}
