using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http.Features;

// Site Host manager.
//
// Listens on the ingress port only, which Home Assistant reaches through its
// authenticated proxy. It never listens on the public site port: the uploaded
// site owns that port, so nothing here is reachable from the internet.

const long MaxUploadBytes = 200L * 1024 * 1024;

var builder = WebApplication.CreateBuilder(args);

var ingressPort = int.Parse(Environment.GetEnvironmentVariable("INGRESS_PORT") ?? "8099");
builder.WebHost.ConfigureKestrel(k =>
{
    k.ListenAnyIP(ingressPort);
    k.Limits.MaxRequestBodySize = MaxUploadBytes;
});
builder.Services.Configure<FormOptions>(o => o.MultipartBodyLengthLimit = MaxUploadBytes);
builder.Services.AddSingleton<SiteRunner>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<SiteRunner>());
builder.Services.AddSingleton<Cloudflare>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<Cloudflare>());

var app = builder.Build();

// Only the Supervisor's ingress proxy may talk to the manager. Uploading a
// site means running its code, so this must not be reachable any other way.
var allowedIps = (Environment.GetEnvironmentVariable("ALLOWED_IPS") ?? "172.30.32.2")
    .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
    .Select(IPAddress.Parse)
    .ToHashSet();

app.Use(async (ctx, next) =>
{
    var ip = ctx.Connection.RemoteIpAddress;
    if (ip is { IsIPv4MappedToIPv6: true }) ip = ip.MapToIPv4();
    if (ip is null || !allowedIps.Contains(ip))
    {
        ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
        return;
    }
    await next();
});

app.UseDefaultFiles();
app.UseStaticFiles();

app.MapGet("/health", () => Results.Ok(new { status = "ok" }));

app.MapGet("/api/status", (SiteRunner runner) => runner.Status());

app.MapPost("/api/upload", async (IFormFile? file, SiteRunner runner) =>
{
    if (file is null || file.Length == 0)
        return Results.BadRequest(new { error = "No file was uploaded." });
    try
    {
        await using var stream = file.OpenReadStream();
        await runner.DeployAsync(stream, Path.GetFileName(file.FileName));
        return Results.Ok(runner.Status());
    }
    catch (SiteException e)
    {
        return Results.BadRequest(new { error = e.Message });
    }
    catch (InvalidDataException)
    {
        return Results.BadRequest(new { error = "That file is not a valid zip archive." });
    }
}).DisableAntiforgery();

app.MapPost("/api/restart", async (SiteRunner runner) => await Act(runner.RestartAsync, runner.Status));
app.MapPost("/api/stop", async (SiteRunner runner) => await Act(runner.StopSiteAsync, runner.Status));
app.MapPost("/api/rollback", async (SiteRunner runner) => await Act(runner.RollbackAsync, runner.Status));

app.MapGet("/api/settings", (SiteRunner runner) => new { keys = runner.SettingKeys() });
app.MapPost("/api/settings", async (SettingsRequest req, SiteRunner runner) =>
    await Act(() => runner.SaveSettingsAsync(req.Text ?? "", req.Remove), () => new { keys = runner.SettingKeys() }));

app.MapGet("/api/database/export", async (SiteRunner runner) =>
{
    try
    {
        var path = await runner.ExportDatabaseAsync();
        var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None, 81920, FileOptions.DeleteOnClose);
        return Results.File(stream, "application/sql", $"site-{DateTime.Now:yyyyMMdd-HHmmss}.sql");
    }
    catch (SiteException e) { return Results.BadRequest(new { error = e.Message }); }
});
app.MapPost("/api/database/import", async (IFormFile? file, SiteRunner runner) =>
{
    if (file is null || file.Length == 0)
        return Results.BadRequest(new { error = "No file was uploaded." });
    await using var stream = file.OpenReadStream();
    return await Act(() => runner.ImportDatabaseAsync(stream), runner.Status);
}).DisableAntiforgery();

app.MapGet("/api/cloudflare", (Cloudflare cf) => cf.Status());
app.MapPost("/api/cloudflare/login", async (Cloudflare cf) => await Act(cf.BeginLoginAsync, cf.Status));
app.MapPost("/api/cloudflare/hostname", async (HostnameRequest req, Cloudflare cf) =>
    await Act(() => cf.AddHostnameAsync(req.Hostname ?? "", req.Overwrite), cf.Status));
app.MapPost("/api/cloudflare/hostname/remove", async (HostnameRequest req, Cloudflare cf) =>
    await Act(() => cf.RemoveHostnameAsync(req.Hostname ?? ""), cf.Status));
app.MapPost("/api/cloudflare/disconnect", async (Cloudflare cf) => await Act(cf.DisconnectAsync, cf.Status));

app.Run();

static async Task<IResult> Act(Func<Task> action, Func<object> status)
{
    try
    {
        await action();
        return Results.Ok(status());
    }
    catch (SiteException e)
    {
        return Results.BadRequest(new { error = e.Message });
    }
}

class SiteException(string message) : Exception(message);

record HostnameRequest(string? Hostname, bool Overwrite);
record SettingsRequest(string? Text, string? Remove);

