using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;
using Npgsql;

/// <summary>
/// Keeps one site running: its versions, its process and its settings. Every site has a runner, a
/// lock and a system user of its own, so nothing that happens to one waits for or touches another.
/// </summary>
partial class SiteRunner(string id, Store store, Postgres postgres, SystemLog system, Action changed)
{
    const int MaxQuickCrashes = 5;
    static readonly TimeSpan StartTime = TimeSpan.FromSeconds(60), BackTime = TimeSpan.FromSeconds(15), StopTime = TimeSpan.FromSeconds(5),
        ElsewhereTime = TimeSpan.FromSeconds(8);

    // The host decides these; a setting must not move the site off its port.
    static readonly string[] Reserved =
    [
        "ASPNETCORE_HTTP_PORTS", "ASPNETCORE_HTTPS_PORTS", "ASPNETCORE_URLS", "HTTP_PORTS", "HTTPS_PORTS", "URLS", "DOTNET_URLS",
        "DATA_DIR", "HOME", "TMPDIR", "PATH", "DOTNET_STARTUP_HOOKS", "ASPNETCORE_HOSTINGSTARTUPASSEMBLIES",
    ];

    readonly SemaphoreSlim _gate = new(1, 1);
    readonly string _temp = Path.Combine(Environment.GetEnvironmentVariable("RUN_DIR") ?? "/run/sitehost", "tmp", id);

    Process? _proc;
    int _quickCrashes;
    bool _hooked;
    volatile bool _closing;

    public string Id => id;
    public LineLog Log { get; } = new();
    public string State { get; private set; } = "starting"; // empty | starting | updating | running | stopped | crashed | failed
    public DateTimeOffset? StartedAt { get; private set; }

    Site Site => store.Now.Site(id);
    string OwnFolder => Path.Combine("apps", id);

    void Set(string state) { State = state; changed(); }

    // ---- what the panel can do ----

    public Task StartAsync(bool byUser) => LockedAsync(async () =>
    {
        if (byUser)
        {
            if (Site.Current is null) throw new SiteException("Nothing has been uploaded for this site yet.");
            store.UpdateSite(id, s => s with { Enabled = true });
            if (_proc is not null) return;
        }
        else
        {
            // Version folders that nothing points at are left over from an upload that was interrupted.
            CleanUp();
            // Version 1 left its folders readable for everyone, which now includes the other sites.
            foreach (var release in (Release?[])[Site.Current, Site.Previous])
                if (release is not null && Directory.Exists(store.Full(release.Dir))) Folders.Private(store.Full(release.Dir));
        }
        if (Site.Current is null) Set("empty");
        else if (!Site.Enabled) Set("stopped");
        else
        {
            _quickCrashes = 0;
            await LaunchAsync(Site.Current);
            if (byUser) await WaitUntilListeningAsync(BackTime);
        }
    });

    public Task StopAsync() => LockedAsync(async () =>
    {
        store.UpdateSite(id, s => s with { Enabled = false });
        Log.Write("--- Stopped from the panel ---");
        await EndAsync();
        Set("stopped");
    });

    public Task RestartAsync(string reason = "Restarted from the panel") => LockedAsync(() => AgainAsync(reason));

    async Task AgainAsync(string reason)
    {
        if (Site.Current is null || !Site.Enabled) return;
        Log.Write($"--- {reason} ---");
        await EndAsync();
        _quickCrashes = 0;
        await LaunchAsync(Site.Current);
        await WaitUntilListeningAsync(BackTime);
    }

    /// <summary>Stops the site for as long as something else needs its database to itself.</summary>
    public Task PausedAsync(Func<Task> work) => LockedAsync(async () =>
    {
        var running = _proc is not null;
        if (running) { Log.Write("--- Paused while its database is changed ---"); await EndAsync(); Set("updating"); }
        try { await work(); }
        finally
        {
            if (running) { _quickCrashes = 0; await LaunchAsync(Site.Current!); await WaitUntilListeningAsync(BackTime); }
        }
    });

