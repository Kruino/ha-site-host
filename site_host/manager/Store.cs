using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.RegularExpressions;

/// <summary>A problem that is explained to the user. Code lets the panel offer a way on.</summary>
class SiteException(string message, string? code = null) : Exception(message)
{
    public string? Code => code;
}

/// <summary>Everything Site Host knows about what it hosts. Never changed in place: see <see cref="Store"/>.</summary>
record Registry(int Version, int NextNumber, Site[] Sites, Database[] Databases)
{
    public Site Site(string id) => Sites.FirstOrDefault(s => s.Id == id) ?? throw new SiteException("That site no longer exists.");
    public Database Database(string id) => Databases.FirstOrDefault(d => d.Id == id) ?? throw new SiteException("That database no longer exists.");
    public Site[] UsersOf(string databaseId) => [.. Sites.Where(s => s.Databases.Any(l => l.DatabaseId == databaseId))];
}

/// <summary>Folders and files are relative to /data. Number gives the site its own system user and port.</summary>
record Site(
    string Id, string Name, int Number, string DataDir, string SettingsFile, bool Enabled,
    string Fallback, // auto | page | missing: what a static site does with an address it has no file for
    Release? Current, Release? Previous, Address[] Addresses, DatabaseLink[] Databases)
{
    public int Uid => 20000 + Number;
    public int Port => 21000 + Number;
    public bool UnderPath => Addresses.Any(a => a.Path != "");
    public bool ShowsPageForUnknown => Fallback == "page" || Fallback == "auto" && Current?.Facts.SinglePage == true;
}

record Release(string Dir, string Kind, string? Entry, string FileName, DateTimeOffset UploadedAt, SiteFacts Facts)
{
    public const string Static = "static", DotNet = "dotnet";
}

/// <summary>Host "*" is any name that has no site of its own. Path is "" or like "/shop".</summary>
record Address(string Host, string Path)
{
    public const string AnyHost = "*";
    public override string ToString() => (Host == AnyHost ? "port 8080" : Host) + Path;
}

/// <summary>Name is the name of the connection string the site reads: ConnectionStrings:Name.</summary>
record DatabaseLink(string Name, string DatabaseId);

/// <summary>Every database has a role of its own, which can open that database and nothing else.</summary>
record Database(string Id, string Name, string Role, string Password, int? ConnectionLimit);

/// <summary>
/// Keeps the registry in one file that is replaced in a single step, so an interruption leaves
/// either the old or the new state and never something in between.
/// </summary>
class Store(string root, SystemLog log)
{
    readonly Lock _lock = new();
    readonly string _path = Path.Combine(root, "sitehost.json");
    Registry? _registry;

    public string Root => root;
    public Registry Now => _registry ?? throw new SiteException("Site Host is still starting. Try again in a moment.");
    public bool Loaded => _registry is not null;

    public string Full(string relative) => Path.Combine(root, relative);

    public void Load()
    {
        // The upgrade from version 1 writes this file as its last step, so without it there is nothing to undo.
        if (!File.Exists(_path) && !File.Exists(_path + ".bak"))
        {
            var first = Upgrade.FromVersion1(root, log);
            lock (_lock) Write(first);
            return;
        }
        _registry = Read(_path) ?? Read(_path + ".bak")
            ?? throw new SiteException("The list of sites (sitehost.json) cannot be read. Nothing was changed; restore a Home Assistant backup of this app.");
    }

    public Registry Update(Func<Registry, Registry> change)
    {
        lock (_lock)
        {
            var next = change(Now);
            Write(next);
            return next;
        }
    }

    public Site UpdateSite(string id, Func<Site, Site> change) =>
        Update(r => r with { Sites = [.. r.Sites.Select(s => s.Id == id ? change(s) : s)] }).Site(id);

    public Database UpdateDatabase(string id, Func<Database, Database> change) =>
        Update(r => r with { Databases = [.. r.Databases.Select(d => d.Id == id ? change(d) : d)] }).Database(id);

    static Registry? Read(string path)
    {
        try { return File.Exists(path) ? JsonSerializer.Deserialize<Registry>(File.ReadAllText(path)) : null; }
        catch (JsonException) { return null; }
    }