/// <summary>Stores the uploaded site under /data and keeps it running as a child process.</summary>
class SiteRunner : IHostedService
{
    const long MaxUnpackedBytes = 1024L * 1024 * 1024;
    const string MetaFile = ".sitehost.json";
    const int MaxLogLines = 400;
    const int MaxQuickCrashes = 5;

    static readonly Regex SettingKeyPattern = new("^[A-Za-z_][A-Za-z0-9_]*$", RegexOptions.Compiled);
    // The host decides these; a setting must not move the site off its port.
    static readonly string[] ReservedSettings = ["ASPNETCORE_HTTP_PORTS", "ASPNETCORE_HTTPS_PORTS", "ASPNETCORE_URLS", "DATA_DIR"];

    readonly string _sites, _current, _previous, _appData, _settingsPath, _tmp;
    readonly int _port;
    readonly SemaphoreSlim _gate = new(1, 1);
    readonly ConcurrentQueue<string> _log = new();
    readonly Postgres _postgres;

    Process? _proc;
    string _state = "empty"; // empty | starting | running | stopped | crashed | failed
    DateTimeOffset? _startedAt;
    int _quickCrashes;
    bool _shuttingDown;

    public SiteRunner()
    {
        var root = Environment.GetEnvironmentVariable("DATA_ROOT") ?? "/data";
        _sites = Path.Combine(root, "sites");
        _current = Path.Combine(_sites, "current");
        _previous = Path.Combine(_sites, "previous");
        _appData = Path.Combine(root, "appdata");
        _settingsPath = Path.Combine(root, "settings.json");
        _tmp = Path.Combine(root, "tmp");
        _port = int.Parse(Environment.GetEnvironmentVariable("SITE_PORT") ?? "8080");
        _postgres = new Postgres(Path.Combine(root, "postgres"), Log);
    }

    public async Task StartAsync(CancellationToken ct)
    {
        Directory.CreateDirectory(_sites);
        Directory.CreateDirectory(_appData);
        if (Directory.Exists(_tmp)) Directory.Delete(_tmp, true);
        Directory.CreateDirectory(_tmp);
        foreach (var leftover in Directory.GetDirectories(_sites, "incoming-*"))
            Directory.Delete(leftover, true);

        await _gate.WaitAsync(ct);
        try
        {
            // The database comes up first so the site can connect as soon as it starts.
            await _postgres.StartAsync();
            if (FindEntry(_current) is not null) StartProcess();
            else Log("No site uploaded yet.");
        }
        finally { _gate.Release(); }
    }

    public async Task StopAsync(CancellationToken ct)
    {
        _shuttingDown = true;
        await _gate.WaitAsync(ct);
        try
        {
            StopProcess();
            await _postgres.StopAsync();
        }
        finally { _gate.Release(); }
    }

    public object Status()
    {
        var entry = FindEntry(_current);
        var meta = ReadMeta(_current);
        return new
        {
            state = entry is null ? "empty" : _state,
            port = _port,
            entry = entry is null ? null : Path.GetFileName(entry),
            fileName = meta?.FileName,
            uploadedAt = meta?.UploadedAt,
            startedAt = _startedAt,
            listening = _state == "running" && IsListening(),
            hasPrevious = FindEntry(_previous) is not null,
            previousUploadedAt = ReadMeta(_previous)?.UploadedAt,
            database = new { state = _postgres.State, name = Postgres.Database, version = _postgres.Version },
            log = _log.ToArray(),
        };
    }

    public async Task DeployAsync(Stream zip, string fileName)
    {
        var incoming = Path.Combine(_sites, "incoming-" + Guid.NewGuid().ToString("N"));
        await _gate.WaitAsync();
        try
        {
            using (var archive = OpenZip(zip))
            {
                if (archive.Entries.Sum(e => e.Length) > MaxUnpackedBytes)
                    throw new SiteException("The archive unpacks to more than 1 GB.");
                // ExtractToDirectory refuses entries that would land outside the target.
                archive.ExtractToDirectory(incoming);
            }

            // Accept both "files at the top level" and "one folder holding the files".
            var siteRoot = incoming;
            if (FindEntry(siteRoot) is null
                && Directory.GetFiles(siteRoot).Length == 0
                && Directory.GetDirectories(siteRoot) is [var only])
                siteRoot = only;

            if (FindEntry(siteRoot) is null)
                throw new SiteException(
                    "This zip is not a published ASP.NET app. It must contain exactly one " +
                    "*.runtimeconfig.json with its matching .dll (the output of `dotnet publish`).");

            File.WriteAllText(Path.Combine(siteRoot, MetaFile),
                JsonSerializer.Serialize(new SiteMeta(fileName, DateTimeOffset.UtcNow)));

            Log($"--- Deploying {fileName} ---");
            StopProcess();
            if (Directory.Exists(_previous)) Directory.Delete(_previous, true);
            if (Directory.Exists(_current)) Directory.Move(_current, _previous);
            Directory.Move(siteRoot, _current);

            _quickCrashes = 0;
            StartProcess();
            if (await WaitUntilListeningAsync(TimeSpan.FromSeconds(30)))
                return;

            // The new version did not come up: put the old one back.
            var tail = string.Join("\n", _log.TakeLast(15));
            StopProcess();
            Directory.Delete(_current, true);
            if (Directory.Exists(_previous))
            {
                Directory.Move(_previous, _current);
                Log("--- New version failed to start; restored the previous one ---");
                StartProcess();
            }
            else
            {
                _state = "empty";
            }
            throw new SiteException($"The site did not start listening on port {_port}, so it was not kept.\n\n{tail}");
        }
        finally
        {
            if (Directory.Exists(incoming)) Directory.Delete(incoming, true);
            _gate.Release();
        }
    }

