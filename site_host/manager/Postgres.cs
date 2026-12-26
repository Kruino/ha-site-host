using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Npgsql;

/// <summary>
/// Runs a PostgreSQL server next to the sites. It listens on loopback only, so nothing outside this
/// container reaches it. Every database has its own role and password; only the host itself is
/// administrator, over a socket that recognises it by its system user.
/// </summary>
partial class Postgres(string root, SystemLog log)
{
    readonly string _data = Path.Combine(root, "postgres");
    readonly string _run = Path.Combine(Environment.GetEnvironmentVariable("RUN_DIR") ?? "/run/sitehost", "postgres");
    readonly int _port = int.Parse(Environment.GetEnvironmentVariable("PG_PORT") ?? "5432");
    readonly string? _bin = Directory.Exists("/usr/lib/postgresql")
        ? Directory.GetDirectories("/usr/lib/postgresql").OrderDescending().Select(d => Path.Combine(d, "bin")).FirstOrDefault()
        : null;
    Process? _server;
    volatile bool _stopping;

    public string State { get; private set; } = "stopped"; // stopped | starting | running | failed | unavailable
    public string? Version => _bin is null ? null : Path.GetFileName(Path.GetDirectoryName(_bin));
    public int Port => _port;

    public static string NewPassword() => Convert.ToHexString(RandomNumberGenerator.GetBytes(24)).ToLowerInvariant();

    public async Task StartAsync()
    {
        if (_bin is null)
        {
            State = "unavailable";
            log.Write("PostgreSQL is not installed in this image; continuing without databases.");
            return;
        }
        try
        {
            State = "starting";
            var versionFile = Path.Combine(_data, "PG_VERSION");
            if (!File.Exists(versionFile))
            {
                log.Write("Creating a new PostgreSQL database cluster.");
                // Made next to its place, so one that is cut off halfway is never taken for a whole one.
                var fresh = _data + ".new";
                Folders.Remove(fresh);
                Directory.CreateDirectory(fresh);
                await Proc.RunAsync("chown", "postgres:postgres", fresh);
                await Proc.RunAsync("chmod", "700", fresh);
                await Proc.RunAsync(AsPostgres("initdb",
                    ["-D", fresh, "-E", "UTF8", "--locale=C.UTF-8", "--auth-local=peer", "--auth-host=scram-sha-256"]));
                if (Directory.Exists(_data)) Directory.Delete(_data); // only when it is empty
                Directory.Move(fresh, _data);
            }
            else if (File.ReadAllText(versionFile).Trim() != Version)
            {
                throw new SiteException(
                    $"The stored databases were created by PostgreSQL {File.ReadAllText(versionFile).Trim()}, " +
                    $"but this image ships PostgreSQL {Version}. They need a dump and restore to move across.");
            }

            // Ownership can change when a backup is restored, and PostgreSQL refuses to start otherwise.
            await Proc.RunAsync("chown", "-R", "postgres:postgres", _data);
            await Proc.RunAsync("chmod", "700", _data);

            // When the power goes just as PostgreSQL makes its lock files, they stay behind empty and it
            // would refuse to start for good. No other server can be running here: this one starts first.
            Folders.Remove(_run);
            var pidFile = new FileInfo(Path.Combine(_data, "postmaster.pid"));
            if (pidFile is { Exists: true, Length: 0 }) pidFile.Delete();

            // Who may log in is decided here and not in the data folder, so clusters from version 1,
            // which trusted every connection, follow the same rules.
            Directory.CreateDirectory(_run);
            await File.WriteAllTextAsync(Path.Combine(_run, "pg_hba.conf"),
                """
                local  all  postgres                peer map=host
                local  all  all                     reject
                host   all  postgres  all           reject
                host   all  all       127.0.0.1/32  scram-sha-256

                """);
            await File.WriteAllTextAsync(Path.Combine(_run, "pg_ident.conf"), "host root postgres\nhost postgres postgres\n");
            await Proc.RunAsync("chown", "-R", "postgres:postgres", _run);
            await Proc.RunAsync("chmod", "700", _run);

            _server = new Process
            {
                StartInfo = AsPostgres("postgres",
                [
                    "-D", _data, "-c", "listen_addresses=127.0.0.1", "-c", $"port={_port}",
                    "-c", $"unix_socket_directories={_run}", "-c", $"hba_file={_run}/pg_hba.conf", "-c", $"ident_file={_run}/pg_ident.conf",
                    // Room for several sites with a connection pool each.
                    "-c", "max_connections=200",
                    // The log gives every line a time already.
                    "-c", "log_line_prefix=",
                ]),
            };
            _server.OutputDataReceived += (_, e) => { if (e.Data is not null) log.Write("[postgres] " + e.Data); };
            _server.ErrorDataReceived += (_, e) => { if (e.Data is not null) log.Write("[postgres] " + e.Data); };
            _server.EnableRaisingEvents = true;
            _server.Exited += (gone, e) => { _ = ComeBackAsync(gone); };
            if (_stopping) return;
            _server.Start();
            _server.BeginOutputReadLine();
            _server.BeginErrorReadLine();

            Exception? last = null;
            for (var i = 0; ; i++)
            {
                if (_server.HasExited || i > 120) throw new SiteException("PostgreSQL did not become ready. " + last?.Message);
                try { await AdminAsync("SELECT 1"); break; }
                catch (Exception e) when (e is NpgsqlException or IOException or System.Net.Sockets.SocketException) { last = e; await Task.Delay(500); }
            }
            State = "running";
            // Out of the box every role may look into these two.
            await AdminAsync("REVOKE ALL ON DATABASE postgres FROM PUBLIC");
            await AdminAsync("REVOKE ALL ON DATABASE template1 FROM PUBLIC");
            log.Write($"PostgreSQL {Version} is running.");
        }
        catch (Exception e) when (e is SiteException or IOException or System.ComponentModel.Win32Exception or NpgsqlException)
        {
            State = "failed";
            log.Write("PostgreSQL could not be started: " + e.Message);
        }
    }

