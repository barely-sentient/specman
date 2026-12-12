using System.Text;
using System.Text.Json.Nodes;
using Specman.Cli;
using Specman.Core;
using Xunit;

namespace Specman.Tests;

public class McpTests
{
    private static JsonObject Rpc(string method, string paramsJson = "{}", int? id = 1)
    {
        var req = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["method"] = method,
            ["params"] = JsonNode.Parse(paramsJson),
        };
        if (id is not null) req["id"] = id.Value;
        return req;
    }

    private static async Task<JsonObject> Call(McpHandler handler, string method, string paramsJson = "{}")
    {
        var response = await handler.HandleAsync(Rpc(method, paramsJson));
        Assert.NotNull(response);
        return response!;
    }

    private static (WorkspaceService Ws, McpHandler Handler, SpecDocument Doc) Seeded(TempWorkspace tmp)
    {
        var ws = new WorkspaceService(tmp.Root);
        ws.Init();
        var doc = ws.CreateSpec("User Management");
        var group = (GroupNode)doc.Nodes[0];
        group.Children.Add(new RequirementNode
        {
            Id = "USR-001",
            Title = "Users can register",
            Description = "Register with email.",
            AcceptanceCriteria = new() { new AcceptanceCriterion { Id = "USR-001-A", Description = "Valid registration" } },
        });
        ws.SaveSpec(doc);
        return (ws, new McpHandler(ws), doc);
    }

    [Fact]
    public async Task Initialize_ReturnsCapabilities()
    {
        using var tmp = new TempWorkspace();
        var (_, handler, _) = Seeded(tmp);
        var res = await Call(handler, "initialize",
            """{"protocolVersion":"2025-03-26","capabilities":{},"clientInfo":{"name":"test","version":"1"}}""");
        var result = res["result"]!.AsObject();
        Assert.Equal("2025-03-26", result["protocolVersion"]!.GetValue<string>());
        Assert.Equal("specman", result["serverInfo"]!["name"]!.GetValue<string>());
        Assert.NotNull(result["capabilities"]!["tools"]);
    }

    [Fact]
    public async Task Notification_GetsNoResponse_AndUnknownMethodErrors()
    {
        using var tmp = new TempWorkspace();
        var (_, handler, _) = Seeded(tmp);

        var notification = new JsonObject { ["jsonrpc"] = "2.0", ["method"] = "notifications/initialized" };
        Assert.Null(await handler.HandleAsync(notification));

        var unknown = await Call(handler, "bogus/method");
        Assert.Equal(-32601, unknown["error"]!["code"]!.GetValue<int>());
    }

    [Fact]
    public async Task ToolsList_IncludesBulletAndVerificationTools()
    {
        using var tmp = new TempWorkspace();
        var (_, handler, _) = Seeded(tmp);
        var res = await Call(handler, "tools/list");
        var names = res["result"]!["tools"]!.AsArray().Select(t => t!["name"]!.GetValue<string>()).ToList();
        Assert.Contains("add_criteria", names);
        Assert.Contains("add_criterion", names);
        Assert.Contains("list_uncovered", names);
        Assert.Contains("run_tests", names);
        Assert.Contains("generate_test_stubs", names);
        Assert.Contains("get_report", names);
    }

    [Fact]
    public async Task AddCriteriaTool_AddsBulletPointsWithStableIds()
    {
        using var tmp = new TempWorkspace();
        var (ws, handler, doc) = Seeded(tmp);

        var res = await Call(handler, "tools/call",
            """{"name":"add_criteria","arguments":{"specId":"user-management","requirementId":"USR-001","descriptions":["Empty email is rejected","Duplicate email is rejected"]}}""");
        var text = res["result"]!["content"]![0]!["text"]!.GetValue<string>();
        Assert.Contains("USR-001-B", text);
        Assert.Contains("USR-001-C", text);
        Assert.Null(res["result"]!["isError"]);

        var reloaded = ws.LoadSpec(doc.Id)!;
        var req = SpecTree.Requirements(reloaded.Nodes).Single();
        Assert.Equal(3, req.AcceptanceCriteria.Count);
        Assert.Equal("Duplicate email is rejected", req.AcceptanceCriteria[2].Description);
    }

    [Fact]
    public async Task AddRequirementTool_CreatesRequirementWithCriteria()
    {
        using var tmp = new TempWorkspace();
        var (ws, handler, doc) = Seeded(tmp);
        var groupId = ((GroupNode)doc.Nodes[0]).Id;

        var callParams = new JsonObject
        {
            ["name"] = "add_requirement",
            ["arguments"] = new JsonObject
            {
                ["specId"] = "user-management",
                ["groupId"] = groupId,
                ["title"] = "Users can log in",
                ["description"] = "Login.",
                ["criteria"] = new JsonArray("Valid login succeeds", "Wrong password rejected"),
            },
        };
        var res = await handler.HandleAsync(Rpc("tools/call", callParams.ToJsonString()));
        Assert.NotNull(res);
        var text = res!["result"]!["content"]![0]!["text"]!.GetValue<string>();
        Assert.Contains("UM-001", text);

        var reloaded = ws.LoadSpec(doc.Id)!;
        var req = SpecTree.Requirements(reloaded.Nodes).First(r => r.Title == "Users can log in");
        Assert.Equal(2, req.AcceptanceCriteria.Count);
    }

    [Fact]
    public async Task UnknownTool_ReturnsIsError_NotCrash()
    {
        using var tmp = new TempWorkspace();
        var (_, handler, _) = Seeded(tmp);
        var res = await Call(handler, "tools/call", """{"name":"nope_tool","arguments":{}}""");
        Assert.True(res["result"]!["isError"]!.GetValue<bool>());
    }

    [Fact]
    public async Task ListUncovered_FindsNotCoveredRequirement()
    {
        using var tmp = new TempWorkspace();
        var (ws, handler, doc) = Seeded(tmp);
        var spec = ws.LoadSpec(doc.Id)!;
        ((GroupNode)spec.Nodes[0]).Children.Add(new RequirementNode { Id = "USR-009", Title = "Untested thing" });
        ws.SaveSpec(spec);

        var res = await Call(handler, "tools/call", """{"name":"list_uncovered","arguments":{}}""");
        var text = res["result"]!["content"]![0]!["text"]!.GetValue<string>();
        Assert.Contains("USR-009", text);
        Assert.Contains("notCovered", text);
    }

    [Fact]
    public async Task ResourcesAndPrompts_Work()
    {
        using var tmp = new TempWorkspace();
        var (_, handler, _) = Seeded(tmp);

        var report = await Call(handler, "resources/read", """{"uri":"specman://report"}""");
        var text = report["result"]!["contents"]![0]!["text"]!.GetValue<string>();
        Assert.Contains("totalRequirements", text);

        var prompts = await Call(handler, "prompts/list");
        Assert.Contains("draft_acceptance_criteria",
            prompts["result"]!["prompts"]!.AsArray().Select(p => p!["name"]!.GetValue<string>()));

        var prompt = await Call(handler, "prompts/get",
            """{"name":"write_tests_for_requirement","arguments":{"requirementId":"USR-001"}}""");
        var promptText = prompt["result"]!["messages"]![0]!["content"]!["text"]!.GetValue<string>();
        Assert.Contains("USR-001", promptText);
        Assert.Contains("[SpecificationTest", promptText);
    }

    [Fact]
    public async Task StdioTransport_AnswersInitializeAndToolsCall()
    {
        using var tmp = new TempWorkspace();
        var (ws, _, doc) = Seeded(tmp);
        var input = new StringReader(string.Join("\n",
            """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2024-11-05","capabilities":{},"clientInfo":{"name":"t","version":"1"}}}""",
            """{"jsonrpc":"2.0","method":"notifications/initialized"}""",
            """{"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"add_criterion","arguments":{"specId":"user-management","requirementId":"USR-001","description":"Via stdio"}}}""",
            "not json at all",
            ""));
        var output = new StringWriter();
        await McpStdio.RunAsync(ws, input, output);

        var lines = output.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(3, lines.Length); // initialize, tools/call, parse error (notification skipped)
        Assert.Contains("\"specman\"", lines[0]);
        Assert.Contains("USR-001-B", lines[1]);
        Assert.Contains("-32700", lines[2]);

        var reloaded = ws.LoadSpec(doc.Id)!;
        Assert.Contains(SpecTree.Requirements(reloaded.Nodes).Single().AcceptanceCriteria,
            c => c.Description == "Via stdio");
    }
}