    // ---- settings: environment variables handed to the site (secrets, options) ----

    Dictionary<string, string> LoadSettings()
    {
        try
        {
            return File.Exists(_settingsPath)
                ? JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(_settingsPath)) ?? []
                : [];
        }
        catch (JsonException)
        {
            Log("The saved settings are unreadable and were ignored.");
            return [];
        }
    }

    /// <summary>Only the names: values are write-only and never leave the app.</summary>
    public string[] SettingKeys() => [.. LoadSettings().Keys.Order(StringComparer.OrdinalIgnoreCase)];

    /// <summary>Adds or replaces settings from "KEY=value" lines, optionally removes one, then restarts the site.</summary>
    public async Task SaveSettingsAsync(string text, string? remove)
    {
        await _gate.WaitAsync();
        try
        {
            var settings = LoadSettings();
            foreach (var raw in text.Split('\n'))
            {
                var line = raw.Trim();
                if (line.Length == 0 || line.StartsWith('#')) continue;
                var eq = line.IndexOf('=');
                if (eq <= 0) throw new SiteException($"Each line must look like KEY=value. Problem: \"{line[..Math.Min(line.Length, 20)]}…\"");
                // "Jwt:Key" is the appsettings spelling; "Jwt__Key" is the same thing as an environment variable.
                var key = line[..eq].Trim().Replace(":", "__");
                if (!SettingKeyPattern.IsMatch(key)) throw new SiteException($"\"{key}\" is not a valid setting name.");
                if (ReservedSettings.Contains(key, StringComparer.OrdinalIgnoreCase))
                    throw new SiteException($"{key} is managed by Site Host and cannot be set.");
                settings[key] = line[(eq + 1)..].Trim();
            }
            if (!string.IsNullOrWhiteSpace(remove)) settings.Remove(remove.Trim());

            File.WriteAllText(_settingsPath, JsonSerializer.Serialize(settings));
            File.SetUnixFileMode(_settingsPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);

            if (FindEntry(_current) is not null && _state != "stopped")
            {
                Log("--- Settings changed; restarting the site ---");
                StopProcess();
                _quickCrashes = 0;
                StartProcess();
                await WaitUntilListeningAsync(TimeSpan.FromSeconds(10));
            }
        }
        finally { _gate.Release(); }
    }

    // ---- database backup and restore ----

    public async Task<string> ExportDatabaseAsync()
    {
        var path = Path.Combine(_tmp, $"export-{Guid.NewGuid():N}.sql");
        await _postgres.DumpAsync(path);
        return path;
    }

    /// <summary>Replaces the whole database with an uploaded plain-SQL dump (pg_dump format).</summary>
    public async Task ImportDatabaseAsync(Stream sql)
    {
        var upload = Path.Combine(_tmp, $"import-{Guid.NewGuid():N}.sql");
        await _gate.WaitAsync();
        try
        {
            await using (var file = File.Create(upload)) await sql.CopyToAsync(file);
            var wasRunning = _proc is not null;
            Log("--- Importing a database dump ---");
            StopProcess();
            try { await _postgres.ImportAsync(upload); }
            finally
            {
                if (wasRunning)
                {
                    _quickCrashes = 0;
                    StartProcess();
                    await WaitUntilListeningAsync(TimeSpan.FromSeconds(15));
                }
            }
            Log("--- Database import finished ---");
        }
        finally
        {
            File.Delete(upload);
            _gate.Release();
        }
    }

    public async Task RestartAsync()
    {
        await _gate.WaitAsync();
        try
        {
            if (FindEntry(_current) is null) throw new SiteException("No site has been uploaded.");
            Log("--- Restart requested ---");
            StopProcess();
            _quickCrashes = 0;
            StartProcess();
            await WaitUntilListeningAsync(TimeSpan.FromSeconds(10));
        }
        finally { _gate.Release(); }
    }

    public async Task StopSiteAsync()
    {
        await _gate.WaitAsync();
        try
        {
            Log("--- Stop requested ---");
            StopProcess();
        }
        finally { _gate.Release(); }
    }

    public async Task RollbackAsync()
    {
        await _gate.WaitAsync();
        try
        {
            if (FindEntry(_previous) is null) throw new SiteException("There is no previous version to go back to.");
            Log("--- Switching to the previous version ---");
            StopProcess();
            var swap = Path.Combine(_sites, "incoming-swap");
            Directory.Move(_current, swap);
            Directory.Move(_previous, _current);
            Directory.Move(swap, _previous);
            _quickCrashes = 0;
            StartProcess();
            await WaitUntilListeningAsync(TimeSpan.FromSeconds(10));
        }
        finally { _gate.Release(); }
    }

    // ---- process handling (callers hold _gate) ----

    void StartProcess()
    {
        var entry = FindEntry(_current);
        if (entry is null) { _state = "empty"; return; }

        var psi = new ProcessStartInfo("dotnet")
        {
            WorkingDirectory = _current,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        psi.ArgumentList.Add(entry);
        psi.Environment.Remove("ASPNETCORE_URLS");
        psi.Environment["ASPNETCORE_HTTP_PORTS"] = _port.ToString();
        psi.Environment["ASPNETCORE_ENVIRONMENT"] = "Production";
        // Lets a site built for an older .NET run on the runtime in this image.
        psi.Environment["DOTNET_ROLL_FORWARD"] = "Major";
        // Folder that survives new uploads, restarts and app updates.
        psi.Environment["DATA_DIR"] = _appData;
        // Read in the site with builder.Configuration.GetConnectionString("Default").
        if (_postgres.State == "running")
            psi.Environment["ConnectionStrings__Default"] = _postgres.ConnectionString;
        // Settings from the panel come last, so they can override the defaults above.
        foreach (var (key, value) in LoadSettings())
            if (!ReservedSettings.Contains(key, StringComparer.OrdinalIgnoreCase))
                psi.Environment[key] = value;

        var proc = new Process { StartInfo = psi, EnableRaisingEvents = true };
        proc.OutputDataReceived += (_, e) => { if (e.Data is not null) Log(e.Data); };
        proc.ErrorDataReceived += (_, e) => { if (e.Data is not null) Log(e.Data); };
        proc.Exited += (_, _) => _ = OnExitedAsync(proc);

        _proc = proc;
        _state = "starting";
        _startedAt = DateTimeOffset.UtcNow;
        proc.Start();
        proc.BeginOutputReadLine();
        proc.BeginErrorReadLine();
        Log($"Started {Path.GetFileName(entry)} on port {_port} (pid {proc.Id}).");
        _state = "running";
    }

    void StopProcess()
    {
        var proc = _proc;
        _proc = null;
        if (proc is null) return;
        try
        {
            if (!proc.HasExited)
            {
                proc.Kill(entireProcessTree: true);
                proc.WaitForExit(5000);
            }
        }
        catch (InvalidOperationException) { }
        proc.Dispose();
        if (_state != "empty") _state = "stopped";
    }

    async Task OnExitedAsync(Process proc)
    {
        await _gate.WaitAsync();
        try
        {
            // Stopped on purpose, or already replaced by a newer process.
            if (!ReferenceEquals(proc, _proc) || _shuttingDown) return;

            var ranFor = DateTimeOffset.UtcNow - (_startedAt ?? DateTimeOffset.UtcNow);
            _quickCrashes = ranFor < TimeSpan.FromMinutes(1) ? _quickCrashes + 1 : 0;
            Log($"The site exited with code {proc.ExitCode}.");
            _proc = null;
            proc.Dispose();

            if (_quickCrashes >= MaxQuickCrashes)
            {
                _state = "failed";
                Log("It keeps crashing right after start, so it will not be restarted again. Upload a fix or press Restart.");
                return;
            }
            _state = "crashed";
        }
        finally { _gate.Release(); }

        await Task.Delay(TimeSpan.FromSeconds(5));

        await _gate.WaitAsync();
        try
        {
            if (_state == "crashed" && _proc is null && !_shuttingDown) StartProcess();
        }
        finally { _gate.Release(); }
    }

    async Task<bool> WaitUntilListeningAsync(TimeSpan timeout)
    {
        var proc = _proc;
        var deadline = DateTimeOffset.UtcNow + timeout;
        while (DateTimeOffset.UtcNow < deadline)
        {
            if (proc is null || proc.HasExited) return false;
            if (IsListening()) return true;
            await Task.Delay(300);
        }
        return false;
    }

    bool IsListening()
    {
        try
        {
            using var client = new TcpClient();
            return client.ConnectAsync(IPAddress.Loopback, _port).Wait(500) && client.Connected;
        }
        catch (Exception) { return false; }
    }

    // ---- helpers ----

    static ZipArchive OpenZip(Stream stream)
    {
        // Malformed input surfaces as several exception types depending on where parsing fails.
        try { return new ZipArchive(stream, ZipArchiveMode.Read); }
        catch (Exception e) when (e is InvalidDataException or ArgumentException or IOException)
        {
            throw new SiteException("That file is not a valid zip archive.");
        }
    }

    /// <summary>Returns the entry .dll of a published app, or null if the folder is not one.</summary>
    static string? FindEntry(string dir)
    {
        if (!Directory.Exists(dir)) return null;
        if (Directory.GetFiles(dir, "*.runtimeconfig.json") is not [var config]) return null;
        var dll = config[..^".runtimeconfig.json".Length] + ".dll";
        return File.Exists(dll) ? dll : null;
    }

    static SiteMeta? ReadMeta(string dir)
    {
        try
        {
            var path = Path.Combine(dir, MetaFile);
            return File.Exists(path) ? JsonSerializer.Deserialize<SiteMeta>(File.ReadAllText(path)) : null;
        }
        catch (Exception e) when (e is IOException or JsonException) { return null; }
    }

    public int Port => _port;

    public void Log(string line)
    {
        _log.Enqueue($"{DateTimeOffset.Now:HH:mm:ss} {line}");
        while (_log.Count > MaxLogLines) _log.TryDequeue(out _);
    }

    record SiteMeta(string FileName, DateTimeOffset UploadedAt);
}