    /// <summary>All apps with a database depend on this one server, so it is started again when it dies.</summary>
    async Task ComeBackAsync(object? gone)
    {
        if (_stopping || State != "running" || !ReferenceEquals(gone, _server)) return;
        State = "starting";
        for (var attempt = 1; attempt <= 5; attempt++)
        {
            log.Write("PostgreSQL stopped by itself; starting it again.");
            await Task.Delay(TimeSpan.FromSeconds(2 * attempt));
            if (_stopping) return;
            await StartAsync();
            if (State == "running") return;
        }
    }

    public async Task StopAsync()
    {
        _stopping = true;
        if (_server is null) return;
        try
        {
            // A "fast" shutdown rolls back open transactions and writes a clean checkpoint.
            try { await Proc.RunAsync(AsPostgres("pg_ctl", ["stop", "-D", _data, "-m", "fast", "-w", "-t", "30"])); }
            catch (SiteException e) { log.Write("[postgres] " + e.Message); }
            if (!_server.HasExited) _server.Kill(entireProcessTree: true);
        }
        catch (InvalidOperationException) { }
        _server.Dispose();
        _server = null;
        State = "stopped";
    }

    void RequireRunning()
    {
        if (State != "running") throw new SiteException("PostgreSQL is not running. See the system log.");
    }

    // ---- databases ----

    /// <summary>What a site puts in its configuration. The password in it is only ever given to the site.</summary>
    public string ConnectionString(Database db) =>
        $"Host=127.0.0.1;Port={_port};Database={db.Name};Username={db.Role};Password={db.Password}"
        // Waiting for a free connection is better than being refused one.
        + (db.ConnectionLimit is { } limit ? $";Maximum Pool Size={limit - 10}" : "");

