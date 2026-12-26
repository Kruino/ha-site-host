using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;

/// <summary>Brings the parts together: starts them in the right order and carries out what the panel asks for.</summary>
partial class SiteHost : IHostedService
{
    readonly string _root = Environment.GetEnvironmentVariable("DATA_ROOT") ?? "/data";
    readonly ConcurrentDictionary<string, SiteRunner> _runners = new();
    readonly SemaphoreSlim _databases = new(1, 1); // one change to the databases at a time
    readonly RouterProcess _router;
    readonly DataBrowser _browser;

    string? _problem;
    bool _opened, _stopping;
    (DateTimeOffset At, Dictionary<string, long> Sizes) _sizes;

    public SystemLog Log { get; } = new();
    public Store Store { get; }
    public Postgres Postgres { get; }
    public Cloudflare Cloudflare { get; }
    public DataBrowser Browser => _browser;

    public SiteHost()
    {
        Store = new Store(_root, Log);
        Postgres = new Postgres(_root, Log);
        Cloudflare = new Cloudflare(_root, Log);
        _browser = new DataBrowser(Postgres);
        _router = new RouterProcess(Log);
    }

    // ---- starting and stopping ----

    /// <summary>Does the work in the background, so the panel answers at once and shows how far it is.</summary>
    public Task StartAsync(CancellationToken ct) { _ = OpenAsync(); return Task.CompletedTask; }

    async Task OpenAsync()
    {
        try
        {
            var temp = Path.Combine(_root, "tmp");
            Folders.Remove(temp);
            Folders.Private(temp);
            // Every site runs as its own user and has to get to its own folders.
            File.SetUnixFileMode(_root, File.GetUnixFileMode(_root) | UnixFileMode.OtherExecute);
            foreach (var secret in (string[])["db-backups", "cloudflare"]) Folders.Private(Path.Combine(_root, secret));
            var settings = Path.Combine(_root, "settings.json");
            if (File.Exists(settings)) File.SetUnixFileMode(settings, UnixFileMode.UserRead | UnixFileMode.UserWrite);

            Store.Load();
            foreach (var site in Store.Now.Sites) AddRunner(site.Id);
            Log.Hide(Store.Now.Databases.Select(d => d.Password));
            // From here on visitors get "back in a moment" instead of nothing.
            _router.Start();
            PushRoutes();

            // Databases come up first, so sites can connect as soon as they start.
            await Postgres.StartAsync();
            if (Postgres.State == "running")
            {
                await _databases.WaitAsync();
                try
                {
                    foreach (var database in Store.Now.Databases)
                    {
                        try { await PrepareAsync(database); }
                        catch (Exception e) when (e is Npgsql.NpgsqlException or SiteException) { Log.Write($"The database \"{database.Name}\" could not be prepared: {e.Message}"); }
                    }
                }
                finally { _databases.Release(); }
            }
            _opened = true;
            await Task.WhenAll(_runners.Values.Select(async r =>
            {
                try { await r.StartAsync(byUser: false); }
                catch (Exception e) { r.Log.Write("It could not be started: " + e.Message); }
            }));
            await Cloudflare.StartAsync();
        }
        catch (Exception e)
        {
            _problem = e is SiteException ? e.Message : "Site Host could not start: " + e.Message;
            Log.Write(_problem);
        }
    }

    async Task PrepareAsync(Database database)
    {
        // A rename that was cut off after the database got its new name.
        if (await Postgres.ActualNameAsync(database) is var actual && actual != database.Name)
            database = Store.UpdateDatabase(database.Id, d => d with { Name = actual });
        await Postgres.EnsureAsync(database);
    }

    public async Task StopAsync(CancellationToken ct)
    {
        _stopping = true;
        await Cloudflare.StopAsync();
        await Task.WhenAll(_runners.Values.Select(r => r.CloseAsync()));
        _router.Stop();
        await Postgres.StopAsync();
    }

