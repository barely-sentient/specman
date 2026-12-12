using System.Diagnostics;
using System.Net;
using System.Reflection;
using System.Net.Sockets;
using System.Text.Json;
using Microsoft.Extensions.FileProviders;
using Specman.Core;

namespace Specman.Cli;

public sealed class Program
{
    public static string Version
    {
        get
        {
            var info = typeof(Program).Assembly
                .GetCustomAttribute<System.Reflection.AssemblyInformationalVersionAttribute>()?.InformationalVersion;
            if (string.IsNullOrEmpty(info)) return "1.0.0";
            var plus = info.IndexOf('+');
            return plus >= 0 ? info[..plus] : info;
        }
    }

    public static async Task<int> Main(string[] args)
    {
        var command = args.FirstOrDefault(a => !a.StartsWith('-')) ?? "serve";

        if (Has(args, "--help") || Has(args, "-h")) { PrintHelp(); return 0; }
        if (Has(args, "--version") || Has(args, "-v")) { Console.WriteLine($"specman {Version}"); return 0; }

        var root = OptionValue(args, "--root") ?? Environment.GetEnvironmentVariable("SPECMAN_ROOT")
            ?? Environment.CurrentDirectory;
        var json = Has(args, "--json");

        try
        {
            switch (command)
            {
                case "init":
                {
                    var ws = WorkspaceService.DiscoverOrInit(root, out var created);
                    if (json) Console.WriteLine(JsonSerializer.Serialize(new { root = ws.RootDir, created, name = ws.ReadManifest().Name }, WorkspaceService.Options));
                    else Console.WriteLine($"Specification workspace {(created ? "initialised" : "already exists")} at {ws.RootDir}");
                    return 0;
                }
                case "status":
                case "report":
                {
                    var ws = WorkspaceService.DiscoverOrInit(root, out _);
                    var report = ReportService.Build(ws);
                    if (json) Console.WriteLine(JsonSerializer.Serialize(report, WorkspaceService.Options));
                    else PrintReport(report);
                    return 0;
                }
                case "run":
                {
                    var ws = WorkspaceService.DiscoverOrInit(root, out _);
                    var previous = ws.LoadRuns().LastOrDefault();
                    Console.Error.WriteLine("Running tests…");
                    var run = await new TestRunner(ws).RunAllAsync();
                    var specs = ws.LoadSpecs();
                    var associations = AssociationDiscovery.Scan(ws.RootDir);
                    var regressions = RegressionDetector.Detect(specs, associations, previous, run);
                    if (json)
                    {
                        Console.WriteLine(JsonSerializer.Serialize(new { run, regressions }, WorkspaceService.Options));
                    }
                    else
                    {
                        Console.WriteLine($"Run {run.Id[..8]}: {run.PassedCount} passed, {run.FailedCount} failed, {run.Results.Count} total");
                        foreach (var p in run.Projects.Where(p => p.Status == "blocked"))
                            Console.WriteLine($"  BLOCKED {Path.GetFileName(p.ProjectPath)}: {p.Error}");
                        foreach (var r in regressions)
                            Console.WriteLine($"  REGRESSION {r.TargetId}: passed -> failed");
                    }
                    return run.FailedCount > 0 || run.Results.Count == 0 || run.Projects.Any(p => p.Status == "blocked") ? 1 : 0;
                }
                case "mcp":
                {
                    // Stdio MCP server: stdout is reserved for JSON-RPC; log to stderr only.
                    var ws = WorkspaceService.DiscoverOrInit(root, out _);
                    await McpStdio.RunAsync(ws, Console.In, Console.Out);
                    return 0;
                }
                case "serve":
                default:
                {
                    var ws = WorkspaceService.DiscoverOrInit(root, out var created);
                    if (created) Console.WriteLine($"Initialised specification workspace at {ws.RootDir}");
                    var portOption = OptionValue(args, "--port");
                    var port = portOption is not null ? int.Parse(portOption) : FindFreePort();
                    var builder = CreateBuilder(args);
                    Configure(builder, ws, port);
                    var app = builder.Build();
                    MapApp(app);
                    await app.StartAsync();
                    var url = app.Urls.FirstOrDefault() ?? $"http://127.0.0.1:{port}";
                    Console.WriteLine($"Specification editor: {url}");
                    Console.WriteLine("Press Ctrl+C to stop.");
                    if (!Has(args, "--no-open") && Environment.GetEnvironmentVariable("SPECMAN_NO_OPEN") != "1" &&
                        !Console.IsOutputRedirected)
                    {
                        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); } catch (Exception) { }
                    }
                    await app.WaitForShutdownAsync();
                    return 0;
                }
            }
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"specman: {ex.Message}");
            return 1;
        }
    }

    /// <summary>Build a web app for a workspace. Used by Main (serve) and by integration tests via WebApplicationFactory.</summary>
    public static WebApplication BuildWebApp(string rootDir, string[]? args = null)
    {
        var ws = WorkspaceService.DiscoverOrInit(rootDir, out _);
        var builder = CreateBuilder(args ?? Array.Empty<string>());
        Configure(builder, ws, null);
        var app = builder.Build();
        MapApp(app);
        return app;
    }

    /// <summary>
    /// Create a builder with wwwroot anchored at the assembly location: as an installed
    /// dotnet tool the default web root otherwise follows the caller's working directory.
    /// WebRootPath can only be set via WebApplicationOptions at creation time.
    /// </summary>
    private static WebApplicationBuilder CreateBuilder(string[] args)
    {
        var localWebRoot = Path.Combine(AppContext.BaseDirectory, "wwwroot");
        var options = Directory.Exists(localWebRoot)
            ? new WebApplicationOptions { Args = args, WebRootPath = localWebRoot }
            : new WebApplicationOptions { Args = args };
        return WebApplication.CreateBuilder(options);
    }

    private static void Configure(WebApplicationBuilder builder, WorkspaceService ws, int? port)
    {
        builder.Services.AddSingleton(ws);
        builder.Services.AddSingleton(new HttpClient { Timeout = TimeSpan.FromMinutes(5) });
        builder.Services.AddProblemDetails();
        builder.Services.AddExceptionHandler<SpecmanExceptionHandler>();
        if (port is not null)
            builder.WebHost.UseUrls($"http://127.0.0.1:{port.Value}");
        else if (builder.Configuration["urls"] is null && Environment.GetEnvironmentVariable("ASPNETCORE_URLS") is null)
            builder.WebHost.UseUrls("http://127.0.0.1:0"); // tests / factory override transport anyway
    }

    /// <summary>
    /// Web root = physical wwwroot when present (dev / dotnet-tool layout), backed by the
    /// wwwroot embedded in this assembly — which is what makes PublishSingleFile a single .exe
    /// with the editor packed inside instead of loose files next to it.
    /// </summary>
    private static IFileProvider BuildWebRootProvider(IWebHostEnvironment env)
    {
        var providers = new List<IFileProvider>();
        var webRoot = env.WebRootPath ?? Path.Combine(env.ContentRootPath, "wwwroot");
        if (Directory.Exists(webRoot))
            providers.Add(new PhysicalFileProvider(webRoot));
        providers.Add(new EmbeddedFileProvider(typeof(Program).Assembly, "Specman.Cli.wwwroot"));
        return providers.Count == 1 ? providers[0] : new CompositeFileProvider(providers);
    }

    private static void MapApp(WebApplication app)
    {
        var webRootProvider = BuildWebRootProvider(app.Environment);
        app.UseExceptionHandler(); // first: sanitised ProblemDetails for everything below
        app.UseStaticFiles(new StaticFileOptions
        {
            FileProvider = webRootProvider,
            OnPrepareResponse = ctx =>
            {
                if (ctx.File.Name == "index.html")
                    ctx.Context.Response.Headers.CacheControl = "no-cache";
            },
        });
        app.MapSpecmanApi();
        app.MapFallback(async context =>
        {
            if (context.Request.Path.StartsWithSegments("/api"))
            {
                context.Response.StatusCode = StatusCodes.Status404NotFound;
                await Results.Problem(statusCode: 404, title: "Not found", detail: "Unknown API route.", type: "urn:specman:not-found").ExecuteAsync(context);
                return;
            }
            var index = webRootProvider.GetFileInfo("index.html");
            if (index.Exists)
            {
                context.Response.ContentType = "text/html; charset=utf-8";
                context.Response.Headers.CacheControl = "no-cache";
                await using var stream = index.CreateReadStream();
                await stream.CopyToAsync(context.Response.Body, context.RequestAborted);
            }
            else
            {
                context.Response.StatusCode = StatusCodes.Status404NotFound;
                await context.Response.WriteAsync("Specman editor assets not found. Build the frontend (see README).");
            }
        });
    }

    private static int FindFreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private static bool Has(string[] args, string flag) => args.Any(a => string.Equals(a, flag, StringComparison.OrdinalIgnoreCase));

    private static string? OptionValue(string[] args, string name)
    {
        for (var i = 0; i < args.Length; i++)
        {
            if (string.Equals(args[i], name, StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length) return args[i + 1];
            if (args[i].StartsWith(name + "=", StringComparison.OrdinalIgnoreCase)) return args[i][(name.Length + 1)..];
        }
        return null;
    }

    private static void PrintReport(Report r)
    {
        Console.WriteLine($"{r.ProjectName}");
        Console.WriteLine($"Specifications: {r.TotalSpecifications}  Groups: {r.TotalGroups}  Requirements: {r.TotalRequirements}  Criteria: {r.TotalAcceptanceCriteria}");
        Console.WriteLine($"Verification progress: {r.VerificationProgressPercent:0.0}% passed ({r.Passed}/{r.TotalRequirements})  Coverage (with tests): {r.CoveragePercent:0.0}%");
        Console.WriteLine($"Passed: {r.Passed}  Failed: {r.Failed}  Blocked: {r.Blocked}  Not covered: {r.NotCovered}  Not run: {r.NotRun}  Manual: {r.Manual}");
        foreach (var req in r.Requirements.Where(x => x.State != "passed"))
            Console.WriteLine($"  {req.State,-12} {req.RequirementId} ({req.TestCount} test{(req.TestCount == 1 ? "" : "s")})");
        foreach (var reg in r.Regressions)
            Console.WriteLine($"REGRESSION {reg.TargetId}: passed -> failed");
        if (r.Runs.Count > 0)
        {
            var latest = r.Runs[0];
            Console.WriteLine($"Latest run {latest.StartedAt:g}: {latest.Passed} passed, {latest.Failed} failed of {latest.Total}");
        }
        else Console.WriteLine("No test runs recorded yet. Run: specman run");
    }

    private static void PrintHelp()
    {
        Console.WriteLine("""
        specman — specification authoring, verification and reporting

        Usage:
          specman                 Start the local specification editor (initialises a workspace if needed)
          specman init            Initialise .specman/ in this directory
          specman status          Print verification status (add --json for machine-readable output)
          specman report          Print the verification report (add --json)
          specman run             Run associated .NET tests and record results (add --json)
          specman mcp             Start the MCP server on stdio (for OpenCode / MCP clients)
          specman serve [--port N] [--no-open] [--root DIR]

        Options:
          --root DIR   Project root (default: nearest .specman workspace, else current directory)
          --json       JSON output (status/report/run)
          --no-open    Do not open a browser on serve
          --version    Print version
        """);
    }
}