    /// <summary>
    /// Makes the server match the registry: role, password, database and who may open it. Runs at every
    /// start, so whatever was interrupted is finished the next time.
    /// </summary>
    public async Task EnsureAsync(Database db)
    {
        RequireRunning();
        if (await AdminAsync("SELECT 1 FROM pg_roles WHERE rolname = $1", db.Role) is null)
            await AdminAsync($"CREATE ROLE {Quote(db.Role)}");
        await AdminAsync($"ALTER ROLE {Quote(db.Role)} WITH LOGIN NOSUPERUSER NOCREATEDB NOCREATEROLE NOREPLICATION NOBYPASSRLS " +
                         $"CONNECTION LIMIT {db.ConnectionLimit ?? -1} PASSWORD '{db.Password}'");
        // Left over from an import that was interrupted. The real database is always in place.
        foreach (var leftover in (string[])[Incoming(db), Outgoing(db)])
            await AdminAsync($"DROP DATABASE IF EXISTS {Quote(leftover)} WITH (FORCE)");
        if (await AdminAsync("SELECT 1 FROM pg_database WHERE datname = $1", db.Name) is null)
            await AdminAsync($"CREATE DATABASE {Quote(db.Name)} OWNER {Quote(db.Role)}");
        await CloseToOthersAsync(db.Name);
    }

    /// <summary>The name a database really has, which differs from the registry when a rename was interrupted.</summary>
    public async Task<string> ActualNameAsync(Database db)
    {
        if (await AdminAsync("SELECT 1 FROM pg_database WHERE datname = $1", db.Name) is not null) return db.Name;
        return await AdminAsync("SELECT datname FROM pg_database WHERE datdba = (SELECT oid FROM pg_roles WHERE rolname = $1) AND datname <> $2 AND datname <> $3 LIMIT 1",
            db.Role, Incoming(db), Outgoing(db)) as string ?? db.Name;
    }

    public async Task<bool> ExistsAsync(string name) =>
        await AdminAsync("SELECT 1 FROM pg_database WHERE datname = $1", name) is not null;

    public static string CheckName(string? name)
    {
        name = (name ?? "").Trim().ToLowerInvariant();
        if (!NamePattern().IsMatch(name))
            throw new SiteException("A database name starts with a letter and holds small letters, digits and underscores, 40 at most.");
        if (name is "postgres" or "template0" or "template1" || name.StartsWith("pg_") || name.StartsWith("sh_"))
            throw new SiteException($"The name \"{name}\" is used by the server itself. Choose another one.");
        return name;
    }

    /// <summary>Only safe while nobody uses it, so the caller stops the sites first.</summary>
    public async Task RenameAsync(Database db, string name)
    {
        RequireRunning();
        await WithoutConnectionsAsync(db.Name, () => AdminAsync($"ALTER DATABASE {Quote(db.Name)} RENAME TO {Quote(name)}"));
    }

    public async Task DropAsync(Database db)
    {
        RequireRunning();
        foreach (var name in (string[])[db.Name, Incoming(db), Outgoing(db)])
            await AdminAsync($"DROP DATABASE IF EXISTS {Quote(name)} WITH (FORCE)");
        await AdminAsync($"DROP ROLE IF EXISTS {Quote(db.Role)}");
    }

