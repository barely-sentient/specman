using Microsoft.AspNetCore.Builder;
using System.Net;
using System.Text;
using System.Text.Json;
using Specman.Cli;
using Xunit;

namespace Specman.Tests;

/// <summary>Integration tests: real HTTP pipeline against a temp workspace (no developer data touched).</summary>
public class ApiTests : IAsyncLifetime
{
    private readonly TempWorkspace _tmp = new();
    private WebApplication? _app;
    private HttpClient _client = null!;
    private string _baseUrl = "";

    public async Task InitializeAsync()
    {
        _app = Program.BuildWebApp(_tmp.Root, new[] { "--urls", "http://127.0.0.1:0" });
        await _app.StartAsync();
        _baseUrl = _app.Urls.First().TrimEnd('/');
        _client = new HttpClient { BaseAddress = new Uri(_baseUrl) };
    }

    public async Task DisposeAsync()
    {
        _client.Dispose();
        if (_app is not null) await _app.StopAsync();
        if (_app is not null) await _app.DisposeAsync();
        _tmp.Dispose();
    }

    private static StringContent Json(string json) => new(json, Encoding.UTF8, "application/json");

    [Fact]
    public async Task Health_AndWorkspace_Respond()
    {
        var health = await _client.GetAsync("/api/v1/health");
        health.EnsureSuccessStatusCode();
        Assert.Contains("specman-tests-", await health.Content.ReadAsStringAsync());

        var ws = await _client.GetAsync("/api/v1/workspace");
        ws.EnsureSuccessStatusCode();
    }

    [Fact]
    public async Task CreateSaveLoadSpec_AndReport()
    {
        var create = await _client.PostAsync("/api/v1/specifications", Json("""{"title":"User Management","description":"Users"}"""));
        Assert.Equal(HttpStatusCode.Created, create.StatusCode);
        var createdJson = await create.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(createdJson);
        Assert.Equal("user-management", doc.RootElement.GetProperty("id").GetString());

        var saveBody = """
        {
          "title": "User Management",
          "description": "Users",
          "nodes": [
            { "type": "group", "id": "grp-1", "title": "Registration", "description": "", "children": [
              { "type": "requirement", "id": "USR-001", "title": "Users can register", "description": "Register.",
                "verificationMode": "automated",
                "acceptanceCriteria": [ { "id": "USR-001-A", "description": "Valid registration" } ] }
            ] }
          ]
        }
        """;
        var save = await _client.PutAsync("/api/v1/specifications/user-management", Json(saveBody));
        save.EnsureSuccessStatusCode();
        using var savedDoc = JsonDocument.Parse(await save.Content.ReadAsStringAsync());
        Assert.Equal(2, savedDoc.RootElement.GetProperty("revision").GetInt32());

        var report = await _client.GetAsync("/api/v1/report");
        report.EnsureSuccessStatusCode();
        using var reportDoc = JsonDocument.Parse(await report.Content.ReadAsStringAsync());
        Assert.Equal(1, reportDoc.RootElement.GetProperty("totalRequirements").GetInt32());
        Assert.Equal(1, reportDoc.RootElement.GetProperty("notCovered").GetInt32());
    }

    [Fact]
    public async Task DraftSpec_WithEmptyTitles_SavesViaPutAndBeaconPost()
    {
        var create = await _client.PostAsync("/api/v1/specifications", Json("""{"title":"Draft Spec"}"""));
        create.EnsureSuccessStatusCode();

        var draftBody = """
        { "title": "Draft Spec", "description": "", "nodes": [
          { "type": "group", "id": "g1", "title": "", "children": [
            { "type": "group", "id": "g2", "title": "", "children": [
              { "type": "requirement", "id": "D-001", "title": "", "description": "", "verificationMode": "automated",
                "acceptanceCriteria": [ { "id": "D-001-A", "description": "" } ] }
            ] }
          ] }
        ] }
        """;

        // PUT (normal autosave): drafts at every level must persist, not 400.
        var put = await _client.PutAsync("/api/v1/specifications/draft-spec", Json(draftBody));
        put.EnsureSuccessStatusCode();

        // POST /save alias (sendBeacon on tab close): same payload must save too.
        var post = await _client.PostAsync("/api/v1/specifications/draft-spec/save", Json(draftBody));
        post.EnsureSuccessStatusCode();

        var loaded = await _client.GetAsync("/api/v1/specifications/draft-spec");
        loaded.EnsureSuccessStatusCode();
        var body = await loaded.Content.ReadAsStringAsync();
        Assert.Contains("D-001-A", body);
    }

