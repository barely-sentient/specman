using System.Text.Json;
using System.Text.Json.Serialization;

namespace Specman.Core;

/// <summary>Persistence for a project's .specman workspace. The single owner of on-disk format.</summary>
public sealed class WorkspaceService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
        PropertyNameCaseInsensitive = true,
    };

    private readonly object _lock = new();
    // Highest client-save sequence applied per spec (guarded by _lock). Browser autosaves
    // carry a monotonic sequence so a stale in-flight save landing after a newer one
    // (e.g. beacon-on-close vs a debounced PUT) can never overwrite newer content.
    private readonly Dictionary<string, long> _clientSeq = new(StringComparer.OrdinalIgnoreCase);

    public string RootDir { get; }
    public string SpecificationDir => Path.Combine(RootDir, ".specman");
    public string SpecsDir => Path.Combine(SpecificationDir, "specifications");
    public string ResultsDir => Path.Combine(SpecificationDir, "results");
    public string HistoryDir => Path.Combine(SpecificationDir, "history");

    public WorkspaceService(string rootDir) => RootDir = Path.GetFullPath(rootDir);

    public static JsonSerializerOptions Options => JsonOptions;

    /// <summary>Walk up from <paramref name="startDir"/> looking for an existing .specman/project.json.</summary>
    public static string? FindWorkspaceRoot(string startDir)
    {
        var dir = new DirectoryInfo(Path.GetFullPath(startDir));
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, ".specman", "project.json")))
                return dir.FullName;
            dir = dir.Parent;
        }
        return null;
    }

    /// <summary>Find an existing workspace, or initialise one at <paramref name="startDir"/>.</summary>
    public static WorkspaceService DiscoverOrInit(string startDir, out bool created)
    {
        var found = FindWorkspaceRoot(startDir);
        if (found is not null)
        {
            created = false;
            return new WorkspaceService(found);
        }
        var ws = new WorkspaceService(startDir);
        ws.Init();
        created = true;
        return ws;
    }

    public bool IsInitialised => File.Exists(Path.Combine(SpecificationDir, "project.json"));

    public ProjectManifest Init()
    {
        lock (_lock)
        {
            Directory.CreateDirectory(SpecsDir);
            Directory.CreateDirectory(ResultsDir);
            Directory.CreateDirectory(HistoryDir);
            var manifestPath = Path.Combine(SpecificationDir, "project.json");
            if (!File.Exists(manifestPath))
            {
                var manifest = new ProjectManifest
                {
                    Name = new DirectoryInfo(RootDir).Name,
                    CreatedAt = DateTimeOffset.UtcNow,
                };
                WriteJsonAtomic(manifestPath, manifest);
                return manifest;
            }
            return ReadJson<ProjectManifest>(manifestPath);
        }
    }

    public ProjectManifest ReadManifest() => ReadJson<ProjectManifest>(Path.Combine(SpecificationDir, "project.json"));

    public IReadOnlyList<SpecDocument> LoadSpecs()
    {
        if (!IsInitialised) Init();
        var docs = new List<SpecDocument>();
        foreach (var file in Directory.EnumerateFiles(SpecsDir, "*.json").OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
        {
            try { docs.Add(ReadJson<SpecDocument>(file)); }
            catch (JsonException) { /* skip unreadable file; validation surface reports it elsewhere */ }
        }
        return docs;
    }

    public SpecDocument? LoadSpec(string id)
    {
        var path = PathForId(id);
        // Fall back to scanning by document id (file name derives from slug, usually equal).
        if (path is null || !File.Exists(path))
            return LoadSpecs().FirstOrDefault(s => string.Equals(s.Id, id, StringComparison.OrdinalIgnoreCase));
        return ReadJson<SpecDocument>(path);
    }

    public SpecDocument CreateSpec(string title, string description = "")
    {
        lock (_lock)
        {
            var slug = Slugify(title);
            if (string.IsNullOrEmpty(slug)) slug = "specification";
            var id = slug;
            var n = 2;
            while (LoadSpec(id) is not null || File.Exists(Path.Combine(SpecsDir, id + ".json")))
                id = $"{slug}-{n++}";
            var doc = new SpecDocument
            {
                Id = id,
                Title = string.IsNullOrWhiteSpace(title) ? "Untitled specification" : title.Trim(),
                Description = description ?? "",
                Revision = 1,
                UpdatedAt = DateTimeOffset.UtcNow,
                Nodes = new List<SpecNode>
                {
                    new GroupNode { Id = NewGroupId(), Title = "Getting started", Children = new() }
                },
            };
            SpecValidator.ValidateDocument(doc);
            WriteJsonAtomic(Path.Combine(SpecsDir, id + ".json"), doc);
            return doc;
        }
    }

    /// <summary>Validate, snapshot current revision to history, bump revision, persist atomically.
    /// If <paramref name="clientSeq"/> is supplied and not newer than the last applied save for
    /// this spec, the save is ignored (stale) and the current stored document is returned.</summary>
    public SpecDocument SaveSpec(SpecDocument doc, long clientSeq = 0)
    {
        lock (_lock)
        {
            if (clientSeq > 0 && _clientSeq.TryGetValue(doc.Id, out var last) && clientSeq <= last)
                return LoadSpec(doc.Id) ?? doc;
            if (clientSeq > 0) _clientSeq[doc.Id] = clientSeq;
            SpecValidator.ValidateDocument(doc);
            var path = Path.Combine(SpecsDir, doc.Id + ".json");
            if (File.Exists(path))
            {
                var dir = Path.Combine(HistoryDir, doc.Id);
                Directory.CreateDirectory(dir);
                var stamp = DateTimeOffset.UtcNow.ToString("yyyyMMddHHmmssfff");
                File.Copy(path, Path.Combine(dir, $"r{doc.Revision}-{stamp}.json"), overwrite: false);
            }
            doc.Revision = (doc.Revision < 1 ? 1 : doc.Revision) + (File.Exists(path) ? 1 : 0);
            doc.UpdatedAt = DateTimeOffset.UtcNow;
            if (doc.SchemaVersion < 1) doc.SchemaVersion = 1;
            WriteJsonAtomic(path, doc);
            return doc;
        }
    }

    public bool DeleteSpec(string id)
    {
        lock (_lock)
        {
            var doc = LoadSpec(id);
            if (doc is null) return false;
            var path = Path.Combine(SpecsDir, doc.Id + ".json");
            if (File.Exists(path)) File.Delete(path);
            return true;
        }
    }

    // ---- run history ----

    public void SaveRun(RunRecord run)
    {
        lock (_lock)
        {
            Directory.CreateDirectory(ResultsDir);
            WriteJsonAtomic(Path.Combine(ResultsDir, $"run-{run.StartedAt:yyyyMMddHHmmss}-{run.Id[..8]}.json"), run);
        }
    }

    /// <summary>All recorded runs, oldest first.</summary>
    public IReadOnlyList<RunRecord> LoadRuns()
    {
        if (!Directory.Exists(ResultsDir)) return Array.Empty<RunRecord>();
        var runs = new List<RunRecord>();
        foreach (var file in Directory.EnumerateFiles(ResultsDir, "run-*.json"))
        {
            try { runs.Add(ReadJson<RunRecord>(file)); } catch (JsonException) { }
        }
        return runs.OrderBy(r => r.StartedAt).ToList();
    }

    public RunRecord? LoadRun(string id) => LoadRuns().FirstOrDefault(r => string.Equals(r.Id, id, StringComparison.OrdinalIgnoreCase));

    // ---- helpers ----

    private string? PathForId(string id)
    {
        var safe = Path.GetFileName(id);
        var p = Path.Combine(SpecsDir, safe + ".json");
        return File.Exists(p) ? p : null;
    }

    internal static string Slugify(string text)
    {
        var chars = text.Trim().ToLowerInvariant().Select(c => char.IsLetterOrDigit(c) ? c : '-').ToArray();
        var slug = new string(chars);
        while (slug.Contains("--")) slug = slug.Replace("--", "-");
        return slug.Trim('-');
    }

    public static string NewGroupId() => "grp-" + Guid.NewGuid().ToString("N")[..8];

    public static string PrefixFor(string specId)
    {
        var words = specId.Split('-', StringSplitOptions.RemoveEmptyEntries);
        if (words.Length == 0) return "SPEC";
        if (words.Length == 1) return words[0][..Math.Min(4, words[0].Length)].ToUpperInvariant();
        return string.Concat(words.Select(w => w[0])).ToUpperInvariant();
    }

    private static T ReadJson<T>(string path)
    {
        using var stream = File.OpenRead(path);
        return JsonSerializer.Deserialize<T>(stream, JsonOptions)
            ?? throw new JsonException($"Empty or invalid JSON in {path}");
    }

    private static void WriteJsonAtomic(string path, object value)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var tmp = path + ".tmp-" + Guid.NewGuid().ToString("N")[..8];
        File.WriteAllText(tmp, JsonSerializer.Serialize(value, JsonOptions));
        File.Move(tmp, path, overwrite: true);
    }
}