/// <summary>
/// Runs a PostgreSQL server next to the site. It listens on loopback only, so it is
/// reachable from the site but from nowhere outside this container.
/// </summary>
class Postgres(string dataDir, Action<string> log)
{
    public const string Database = "site";
    const string Role = "site";

    readonly int _port = int.Parse(Environment.GetEnvironmentVariable("PG_PORT") ?? "5432");
    readonly string? _bin = Directory.Exists("/usr/lib/postgresql")
        ? Directory.GetDirectories("/usr/lib/postgresql").OrderDescending().Select(d => Path.Combine(d, "bin")).FirstOrDefault()
        : null;
    Process? _server;

    public string State { get; private set; } = "stopped"; // stopped | starting | running | failed | unavailable
    public string? Version => _bin is null ? null : Path.GetFileName(Path.GetDirectoryName(_bin));
    public string ConnectionString => $"Host=127.0.0.1;Port={_port};Database={Database};Username={Role}";

    public async Task StartAsync()
    {
        if (_bin is null)
        {
            State = "unavailable";
            log("PostgreSQL is not installed in this image; continuing without a database.");
            return;
        }
        try
        {
            State = "starting";
            var versionFile = Path.Combine(dataDir, "PG_VERSION");
            Directory.CreateDirectory(dataDir);
            // Ownership can change when a backup is restored, and PostgreSQL refuses to start otherwise.
            await RunAsync("chown", ["-R", "postgres:postgres", dataDir]);
            await RunAsync("chmod", ["700", dataDir]);

            if (!File.Exists(versionFile))
            {
                log("Creating a new PostgreSQL database cluster.");
                await RunAsync(Tool("initdb"),
                    ["-D", dataDir, "-E", "UTF8", "--locale=C.UTF-8", "--auth-local=trust", "--auth-host=trust"],
                    asPostgres: true);
            }
            else if (File.ReadAllText(versionFile).Trim() != Version)
            {
                throw new SiteException(
                    $"The stored database was created by PostgreSQL {File.ReadAllText(versionFile).Trim()}, " +
                    $"but this image ships PostgreSQL {Version}. It needs a dump and restore to move across.");
            }

            var psi = AsPostgres(Tool("postgres"),
                ["-D", dataDir, "-c", "listen_addresses=127.0.0.1", "-c", $"port={_port}"]);
            psi.RedirectStandardOutput = psi.RedirectStandardError = true;
            _server = new Process { StartInfo = psi };
            _server.OutputDataReceived += (_, e) => { if (e.Data is not null) log("[postgres] " + e.Data); };
            _server.ErrorDataReceived += (_, e) => { if (e.Data is not null) log("[postgres] " + e.Data); };
            _server.Start();
            _server.BeginOutputReadLine();
            _server.BeginErrorReadLine();

            var ready = false;
            for (var i = 0; i < 120 && !ready && !_server.HasExited; i++)
            {
                ready = await TryRunAsync(Tool("pg_isready"), ["-q", "-h", "127.0.0.1", "-p", _port.ToString(), "-U", "postgres"]);
                if (!ready) await Task.Delay(500);
            }
            if (!ready) throw new SiteException("PostgreSQL did not become ready.");

            // Idempotent: only creates the role and database the first time.
            if (await QueryAsync($"SELECT 1 FROM pg_roles WHERE rolname = '{Role}'") != "1")
                await QueryAsync($"CREATE ROLE {Role} LOGIN");
            if (await QueryAsync($"SELECT 1 FROM pg_database WHERE datname = '{Database}'") != "1")
                await QueryAsync($"CREATE DATABASE {Database} OWNER {Role}");

            State = "running";
            log($"PostgreSQL {Version} is running; database \"{Database}\" is ready.");
        }
        catch (Exception e) when (e is SiteException or IOException or System.ComponentModel.Win32Exception)
        {
            State = "failed";
            log("PostgreSQL could not be started: " + e.Message);
        }
    }