    SiteRunner AddRunner(string id) => _runners.GetOrAdd(id, _ => new SiteRunner(id, Store, Postgres, Log, PushRoutes));

    public SiteRunner Runner(string id) =>
        _runners.TryGetValue(id, out var runner) ? runner : throw new SiteException(Store.Loaded ? "That site no longer exists." : "Site Host is still starting. Try again in a moment.");

    /// <summary>Tells the router who answers what. Called whenever a site or an address changes.</summary>
    void PushRoutes()
    {
        if (!Store.Loaded || _stopping) return;
        _router.Send([.. Store.Now.Sites.SelectMany(site => site.Addresses.Select(a =>
        {
            var state = _runners.TryGetValue(site.Id, out var r) ? r.State : "stopped";
            var release = site.Current;
            var kind = release is null || state is not "running" ? "off" : release.Kind == Release.Static ? "files" : "app";
            return new Route(a.Host, a.Path, kind, state, site.Port, site.Uid,
                kind == "files" ? Store.Full(release!.Dir) : null, release?.Facts.BuiltFor, release?.Facts.Builder is not null, site.ShowsPageForUnknown);
        }))]);
    }

    // ---- what the panel shows ----

    public object Overview()
    {
        var disk = new DriveInfo(_root);
        if (!Store.Loaded)
            return new { problem = _problem, starting = _problem is null, sites = Array.Empty<object>(), databases = Array.Empty<object>() };
        var now = Store.Now;
        RefreshSizes();
        return new
        {
            problem = _problem,
            starting = !_opened && _problem is null,
            sites = now.Sites.Select(s =>
            {
                var runner = _runners.GetValueOrDefault(s.Id);
                return new
                {
                    id = s.Id, name = s.Name, state = runner?.State ?? "stopped", startedAt = runner?.StartedAt,
                    memory = s.Current?.Kind == Release.DotNet && runner?.State == "running" ? Proc.MemoryOf(s.Uid) : 0,
                    current = Describe(s.Current), previous = Describe(s.Previous),
                    fallback = s.Fallback, showsPage = s.ShowsPageForUnknown,
                    addresses = s.Addresses.Select(a => new
                    {
                        host = a.Host, path = a.Path, isPublic = Cloudflare.IsPublic(a.Host),
                        sharesWith = Addresses.Neighbour(now, a, s.Id)?.Name,
                        notes = new[] { Addresses.Misfit(s.Current, a), Addresses.Clash(now, a, s.Id), Addresses.CertificateNote(now, a) }.OfType<string>(),
                    }),
                    databases = s.Databases.Select(l => new { name = l.Name, id = l.DatabaseId }),
                    settings = runner?.SettingNames() ?? [],
                };
            }),
            databases = now.Databases.Select(d => new
            {
                id = d.Id, name = d.Name, size = _sizes.Sizes?.GetValueOrDefault(d.Name),
                usedBy = now.UsersOf(d.Id).Select(s => s.Id), copies = Copies(d),
            }),
            postgres = new { state = Postgres.State, version = Postgres.Version },
            cloudflare = Cloudflare.Status(),
            free = disk.AvailableFreeSpace, size = disk.TotalSize,
        };

        static object? Describe(Release? r) => r is null ? null
            : new { kind = r.Kind, fileName = r.FileName, uploadedAt = r.UploadedAt, builder = r.Facts.Builder, entry = r.Entry };
    }

    void RefreshSizes()
    {
        if (DateTimeOffset.UtcNow - _sizes.At < TimeSpan.FromSeconds(20)) return;
        _sizes = (DateTimeOffset.UtcNow, _sizes.Sizes ?? []);
        _ = Task.Run(async () =>
        {
            try { _sizes = (DateTimeOffset.UtcNow, await Postgres.SizesAsync()); }
            catch (Exception e) when (e is Npgsql.NpgsqlException or IOException) { } // shown again on the next round
        });
    }

    // ---- sites ----