    /// <summary>Unpacks an upload next to the running version and switches to it only when it works.</summary>
    public Task DeployAsync(Stream upload, string fileName, bool allowOtherKind) => LockedAsync(async () =>
    {
        var releases = store.Full(Path.Combine(OwnFolder, "releases"));
        Folders.PassThrough(store.Full("apps"));
        Folders.PassThrough(store.Full(OwnFolder));
        Folders.PassThrough(releases);
        var unpacked = Path.Combine(releases, "incoming");
        Folders.Remove(unpacked);
        string? dir = null;
        try
        {
            await Package.UnpackAsync(upload, fileName, unpacked);
            var (found, kind, entry) = Package.Inspect(unpacked);
            var before = Site.Current;
            if (before is not null && before.Kind != kind && !allowOtherKind)
                throw new SiteException(kind == Release.Static
                    ? $"This file holds a website of plain files, but {Site.Name} is an ASP.NET app now. Is this the right site?"
                    : $"This file holds an ASP.NET app, but {Site.Name} is a website of plain files now. Is this the right site?", "other-kind");

            var name = Path.Combine(OwnFolder, "releases", DateTime.UtcNow.ToString("yyyyMMdd-HHmmss-fff"));
            dir = store.Full(name);
            Directory.Move(found, dir);
            var release = new Release(name, kind, entry, fileName, DateTimeOffset.UtcNow, Package.Examine(dir, kind, entry));

            Log.Write($"--- New version: {fileName} ---");
            if (before is not null) Set("updating");
            await EndAsync();
            _quickCrashes = 0;
            var began = Log.Last;
            await LaunchAsync(release, "updating");
            if (!await WaitUntilListeningAsync(StartTime))
            {
                var elsewhere = Listeners.All().Where(l => l.Uid == Site.Uid).Select(l => l.Port).ToArray();
                var reason = elsewhere.Length > 0
                    ? $"The app listens on port {elsewhere[0]}, but it was told to use {Site.Port}. Remove a fixed address from the app (UseUrls, app.Run(\"http://…\") or Kestrel in appsettings.json)."
                    : "The app did not start, or did not start listening in time.";
                var tail = Log.Tail(15, began);
                await EndAsync();
                if (before is null) Set("empty");
                else if (Site.Enabled) { Log.Write("--- The new version did not start; the version before it is back ---"); await LaunchAsync(before); await WaitUntilListeningAsync(BackTime); }
                else Set("stopped");
                throw new SiteException($"{reason} It was not kept{(before is null ? "" : ", and the version before it is still in place")}.\n\n{tail}");
            }

            // This one write is the switch. Until it is done, a restart brings the old version back.
            store.UpdateSite(id, s => s with { Current = release, Previous = before ?? s.Previous, Enabled = true });
            dir = null;
            CleanUp();
            changed();
        }
        finally
        {
            Folders.Remove(unpacked);
            if (dir is not null) Folders.Remove(dir);
        }
    });

    public Task RollbackAsync() => LockedAsync(async () =>
    {
        var (current, previous) = (Site.Current, Site.Previous);
        if (previous is null) throw new SiteException("There is no earlier version to go back to.");
        Log.Write("--- Going back to the previous version ---");
        Set("updating");
        await EndAsync();
        _quickCrashes = 0;
        var began = Log.Last;
        await LaunchAsync(previous, "updating");
        if (!await WaitUntilListeningAsync(StartTime))
        {
            var tail = Log.Tail(15, began);
            await EndAsync();
            if (current is null) Set("empty");
            else if (Site.Enabled) { await LaunchAsync(current); await WaitUntilListeningAsync(BackTime); }
            else Set("stopped");
            throw new SiteException($"The earlier version did not start, so the site stays as it was.\n\n{tail}");
        }
        store.UpdateSite(id, s => s with { Current = previous, Previous = current, Enabled = true });
        changed();
    });

    /// <summary>For good. The caller has taken it out of the registry already, so nothing starts it again.</summary>
    public async Task RemoveAsync(Site site)
    {
        _closing = true;
        await _gate.WaitAsync();
        try
        {
            await EndAsync(site);
            foreach (var release in (Release?[])[site.Current, site.Previous])
                if (release is not null) Folders.Remove(store.Full(release.Dir));
            Folders.Remove(store.Full(site.DataDir));
            File.Delete(store.Full(site.SettingsFile));
            Folders.Remove(store.Full(OwnFolder));
            Folders.Remove(_temp);
        }
        finally { _gate.Release(); }
    }

    public async Task CloseAsync()
    {
        _closing = true;
        await _gate.WaitAsync();
        try { await EndAsync(); }
        finally { _gate.Release(); }
    }

    // ---- settings: environment variables handed to the site (secrets, options) ----