    public async Task StopAsync()
    {
        if (_server is null) return;
        try
        {
            // A "fast" shutdown rolls back open transactions and writes a clean checkpoint.
            await TryRunAsync(Tool("pg_ctl"), ["stop", "-D", dataDir, "-m", "fast", "-w", "-t", "20"], asPostgres: true);
            if (!_server.HasExited) _server.Kill(entireProcessTree: true);
        }
        catch (InvalidOperationException) { }
        _server.Dispose();
        _server = null;
        State = "stopped";
    }

    string[] SiteLogin => ["-h", "127.0.0.1", "-p", _port.ToString(), "-U", Role];

    public async Task DumpAsync(string path)
    {
        if (State != "running") throw new SiteException("The database is not running.");
        // No owner or privilege statements, so the dump restores under any role name.
        await RunAsync(Tool("pg_dump"), [.. SiteLogin, "--no-owner", "--no-privileges", "-f", path, Database]);
    }

    /// <summary>Replaces the database with a plain-SQL dump. The current contents are saved first and put back if the dump fails to load.</summary>
    public async Task ImportAsync(string sqlPath)
    {
        if (State != "running") throw new SiteException("The database is not running.");

        var backups = Path.Combine(Path.GetDirectoryName(dataDir)!, "db-backups");
        Directory.CreateDirectory(backups);
        var safety = Path.Combine(backups, $"before-import-{DateTime.Now:yyyyMMdd-HHmmss}.sql");
        await DumpAsync(safety);
        foreach (var old in Directory.GetFiles(backups, "before-import-*.sql").OrderDescending().Skip(3)) File.Delete(old);

        async Task LoadAsync(string path)
        {
            await QueryAsync($"DROP DATABASE IF EXISTS {Database} WITH (FORCE)");
            await QueryAsync($"CREATE DATABASE {Database} OWNER {Role}");
            // One transaction: a dump that fails halfway leaves nothing behind.
            await RunAsync(Tool("psql"), [.. SiteLogin, "-d", Database, "-q", "-v", "ON_ERROR_STOP=1", "--single-transaction", "-f", path]);
        }

        try { await LoadAsync(sqlPath); }
        catch (SiteException e)
        {
            log("The dump could not be loaded; putting the previous database back.");
            await LoadAsync(safety);
            throw new SiteException("The dump could not be loaded, so the database was left as it was. " + e.Message);
        }
        log($"The previous database was saved as {Path.GetFileName(safety)} in the app's db-backups folder.");
    }