    [Fact]
    public async Task InvalidSpec_ReturnsProblemDetails400_AndUnknownIs404()
    {
        var create = await _client.PostAsync("/api/v1/specifications", Json("""{"title":"Bad Spec"}"""));
        create.EnsureSuccessStatusCode();

        var badBody = """
        { "title": "Bad Spec", "description": "", "nodes": [
          { "type": "group", "id": "g", "title": "G", "children": [
            { "type": "requirement", "id": "X-1", "title": "one", "acceptanceCriteria": [] },
            { "type": "requirement", "id": "X-1", "title": "two", "acceptanceCriteria": [] }
          ] }
        ] }
        """;
        var bad = await _client.PutAsync("/api/v1/specifications/bad-spec", Json(badBody));
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
        Assert.Contains("application/problem+json", bad.Content.Headers.ContentType?.ToString() ?? "");
        Assert.Contains("Duplicate id", await bad.Content.ReadAsStringAsync());

        var missing = await _client.GetAsync("/api/v1/specifications/nope");
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        Assert.Contains("application/problem+json", missing.Content.Headers.ContentType?.ToString() ?? "");
    }

    [Fact]
    public async Task AiStatus_RespondsWithProviderInfo()
    {
        var res = await _client.GetAsync("/api/v1/ai/status");
        res.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
        // Default provider: opencode-cli when `opencode` is on PATH, else ollama.
        Assert.Contains(doc.RootElement.GetProperty("provider").GetString(),
            new[] { "ollama", "opencode-cli" });
        Assert.True(doc.RootElement.TryGetProperty("guidance", out _));
    }

    [Fact]
    public async Task OpenCodeSignIn_ReturnsInstructionsWithoutLaunching_WhenDisabled()
    {
        var previous = Environment.GetEnvironmentVariable("SPECMAN_AI_DISABLE_EXTERNAL_LAUNCH");
        Environment.SetEnvironmentVariable("SPECMAN_AI_DISABLE_EXTERNAL_LAUNCH", "1");
        try
        {
            var res = await _client.PostAsync("/api/v1/ai/opencode-signin", Json("{}"));
            res.EnsureSuccessStatusCode();
            using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
            Assert.False(doc.RootElement.GetProperty("launched").GetBoolean());
            Assert.False(doc.RootElement.GetProperty("browserOpened").GetBoolean());
            Assert.Contains("/connect", doc.RootElement.GetProperty("instructions").GetString());
        }
        finally
        {
            Environment.SetEnvironmentVariable("SPECMAN_AI_DISABLE_EXTERNAL_LAUNCH", previous);
        }
    }

    [Fact]
    public async Task McpHttp_InitializeAndToolsList()
    {
        var init = await _client.PostAsync("/api/v1/mcp",
            Json("""{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-03-26","capabilities":{},"clientInfo":{"name":"test","version":"1"}}}"""));
        init.EnsureSuccessStatusCode();
        Assert.Contains("specman", await init.Content.ReadAsStringAsync());

        var tools = await _client.PostAsync("/api/v1/mcp",
            Json("""{"jsonrpc":"2.0","id":2,"method":"tools/list","params":{}}"""));
        tools.EnsureSuccessStatusCode();
        var body = await tools.Content.ReadAsStringAsync();
        Assert.Contains("add_criteria", body);
        Assert.Contains("run_tests", body);
    }

    [Fact]
    public async Task Root_ReturnsEditorHtml()
    {
        var res = await _client.GetAsync("/");
        res.EnsureSuccessStatusCode();
        Assert.Contains("text/html", res.Content.Headers.ContentType?.ToString() ?? "");
        Assert.Contains("id=\"root\"", await res.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task UnknownApiRoute_ReturnsProblem_NotHtml()
    {
        var res = await _client.GetAsync("/api/v1/does-not-exist");
        Assert.Equal(HttpStatusCode.NotFound, res.StatusCode);
        Assert.Contains("application/problem+json", res.Content.Headers.ContentType?.ToString() ?? "");
    }
}