    public async Task<Dictionary<string, long>> SizesAsync()
    {
        Dictionary<string, long> sizes = [];
        if (State != "running") return sizes;
        await using var connection = await OpenAdminAsync();
        await using var command = new NpgsqlCommand("SELECT datname, pg_database_size(oid) FROM pg_database WHERE NOT datistemplate", connection);
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync()) sizes[reader.GetString(0)] = reader.GetInt64(1);
        return sizes;
    }

    // ---- export and import ----

    public async Task DumpAsync(Database db, string path)
    {
        RequireRunning();
        // No owner or privilege statements, so the dump loads under any role name.
        await Proc.RunAsync(AsTool(db, Proc.ExportUid, "pg_dump", ["--no-owner", "--no-privileges", "-d", db.Name]), stdout: path);
    }

    /// <summary>
    /// Loads a plain SQL dump into a new database and swaps it in when that worked, so a dump that
    /// fails leaves everything as it was. <paramref name="quiet"/> runs around the swap itself.
    /// </summary>
    public async Task ImportAsync(Database db, string sqlPath, string safetyCopy, Func<Func<Task>, Task> quiet)
    {
        RequireRunning();
        var (incoming, outgoing) = (Incoming(db), Outgoing(db));
        await AdminAsync($"DROP DATABASE IF EXISTS {Quote(incoming)} WITH (FORCE)");
        await AdminAsync($"DROP DATABASE IF EXISTS {Quote(outgoing)} WITH (FORCE)");
        await AdminAsync($"CREATE DATABASE {Quote(incoming)} OWNER {Quote(db.Role)}");
        await CloseToOthersAsync(incoming);
        try
        {
            // psql can run programs when a file tells it to, so it runs as a user that owns nothing.
            await Proc.RunAsync(AsTool(db, Proc.ImportUid, "psql",
                ["-X", "-q", "-v", "ON_ERROR_STOP=1", "--single-transaction", "-d", incoming, "-f", "-"]), stdin: sqlPath, alone: Proc.ImportUid);
        }
        catch (SiteException e)
        {
            await AdminAsync($"DROP DATABASE IF EXISTS {Quote(incoming)} WITH (FORCE)");
            throw new SiteException("The file could not be loaded, so the database was left as it was.\n\n" + e.Message);
        }

        await quiet(async () =>
        {
            await DumpAsync(db, safetyCopy);
            await WithoutConnectionsAsync(db.Name, async () =>
            {
                await using var connection = await OpenAdminAsync();
                await using var both = await connection.BeginTransactionAsync();
                await using (var away = new NpgsqlCommand($"ALTER DATABASE {Quote(db.Name)} RENAME TO {Quote(outgoing)}", connection, both)) await away.ExecuteNonQueryAsync();
                await using (var here = new NpgsqlCommand($"ALTER DATABASE {Quote(incoming)} RENAME TO {Quote(db.Name)}", connection, both)) await here.ExecuteNonQueryAsync();
                await both.CommitAsync();
            });
        });
        await AdminAsync($"DROP DATABASE IF EXISTS {Quote(outgoing)} WITH (FORCE)");
    }

    static string Incoming(Database db) => "sh_import_" + db.Id;
    static string Outgoing(Database db) => "sh_old_" + db.Id;

    // ---- helpers ----

    public static string Quote(string identifier) => "\"" + identifier.Replace("\"", "\"\"") + "\"";

    async Task CloseToOthersAsync(string name) => await AdminAsync($"REVOKE ALL ON DATABASE {Quote(name)} FROM PUBLIC");

    async Task WithoutConnectionsAsync(string name, Func<Task> action)
    {
        for (var attempt = 1; ; attempt++)
        {
            await AdminAsync("SELECT count(pg_terminate_backend(pid)) FROM pg_stat_activity WHERE datname = $1", name);
            try { await action(); return; }
            catch (PostgresException e) when (e.SqlState == PostgresErrorCodes.ObjectInUse && attempt < 10) { await Task.Delay(200 * attempt); }
            catch (PostgresException e) { throw new SiteException("The database could not be changed: " + e.MessageText); }
        }
    }

    async Task<NpgsqlConnection> OpenAdminAsync()
    {
        var connection = new NpgsqlConnection($"Host={_run};Port={_port};Database=postgres;Username=postgres;Pooling=false;Timeout=5");
        try { await connection.OpenAsync(); return connection; }
        catch { await connection.DisposeAsync(); throw; }
    }

    async Task<object?> AdminAsync(string sql, params string[] values)
    {
        await using var connection = await OpenAdminAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        foreach (var v in values) command.Parameters.Add(new NpgsqlParameter { Value = v });
        return await command.ExecuteScalarAsync();
    }

    ProcessStartInfo AsPostgres(string tool, string[] args) => Proc.Info(Path.Combine(_bin!, tool), args, "postgres");

    ProcessStartInfo AsTool(Database db, int uid, string tool, string[] args)
    {
        var psi = Proc.Info(Path.Combine(_bin!, tool), ["-h", "127.0.0.1", "-p", _port.ToString(), "-U", db.Role, "-w", .. args], uid.ToString());
        psi.Environment["PGPASSWORD"] = db.Password;
        psi.Environment["HOME"] = "/nonexistent";
        return psi;
    }

    [GeneratedRegex("^[a-z][a-z0-9_]{0,39}$")] private static partial Regex NamePattern();
}