    string Tool(string name) => Path.Combine(_bin!, name);

    async Task<string> QueryAsync(string sql) =>
        (await RunAsync(Tool("psql"),
            ["-h", "127.0.0.1", "-p", _port.ToString(), "-U", "postgres", "-d", "postgres", "-v", "ON_ERROR_STOP=1", "-tAc", sql])).Trim();

    static ProcessStartInfo AsPostgres(string file, string[] args)
    {
        // PostgreSQL refuses to run as root, so drop to the postgres user.
        var psi = new ProcessStartInfo("runuser") { UseShellExecute = false };
        foreach (var a in (string[])["-u", "postgres", "--", file, .. args]) psi.ArgumentList.Add(a);
        return psi;
    }

    async Task<bool> TryRunAsync(string file, string[] args, bool asPostgres = false)
    {
        try { await RunAsync(file, args, asPostgres); return true; }
        catch (SiteException) { return false; }
    }

    static async Task<string> RunAsync(string file, string[] args, bool asPostgres = false)
    {
        ProcessStartInfo psi;
        if (asPostgres) psi = AsPostgres(file, args);
        else
        {
            psi = new ProcessStartInfo(file) { UseShellExecute = false };
            foreach (var a in args) psi.ArgumentList.Add(a);
        }
        psi.RedirectStandardOutput = psi.RedirectStandardError = true;
        using var p = Process.Start(psi)!;
        var stdout = p.StandardOutput.ReadToEndAsync();
        var stderr = p.StandardError.ReadToEndAsync();
        await p.WaitForExitAsync();
        if (p.ExitCode != 0)
        {
            var lines = (await stderr).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            var first = lines.FirstOrDefault(l => l.Contains("ERROR") || l.Contains("error")) ?? lines.FirstOrDefault() ?? "no details";
            throw new SiteException($"{Path.GetFileName(file)} failed: {first}");
        }
        return await stdout;
    }
}

/// <summary>
/// Publishes the site through a Cloudflare Tunnel that this app creates and runs itself:
/// authorize once in the browser, pick a hostname, and the tunnel and DNS record are made.
/// </summary>
class Cloudflare(SiteRunner site) : IHostedService
{
    static readonly Regex HostnamePattern =
        new(@"^(?=.{4,253}$)([a-z0-9]([a-z0-9-]{0,61}[a-z0-9])?\.)+[a-z]{2,63}$", RegexOptions.Compiled);
    static readonly Regex LoginUrlPattern = new(@"https://dash\.cloudflare\.com/\S+", RegexOptions.Compiled);

    // cloudflared keeps its account certificate and tunnel credentials under $HOME/.cloudflared.
    readonly string _home = Path.Combine(Environment.GetEnvironmentVariable("DATA_ROOT") ?? "/data", "cloudflare");
    readonly string? _exe = new[] { "/usr/local/bin/cloudflared", "/usr/bin/cloudflared" }.FirstOrDefault(File.Exists);
    readonly SemaphoreSlim _gate = new(1, 1);

    Process? _login;
    string? _loginUrl;
    Process? _tunnel;
    Settings? _settings;
    bool _shuttingDown;

    string CredentialsDir => Path.Combine(_home, ".cloudflared");
    string CertPath => Path.Combine(CredentialsDir, "cert.pem");
    string SettingsPath => Path.Combine(_home, "settings.json");
    string ConfigPath => Path.Combine(_home, "config.yml");
    bool LoginRunning => _login is { HasExited: false };
    bool TunnelRunning => _tunnel is { HasExited: false };