    Dictionary<string, string> LoadSettings()
    {
        try
        {
            var path = store.Full(Site.SettingsFile);
            return File.Exists(path)
                ? JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(path)) ?? []
                : [];
        }
        catch (JsonException)
        {
            Log.Write("The saved settings are unreadable and were ignored.");
            return [];
        }
    }

    /// <summary>Only the names: values are write-only and never leave the app.</summary>
    public string[] SettingNames() => [.. LoadSettings().Keys.Order(StringComparer.OrdinalIgnoreCase)];

    /// <summary>Adds or replaces settings from "KEY=value" lines, optionally removes one, then restarts the site.</summary>
    public Task SaveSettingsAsync(string text, string? remove) => LockedAsync(async () =>
    {
        var settings = LoadSettings();
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#')) continue;
            var eq = line.IndexOf('=');
            // The line itself is not repeated: it may well be a secret.
            if (eq <= 0) throw new SiteException("Every line must look like NAME=value. Nothing was saved.");
            // "Jwt:Key" is the appsettings spelling; "Jwt__Key" is the same thing as an environment variable.
            var key = line[..eq].Trim().Replace(":", "__");
            if (!SettingName().IsMatch(key)) throw new SiteException($"\"{key}\" cannot be the name of a setting. Use letters, digits and underscores.");
            if (Reserved.Contains(key, StringComparer.OrdinalIgnoreCase))
                throw new SiteException($"{key} is managed by Site Host and cannot be set.");
            settings[key] = line[(eq + 1)..].Trim();
        }
        if (!string.IsNullOrWhiteSpace(remove)) settings.Remove(remove.Trim());

        var path = store.Full(Site.SettingsFile);
        Folders.PassThrough(Path.GetDirectoryName(path) is { } parent && parent != store.Root ? parent : store.Full("apps"));
        File.Delete(path + ".tmp");
        await using (var file = new FileStream(path + ".tmp", new FileStreamOptions
        {
            Mode = FileMode.CreateNew, Access = FileAccess.Write, UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite,
        }))
        {
            await JsonSerializer.SerializeAsync(file, settings);
            file.Flush(flushToDisk: true);
        }
        File.Move(path + ".tmp", path, overwrite: true);
        if (Site.Current?.Kind == Release.DotNet) await AgainAsync("Settings changed; restarting");
    });

    // ---- the process (callers hold _gate) ----

    async Task LaunchAsync(Release release, string? whileStarting = null)
    {
        StartedAt = DateTimeOffset.UtcNow;
        var dir = store.Full(release.Dir);
        if (release.Kind == Release.Static)
        {
            await Folders.ShareAsync(dir);
            _hooked = false;
            Set("running");
            return;
        }

        var site = Site;
        Set(whileStarting ?? "starting");
        var home = store.Full(Path.Combine(OwnFolder, "home"));
        Folders.PassThrough(store.Full("apps"));
        Folders.PassThrough(store.Full(OwnFolder));
        Folders.PassThrough(Path.GetDirectoryName(_temp)!);
        Folders.Remove(_temp);
        foreach (var own in (string[])[dir, home, _temp, store.Full(site.DataDir)]) await Folders.GiveAsync(own, site.Uid);

        var psi = Proc.Info("dotnet", [Path.Combine(dir, release.Entry!)], site.Uid.ToString(), oomScore: id == Upgrade.MainId ? 300 : 600);
        psi.WorkingDirectory = dir;
        var env = psi.Environment;
        env["ASPNETCORE_HTTP_PORTS"] = site.Port.ToString();
        env["ASPNETCORE_ENVIRONMENT"] = "Production";
        // Lets a site built for an older .NET run on the runtime in this image.
        env["DOTNET_ROLL_FORWARD"] = "Major";
        // Folder that survives new uploads, restarts and app updates.
        env["DATA_DIR"] = store.Full(site.DataDir);
        env["HOME"] = home;
        env["TMPDIR"] = _temp;
        if (_hooked = site.UnderPath)
        {
            env["DOTNET_STARTUP_HOOKS"] = Path.Combine(AppContext.BaseDirectory, "hook", "SiteHost.PathBase.dll");
            env["ASPNETCORE_HOSTINGSTARTUPASSEMBLIES"] = "SiteHost.PathBase";
        }
        var settings = LoadSettings();
        var databases = site.Databases.Select(l => (l.Name, Database: store.Now.Database(l.DatabaseId))).ToArray();
        // Read in the site with builder.Configuration.GetConnectionString("Default").
        if (postgres.State == "running")
            foreach (var (name, database) in databases)
                env["ConnectionStrings__" + name] = postgres.ConnectionString(database);
        // Settings from the panel come last, so they can override the defaults above.
        foreach (var (key, value) in settings)
            if (!Reserved.Contains(key, StringComparer.OrdinalIgnoreCase))
                env[key] = key.StartsWith("ConnectionStrings__", StringComparison.OrdinalIgnoreCase) ? WithPassword(value) : value;
        Log.Hide([.. settings.Values, .. databases.Select(d => d.Database.Password)]);

        var proc = new Process { StartInfo = psi, EnableRaisingEvents = true };
        proc.OutputDataReceived += (_, e) => { if (e.Data is not null) Log.Write(e.Data); };
        proc.ErrorDataReceived += (_, e) => { if (e.Data is not null) Log.Write(e.Data); };
        proc.Exited += (_, _) => _ = OnExitedAsync(proc);
        _proc = proc;
        proc.Start();
        proc.BeginOutputReadLine();
        proc.BeginErrorReadLine();
        Log.Write($"Started {release.Entry} on port {site.Port}.");
        _ = WatchStartAsync(proc);

        // Version 1 let every connection in without a password, so a connection string that was typed
        // in as a setting may lack one.
        string WithPassword(string value)
        {
            try
            {
                var c = new NpgsqlConnectionStringBuilder(value);
                if (c.Password is null or "" && c.Host is "127.0.0.1" or "localhost" && c.Port == postgres.Port
                    && databases.FirstOrDefault(d => d.Database.Role == c.Username).Database is { } own)
                    return value.TrimEnd(';') + ";Password=" + own.Password;
            }
            catch (ArgumentException) { } // not a PostgreSQL one
            return value;
        }
    }

    /// <summary>From "starting" to "running" as soon as the site answers on its port.</summary>
    async Task WatchStartAsync(Process proc)
    {
        try
        {
            while (ReferenceEquals(proc, _proc) && !proc.HasExited)
            {
                if (Listeners.Belongs(Site.Port, Site.Uid))
                {
                    if (State is "starting" or "crashed") Set("running");
                    return;
                }
                await Task.Delay(300);
            }
        }
        catch (Exception e) when (e is InvalidOperationException or SiteException) { } // stopped or removed meanwhile
    }

    async Task EndAsync(Site? site = null)
    {
        var proc = _proc;
        _proc = null;
        if (proc is not null) await Proc.StopAsync(proc, StopTime);
        Proc.KillAllOf((site ?? Site).Uid);
        StartedAt = null;
    }

    async Task OnExitedAsync(Process proc)
    {
        await _gate.WaitAsync();
        try
        {
            // Stopped on purpose, or already replaced by a newer process.
            if (!ReferenceEquals(proc, _proc) || _closing) return;

            var ranFor = DateTimeOffset.UtcNow - (StartedAt ?? DateTimeOffset.UtcNow);
            _quickCrashes = ranFor < TimeSpan.FromMinutes(1) ? _quickCrashes + 1 : 1;
            Log.Write($"The site stopped by itself with code {proc.ExitCode}.");
            _proc = null;
            proc.Dispose();
            Proc.KillAllOf(Site.Uid);

            if (_quickCrashes >= MaxQuickCrashes)
            {
                Set("failed");
                Log.Write("It keeps stopping right after it starts, so it is left off. Upload a fix or press Start.");
                return;
            }
            Set("crashed");
        }
        catch (SiteException) { return; }
        finally { _gate.Release(); }

        await Task.Delay(TimeSpan.FromSeconds(5));

        await _gate.WaitAsync();
        try
        {
            if (State == "crashed" && _proc is null && !_closing && Site.Current is { } release) await LaunchAsync(release);
        }
        catch (Exception e) { Log.Write("It could not be started again: " + e.Message); }
        finally { _gate.Release(); }
    }

    async Task<bool> WaitUntilListeningAsync(TimeSpan timeout)
    {
        var proc = _proc;
        var deadline = DateTimeOffset.UtcNow + timeout;
        while (proc is not null)
        {
            // Listening somewhere else and not here means a fixed port in the app: no use in waiting long.
            if (deadline - DateTimeOffset.UtcNow > ElsewhereTime && Listeners.All().Any(l => l.Uid == Site.Uid && l.Port != Site.Port))
                deadline = DateTimeOffset.UtcNow + ElsewhereTime;
            if (Listeners.Belongs(Site.Port, Site.Uid))
            {
                if (State != "running") Set("running");
                return true;
            }
            if (proc.HasExited || DateTimeOffset.UtcNow > deadline) return false;
            await Task.Delay(200);
        }
        return State == "running"; // plain files are there at once
    }

    // ---- helpers ----

    /// <summary>True when the app was started without knowing it lives in a folder, or the other way around.</summary>
    public bool NeedsRestartForPath => _proc is not null && _hooked != Site.UnderPath;

    void CleanUp()
    {
        var keep = new[] { Site.Current?.Dir, Site.Previous?.Dir };
        List<string> folders = [];
        var own = store.Full(Path.Combine(OwnFolder, "releases"));
        if (Directory.Exists(own)) folders.AddRange(Directory.GetDirectories(own));
        // Where version 1 kept the main site.
        if (id == Upgrade.MainId && Directory.Exists(store.Full("sites"))) folders.AddRange(Directory.GetDirectories(store.Full("sites")));
        foreach (var folder in folders.Where(f => !keep.Contains(Path.GetRelativePath(store.Root, f)))) Folders.Remove(folder);
    }

    async Task LockedAsync(Func<Task> work)
    {
        await _gate.WaitAsync();
        try
        {
            if (_closing) throw new SiteException("This site is being removed or Site Host is shutting down.");
            await work();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            system.Write($"[{id}] {e}");
            throw new SiteException("This did not work: " + e.Message);
        }
        finally { _gate.Release(); }
    }

    [GeneratedRegex("^[A-Za-z_][A-Za-z0-9_]*$")] private static partial Regex SettingName();
}