    public async Task<object> AddSiteAsync(NewSite request)
    {
        var name = CheckSiteName(request.Name, null);
        var address = request.Host is null ? null : Addresses.Parse(request.Host, request.Path);
        if (address is not null) await ClaimAsync(address, request.Force, request.OverwriteDns, null);

        string? databaseId = request.Database;
        if (databaseId == "new") databaseId = await AddDatabaseAsync(FreeDatabaseName(name));
        else if (!string.IsNullOrEmpty(databaseId)) Store.Now.Database(databaseId);

        string id = "";
        Store.Update(r =>
        {
            // Again, because two requests can be under way at once.
            if (address is not null && Addresses.Holder(r, address) is { } holder) throw new SiteException($"{address} already belongs to {holder.Name}.");
            id = $"s{r.NextNumber}";
            // The first site is also what the machine itself shows on port 8080.
            var anyHost = new Address(Address.AnyHost, "");
            Address[] addresses = address is null ? [] : [address];
            if (r.Sites.Length == 0 && address != anyHost && address?.Path is null or "") addresses = [.. addresses, anyHost];
            var site = new Site(id, name, r.NextNumber, $"apps/{id}/data", $"apps/{id}/settings.json", Enabled: true, Fallback: "auto",
                null, null, addresses, string.IsNullOrEmpty(databaseId) ? [] : [new DatabaseLink("Default", databaseId)]);
            return r with { NextNumber = r.NextNumber + 1, Sites = [.. r.Sites, site] };
        });
        await AddRunner(id).StartAsync(byUser: false);
        Log.Write($"Added the site \"{name}\"{(address is null ? "" : $" at {address}")}.");
        return new { id };
    }

    public void RenameSite(string id, string? name)
    {
        name = CheckSiteName(name, id);
        Store.UpdateSite(id, s => s with { Name = name });
    }