    void Write(Registry next)
    {
        var temp = _path + ".tmp";
        File.Delete(temp);
        using (var file = new FileStream(temp, new FileStreamOptions
        {
            Mode = FileMode.CreateNew, Access = FileAccess.Write,
            UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite, // holds database passwords
        }))
        {
            JsonSerializer.Serialize(file, next);
            file.Flush(flushToDisk: true);
        }
        if (File.Exists(_path)) File.Replace(temp, _path, _path + ".bak");
        else File.Move(temp, _path);
        _registry = next;
    }
}

/// <summary>Brings an installation of version 1, which held one site and one database, into the registry.</summary>
static class Upgrade
{
    public const string MainId = "main";

    /// <summary>
    /// Only reads. The folders stay where version 1 put them and the registry points at them, so there
    /// is nothing to move and nothing that can be left half moved.
    /// </summary>
    public static Registry FromVersion1(string root, SystemLog log)
    {
        var used = Directory.Exists(Path.Combine(root, "sites")) || File.Exists(Path.Combine(root, "postgres", "PG_VERSION"));
        if (!used) return new Registry(1, 1, [], []);

        var hosts = Cloudflare.ReadHostnames(root);
        var site = new Site(MainId, "Main site", 1, "appdata", "settings.json", Enabled: true, Fallback: "auto",
            ReleaseIn(root, "sites/current"), ReleaseIn(root, "sites/previous"),
            [.. hosts.Select(h => new Address(h, "")), new Address(Address.AnyHost, "")],
            [new DatabaseLink("Default", MainId)]);
        // No connection limit, because version 1 had none.
        var database = new Database(MainId, "site", "site", Postgres.NewPassword(), null);
        log.Write($"Upgraded from version 1: \"{site.Name}\" with {hosts.Length} public addresses and the database \"site\".");
        return new Registry(1, 2, [site], [database]);
    }

    static Release? ReleaseIn(string root, string relative)
    {
        var dir = Path.Combine(root, relative);
        if (!Directory.Exists(dir) || Package.FindEntry(dir) is not { } entry) return null;
        var name = "unknown.zip";
        var uploaded = new DateTimeOffset(Directory.GetLastWriteTimeUtc(dir), TimeSpan.Zero);
        try
        {
            using var meta = JsonDocument.Parse(File.ReadAllText(Path.Combine(dir, ".sitehost.json")));
            name = meta.RootElement.GetProperty("FileName").GetString() ?? name;
            uploaded = meta.RootElement.GetProperty("UploadedAt").GetDateTimeOffset();
        }
        catch (Exception e) when (e is IOException or JsonException or KeyNotFoundException or FormatException or InvalidOperationException) { }
        return new Release(relative, Release.DotNet, Path.GetFileName(entry), name, uploaded, Package.Examine(dir, Release.DotNet, entry));
    }
}

/// <summary>The last lines a site or the host itself wrote. Known secrets never get in.</summary>
class LineLog(int limit = 500)
{
    static readonly Regex SecretInUrl = new(
        @"(?<=[?&;](?:[a-z_\-]*(?:key|token|secret|password|passwd|pwd|signature)|sig|auth)=)[^&\s""'<>]+",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    readonly ConcurrentQueue<(long Number, string Text)> _lines = new();
    long _last;
    string[] _secrets = [];

    /// <summary>Values to blank out wherever they turn up, such as passwords and settings.</summary>
    public void Hide(IEnumerable<string> secrets) =>
        _secrets = [.. secrets.Where(s => s.Length >= 6).Distinct().OrderByDescending(s => s.Length)];

    public void Write(string line)
    {
        foreach (var secret in _secrets) line = line.Replace(secret, "•••");
        line = SecretInUrl.Replace(line, "•••");
        if (line.Length > 4000) line = line[..4000] + "…";
        _lines.Enqueue((Interlocked.Increment(ref _last), $"{DateTimeOffset.Now:HH:mm:ss} {line}"));
        while (_lines.Count > limit) _lines.TryDequeue(out _);
    }

    public object After(long number)
    {
        var lines = _lines.Where(l => l.Number > number).ToArray();
        return new { last = lines.Length > 0 ? lines[^1].Number : number, lines = lines.Select(l => l.Text) };
    }

    public long Last => Interlocked.Read(ref _last);

    public string Tail(int count, long after) => string.Join("\n", _lines.Where(l => l.Number > after).TakeLast(count).Select(l => l.Text));
}

/// <summary>What the host itself, PostgreSQL, the router and cloudflared report.</summary>
class SystemLog : LineLog;