    public async Task StartAsync(CancellationToken ct)
    {
        if (_exe is null) return;
        Directory.CreateDirectory(_home);
        await _gate.WaitAsync(ct);
        try
        {
            if (File.Exists(SettingsPath))
                _settings = JsonSerializer.Deserialize<Settings>(File.ReadAllText(SettingsPath));
            if (File.Exists(CertPath) && Hosts.Length > 0) StartTunnel();
        }
        catch (JsonException) { site.Log("[cloudflare] The saved tunnel settings are unreadable; set the hostname again."); }
        finally { _gate.Release(); }
    }

    public async Task StopAsync(CancellationToken ct)
    {
        _shuttingDown = true;
        await _gate.WaitAsync(ct);
        try
        {
            Kill(ref _login);
            Kill(ref _tunnel);
        }
        finally { _gate.Release(); }
    }

    public object Status()
    {
        var connected = File.Exists(CertPath);
        var state = _exe is null ? "unavailable"
            : !connected ? (LoginRunning ? "awaiting_login" : "not_connected")
            : Hosts.Length == 0 ? "connected"
            : TunnelRunning ? "running" : "stopped";
        return new
        {
            state,
            loginUrl = state == "awaiting_login" ? _loginUrl : null,
            hostnames = Hosts,
            tunnelName = _settings?.TunnelName,
        };
    }

    /// <summary>Starts the browser authorization and makes its URL available in Status().</summary>
    public async Task BeginLoginAsync()
    {
        RequireInstalled();
        await _gate.WaitAsync();
        try
        {
            if (File.Exists(CertPath)) throw new SiteException("Already connected to Cloudflare.");
            if (LoginRunning && _loginUrl is not null) return;
            Kill(ref _login);

            var url = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            var proc = new Process { StartInfo = Command(["tunnel", "login"]), EnableRaisingEvents = true };
            void OnLine(string? line)
            {
                if (line is null) return;
                // The URL carries a one-time token, so it is shown in the panel but kept out of the log.
                var match = LoginUrlPattern.Match(line);
                if (match.Success) url.TrySetResult(match.Value);
                else if (line.Trim().Length > 0) site.Log("[cloudflared] " + line.Trim());
            }
            proc.OutputDataReceived += (_, e) => OnLine(e.Data);
            proc.ErrorDataReceived += (_, e) => OnLine(e.Data);
            proc.Exited += (_, _) =>
            {
                url.TrySetException(new SiteException("cloudflared exited before giving a login link. See the log."));
                site.Log(File.Exists(CertPath)
                    ? "[cloudflare] Connected to your Cloudflare account."
                    : "[cloudflare] The Cloudflare login ended without being authorized.");
            };
            proc.Start();
            proc.BeginOutputReadLine();
            proc.BeginErrorReadLine();
            _login = proc;

            var done = await Task.WhenAny(url.Task, Task.Delay(TimeSpan.FromSeconds(30)));
            if (done != url.Task)
            {
                Kill(ref _login);
                throw new SiteException("cloudflared did not give a login link. See the log.");
            }
            _loginUrl = await url.Task;
        }
        finally { _gate.Release(); }
    }

    /// <summary>Creates the tunnel on first use, points one more hostname at it and (re)starts it.</summary>
    public async Task AddHostnameAsync(string hostname, bool overwriteDns)
    {
        RequireInstalled();
        hostname = hostname.Trim().TrimEnd('.').ToLowerInvariant();
        if (!HostnamePattern.IsMatch(hostname))
            throw new SiteException("Enter a hostname such as site.example.com (no https://, no path).");

        await _gate.WaitAsync();
        try
        {
            if (!File.Exists(CertPath)) throw new SiteException("Connect to Cloudflare first.");

            if (_settings is null)
            {
                var name = "site-host-" + Guid.NewGuid().ToString("N")[..6];
                var created = await RunAsync(["tunnel", "create", "-o", "json", name]);
                var id = JsonDocument.Parse(created).RootElement.GetProperty("id").GetString()
                    ?? throw new SiteException("cloudflared did not return a tunnel id.");
                Save(new Settings(id, name, null));
                site.Log($"[cloudflare] Created tunnel {name}.");
            }

            // Without the overwrite flag cloudflared refuses to replace a record that already
            // exists, which protects hostnames that are in use for something else.
            string[] route = overwriteDns
                ? ["tunnel", "route", "dns", "--overwrite-dns", _settings!.TunnelId, hostname]
                : ["tunnel", "route", "dns", _settings!.TunnelId, hostname];
            await RunAsync(route);

            Save(_settings with { Hostname = null, Hostnames = [.. Hosts.Where(h => h != hostname), hostname] });
            site.Log($"[cloudflare] {hostname} now points at this site.");
            Kill(ref _tunnel);
            StartTunnel();
        }
        catch (JsonException)
        {
            throw new SiteException("cloudflared returned an unexpected answer when creating the tunnel.");
        }
        finally { _gate.Release(); }
    }