    string CheckSiteName(string? name, string? id)
    {
        name = (name ?? "").Trim();
        if (name.Length is 0 or > 60 || name.Any(char.IsControl)) throw new SiteException("Give the site a name of at most 60 characters.");
        if (Store.Now.Sites.Any(s => s.Id != id && s.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
            throw new SiteException($"There already is a site called {name}.");
        return name;
    }

    public async Task RemoveSiteAsync(string id, string? confirm)
    {
        var site = Store.Now.Site(id);
        if (confirm?.Trim() != site.Name) throw new SiteException($"Type the name of the site ({site.Name}) to remove it.");
        Store.Update(r => r with { Sites = [.. r.Sites.Where(s => s.Id != id)] });
        PushRoutes();
        if (_runners.TryRemove(id, out var runner)) await runner.RemoveAsync(site);
        foreach (var host in site.Addresses.Select(a => a.Host).Distinct()) await UnpublishUnusedAsync(host);
        Log.Write($"Removed the site \"{site.Name}\".");
    }

    public void SetFallback(string id, string? fallback)
    {
        if (fallback is not ("auto" or "page" or "missing")) throw new SiteException("Choose what to show for unknown addresses.");
        Store.UpdateSite(id, s => s with { Fallback = fallback });
        PushRoutes();
    }

    // ---- addresses ----

    /// <summary>What the panel shows while an address is being typed.</summary>
    public object CheckAddress(string? host, string? path, string? siteId)
    {
        try
        {
            var now = Store.Now;
            var address = Addresses.Parse(host, path);
            var holder = Addresses.Holder(now, address);
            return new
            {
                address = address.ToString(),
                error = holder is null ? null : holder.Id == siteId ? "This site already has this address." : $"{address} already belongs to {holder.Name}.",
                clash = Addresses.Clash(now, address, siteId),
                sharesWith = Addresses.Neighbour(now, address, siteId)?.Name,
                note = Addresses.CertificateNote(now, address),
                misfit = siteId is null ? null : Addresses.Misfit(now.Site(siteId).Current, address),
            };
        }
        catch (SiteException e) { return new { error = e.Message }; }
    }

    async Task ClaimAsync(Address address, bool force, bool overwriteDns, string? siteId)
    {
        if (Addresses.Holder(Store.Now, address) is { } holder) throw new SiteException($"{address} already belongs to {holder.Name}.");
        if (!force && Addresses.Clash(Store.Now, address, siteId) is { } clash) throw new SiteException(clash, "clash");
        if (address.Host != Address.AnyHost && Cloudflare.Connected && !Cloudflare.IsPublic(address.Host))
            await Cloudflare.PublishAsync(address.Host, overwriteDns);
    }

    public async Task AddAddressAsync(string id, AddressRequest request)
    {
        var address = Addresses.Parse(request.Host, request.Path);
        await ClaimAsync(address, request.Force, request.OverwriteDns, id);
        Store.Update(r =>
        {
            if (Addresses.Holder(r, address) is { } holder) throw new SiteException($"{address} already belongs to {holder.Name}.");
            return r with { Sites = [.. r.Sites.Select(s => s.Id == id ? s with { Addresses = [.. s.Addresses, address] } : s)] };
        });
        Log.Write($"{address} now shows \"{Store.Now.Site(id).Name}\".");
        await AddressesChangedAsync(id);
    }

    public async Task RemoveAddressAsync(string id, AddressRequest request)
    {
        // Not parsed: what is stored is what counts.
        var address = new Address(request.Host ?? "", request.Path ?? "");
        if (!Store.Now.Site(id).Addresses.Contains(address)) throw new SiteException("This site does not have that address.");
        Store.UpdateSite(id, s => s with { Addresses = [.. s.Addresses.Where(a => a != address)] });
        Log.Write($"{address} no longer shows \"{Store.Now.Site(id).Name}\".");
        await UnpublishUnusedAsync(address.Host);
        await AddressesChangedAsync(id);
    }

    async Task AddressesChangedAsync(string id)
    {
        PushRoutes();
        // An app learns when it starts whether it lives in a folder.
        if (Runner(id).NeedsRestartForPath) await Runner(id).RestartAsync("Its address changed; restarting");
    }

    public Task PublishAsync(string? host, bool overwriteDns)
    {
        if (!Store.Now.Sites.Any(s => s.Addresses.Any(a => a.Host == host))) throw new SiteException("No site uses that address.");
        return Cloudflare.PublishAsync(host!, overwriteDns);
    }

    async Task UnpublishUnusedAsync(string host)
    {
        if (!Store.Now.Sites.Any(s => s.Addresses.Any(a => a.Host == host))) await Cloudflare.UnpublishAsync(host);
    }

    // ---- databases ----

    public async Task SetDatabasesAsync(string id, DatabaseLink[]? links)
    {
        links ??= [];
        foreach (var link in links)
        {
            if (!LinkName().IsMatch(link.Name ?? "")) throw new SiteException("The name of a connection holds letters, digits and underscores, such as Default.");
            Store.Now.Database(link.DatabaseId);
        }
        if (links.DistinctBy(l => l.Name.ToLowerInvariant()).Count() != links.Length) throw new SiteException("Every connection needs a name of its own.");
        Store.UpdateSite(id, s => s with { Databases = links });
        if (Store.Now.Site(id).Current?.Kind == Release.DotNet) await Runner(id).RestartAsync("Its databases changed; restarting");
    }

    string FreeDatabaseName(string wish)
    {
        var name = NotInName().Replace(wish.ToLowerInvariant(), "_").Trim('_');
        if (name.Length == 0 || !char.IsAsciiLetter(name[0])) name = "db_" + name;
        name = name[..Math.Min(name.Length, 36)].TrimEnd('_');
        try { Postgres.CheckName(name); } catch (SiteException) { name = "db_" + name.Replace("pg_", "").Replace("sh_", ""); }
        var free = name;
        for (var i = 2; Store.Now.Databases.Any(d => d.Name == free); i++) free = $"{name}_{i}";
        return free;
    }

    public async Task<string> AddDatabaseAsync(string? name)
    {
        name = Postgres.CheckName(name);
        var id = "d" + Guid.NewGuid().ToString("N")[..8];
        await _databases.WaitAsync();
        try
        {
            if (Postgres.State != "running") throw new SiteException("PostgreSQL is not running. See the system log.");
            if (Store.Now.Databases.Any(d => d.Name == name) || await Postgres.ExistsAsync(name)) throw new SiteException($"There already is a database called {name}.");
            var database = new Database(id, name, "u_" + id, Postgres.NewPassword(), 50);
            // In the registry first: when this is cut off, the next start makes the database after all.
            Store.Update(r => r with { Databases = [.. r.Databases, database] });
            Log.Hide(Store.Now.Databases.Select(d => d.Password));
            try { await Postgres.EnsureAsync(database); }
            catch
            {
                Store.Update(r => r with { Databases = [.. r.Databases.Where(d => d.Id != id)] });
                throw;
            }
            Log.Write($"Added the database \"{name}\".");
            _sizes.At = default;
            return id;
        }
        finally { _databases.Release(); }
    }

    public async Task RenameDatabaseAsync(string id, string? name)
    {
        name = Postgres.CheckName(name);
        await _databases.WaitAsync();
        try
        {
            var database = Store.Now.Database(id);
            if (database.Name == name) return;
            if (Store.Now.Databases.Any(d => d.Name == name) || await Postgres.ExistsAsync(name)) throw new SiteException($"There already is a database called {name}.");
            await QuietAsync(id, async () =>
            {
                await Postgres.RenameAsync(database, name);
                Store.UpdateDatabase(id, d => d with { Name = name });
            });
            Log.Write($"Renamed the database \"{database.Name}\" to \"{name}\".");
            _sizes.At = default;
        }
        finally { _databases.Release(); }
    }

    public async Task RemoveDatabaseAsync(string id, string? confirm)
    {
        await _databases.WaitAsync();
        try
        {
            var database = Store.Now.Database(id);
            if (Store.Now.UsersOf(id) is { Length: > 0 } users)
                throw new SiteException($"{string.Join(" and ", users.Select(u => u.Name))} still uses this database. Choose another one there first.");
            if (confirm?.Trim() != database.Name) throw new SiteException($"Type the name of the database ({database.Name}) to delete it.");
            await Postgres.DropAsync(database);
            Store.Update(r => r with { Databases = [.. r.Databases.Where(d => d.Id != id)] });
            foreach (var copy in CopyFiles(database)) File.Delete(copy);
            if (id != Upgrade.MainId) Folders.Remove(CopiesFolder(database));
            Log.Write($"Deleted the database \"{database.Name}\".");
        }
        finally { _databases.Release(); }
    }

    /// <summary>Runs work while every site that uses a database is stopped, and starts them again after it.</summary>
    Task QuietAsync(string databaseId, Func<Task> work) =>
        Store.Now.UsersOf(databaseId).Aggregate(work, (inner, site) => () => Runner(site.Id).PausedAsync(inner))();

    public async Task<string> ExportAsync(string id)
    {
        var path = Path.Combine(_root, "tmp", $"export-{Guid.NewGuid():N}.sql");
        try { await Postgres.DumpAsync(Store.Now.Database(id), path); return path; }
        catch { File.Delete(path); throw; }
    }

    /// <summary>Replaces everything in a database with a plain SQL dump, and keeps what was there.</summary>
    public async Task ImportAsync(string id, Stream sql)
    {
        var upload = Path.Combine(_root, "tmp", $"import-{Guid.NewGuid():N}.sql");
        await _databases.WaitAsync();
        try
        {
            await using (var file = File.Create(upload)) await sql.CopyToAsync(file);
            await LoadAsync(id, upload);
        }
        finally { File.Delete(upload); _databases.Release(); }
    }

    public async Task RestoreCopyAsync(string id, string? name)
    {
        await _databases.WaitAsync();
        try { await LoadAsync(id, CopyFile(id, name)); }
        finally { _databases.Release(); }
    }

    async Task LoadAsync(string id, string path)
    {
        var database = Store.Now.Database(id);
        Folders.Private(CopiesFolder(database));
        var safety = Path.Combine(CopiesFolder(database), $"before-import-{DateTime.Now:yyyyMMdd-HHmmss}.sql");
        Log.Write($"Loading a file into the database \"{database.Name}\".");
        await Postgres.ImportAsync(database, path, safety, work => QuietAsync(id, work));
        foreach (var old in CopyFiles(database).Skip(3)) File.Delete(old);
        Log.Write($"The database \"{database.Name}\" was replaced. What was in it is kept as {Path.GetFileName(safety)}.");
        _sizes.At = default;
    }

    // Version 1 kept the copies of its only database directly in db-backups.
    string CopiesFolder(Database d) => d.Id == Upgrade.MainId ? Path.Combine(_root, "db-backups") : Path.Combine(_root, "db-backups", d.Id);
    IEnumerable<string> CopyFiles(Database d) => Directory.Exists(CopiesFolder(d))
        ? Directory.GetFiles(CopiesFolder(d), "before-import-*.sql").OrderDescending() : [];
    object[] Copies(Database d) => [.. CopyFiles(d).Select(f => new FileInfo(f)).Select(f => new { name = f.Name, size = f.Length, at = f.LastWriteTimeUtc })];

    public string CopyFile(string id, string? name) =>
        CopyFiles(Store.Now.Database(id)).FirstOrDefault(f => Path.GetFileName(f) == name) ?? throw new SiteException("That copy no longer exists.");

    [GeneratedRegex("^[A-Za-z][A-Za-z0-9_]{0,39}$")] private static partial Regex LinkName();
    [GeneratedRegex("[^a-z0-9]+")] private static partial Regex NotInName();
}

/// <summary>Runs the router as a separate process and tells it the addresses.</summary>
class RouterProcess(SystemLog log)
{
    readonly Lock _lock = new();
    Process? _proc;
    string _routes = "[]";
    bool _stopping;

    public void Start()
    {
        lock (_lock)
        {
            if (_stopping) return;
            var psi = Proc.Info("dotnet", [Path.Combine(AppContext.BaseDirectory, "Manager.dll"), "router"], Router.Uid.ToString(), oomScore: 100);
            psi.RedirectStandardInput = true;
            psi.Environment["SITE_PORT"] = Router.Port.ToString();
            psi.Environment["DOTNET_TieredPGO"] = "0"; // less memory for a little less speed
            psi.Environment["HOME"] = psi.Environment["TMPDIR"] = "/tmp";
            var proc = new Process { StartInfo = psi, EnableRaisingEvents = true };
            proc.OutputDataReceived += (_, e) => { if (!string.IsNullOrWhiteSpace(e.Data)) log.Write("[router] " + e.Data); };
            proc.ErrorDataReceived += (_, e) => { if (!string.IsNullOrWhiteSpace(e.Data)) log.Write("[router] " + e.Data); };
            proc.Exited += async (_, _) =>
            {
                if (_stopping) return;
                log.Write("The router stopped; starting it again.");
                await Task.Delay(1000);
                Start();
            };
            proc.Start();
            proc.BeginOutputReadLine();
            proc.BeginErrorReadLine();
            _proc = proc;
            Write();
        }
    }

    public void Send(Route[] routes)
    {
        lock (_lock)
        {
            var text = JsonSerializer.Serialize(routes);
            if (text == _routes) return;
            _routes = text;
            Write();
        }
    }

    void Write()
    {
        try
        {
            _proc?.StandardInput.WriteLine(_routes);
            _proc?.StandardInput.Flush();
        }
        catch (Exception e) when (e is IOException or InvalidOperationException) { } // it is being started again and gets them then
    }

    public void Stop()
    {
        lock (_lock)
        {
            _stopping = true;
            try { if (_proc is { HasExited: false }) _proc.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) { }
        }
    }
}