    /// <summary>Stops serving a hostname. Its DNS record is left for the user to remove.</summary>
    public async Task RemoveHostnameAsync(string hostname)
    {
        RequireInstalled();
        hostname = hostname.Trim().ToLowerInvariant();
        await _gate.WaitAsync();
        try
        {
            if (_settings is null || !Hosts.Contains(hostname)) throw new SiteException("That address is not set up here.");
            Save(_settings with { Hostname = null, Hostnames = [.. Hosts.Where(h => h != hostname)] });
            site.Log($"[cloudflare] {hostname} removed. Its DNS record is left in place; remove it in the Cloudflare dashboard.");
            Kill(ref _tunnel);
            if (Hosts.Length > 0) StartTunnel();
        }
        finally { _gate.Release(); }
    }

    /// <summary>Stops and deletes the tunnel and forgets the Cloudflare account.</summary>
    public async Task DisconnectAsync()
    {
        RequireInstalled();
        await _gate.WaitAsync();
        try
        {
            Kill(ref _login);
            Kill(ref _tunnel);
            if (_settings is not null && File.Exists(CertPath))
            {
                try { await RunAsync(["tunnel", "delete", "-f", _settings.TunnelId]); }
                catch (SiteException e) { site.Log("[cloudflare] Could not delete the tunnel at Cloudflare: " + e.Message); }
            }
            var hadHostname = Hosts.Length > 0 ? string.Join(", ", Hosts) : null;
            _settings = null;
            _loginUrl = null;
            if (Directory.Exists(_home)) Directory.Delete(_home, true);
            Directory.CreateDirectory(_home);
            site.Log(hadHostname is null
                ? "[cloudflare] Disconnected."
                : $"[cloudflare] Disconnected. The DNS record for {hadHostname} is left in place; remove it in the Cloudflare dashboard.");
        }
        finally { _gate.Release(); }
    }

    // ---- helpers (callers hold _gate) ----

    void StartTunnel()
    {
        var s = _settings!;
        File.WriteAllText(ConfigPath,
            $"""
            tunnel: {s.TunnelId}
            credentials-file: {Path.Combine(CredentialsDir, s.TunnelId + ".json")}
            ingress:
            {string.Join("\n", Hosts.Select(h => $"  - hostname: {h}\n    service: http://127.0.0.1:{site.Port}"))}
              - service: http_status:404

            """);

        var proc = new Process
        {
            StartInfo = Command(["tunnel", "--no-autoupdate", "--loglevel", "warn", "--config", ConfigPath, "run"]),
            EnableRaisingEvents = true,
        };
        proc.OutputDataReceived += (_, e) => { if (!string.IsNullOrWhiteSpace(e.Data)) site.Log("[cloudflared] " + e.Data); };
        proc.ErrorDataReceived += (_, e) => { if (!string.IsNullOrWhiteSpace(e.Data)) site.Log("[cloudflared] " + e.Data); };
        proc.Exited += (_, _) => _ = RestartLaterAsync(proc);
        proc.Start();
        proc.BeginOutputReadLine();
        proc.BeginErrorReadLine();
        _tunnel = proc;
        site.Log($"[cloudflare] Tunnel started for {string.Join(", ", Hosts)}");
    }

    async Task RestartLaterAsync(Process exited)
    {
        await Task.Delay(TimeSpan.FromSeconds(10));
        await _gate.WaitAsync();
        try
        {
            // Stopped on purpose, or already replaced.
            if (_shuttingDown || !ReferenceEquals(exited, _tunnel) || Hosts.Length == 0) return;
            site.Log("[cloudflare] The tunnel stopped; starting it again.");
            StartTunnel();
        }
        finally { _gate.Release(); }
    }

    void Save(Settings settings)
    {
        _settings = settings;
        File.WriteAllText(SettingsPath, JsonSerializer.Serialize(settings));
    }

    void RequireInstalled()
    {
        if (_exe is null) throw new SiteException("cloudflared is not installed in this image.");
    }

    static void Kill(ref Process? proc)
    {
        var p = proc;
        proc = null;
        if (p is null) return;
        try
        {
            if (!p.HasExited) { p.Kill(entireProcessTree: true); p.WaitForExit(5000); }
        }
        catch (InvalidOperationException) { }
        p.Dispose();
    }

    ProcessStartInfo Command(string[] args)
    {
        var psi = new ProcessStartInfo(_exe!)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        psi.Environment["HOME"] = _home;
        return psi;
    }

    async Task<string> RunAsync(string[] args)
    {
        using var p = Process.Start(Command(args))!;
        var stdout = p.StandardOutput.ReadToEndAsync();
        var stderr = p.StandardError.ReadToEndAsync();
        await p.WaitForExitAsync();
        if (p.ExitCode != 0)
        {
            var lines = (await stderr).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            throw new SiteException(lines.LastOrDefault() ?? $"cloudflared exited with code {p.ExitCode}.");
        }
        return await stdout;
    }

    // Hostname is the single address saved by version 1.1; newer versions use Hostnames.
    record Settings(string TunnelId, string TunnelName, string? Hostname = null, string[]? Hostnames = null);

    string[] Hosts => _settings?.Hostnames ?? (_settings?.Hostname is { } single ? [single] : []);
}
