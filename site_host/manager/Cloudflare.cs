using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;

/// <summary>
/// Publishes hostnames through a Cloudflare Tunnel that this app creates and runs itself: authorize
/// once in the browser, and the tunnel and the DNS records are made from the panel.
/// </summary>
partial class Cloudflare(string root, SystemLog log)
{
    // cloudflared keeps its account certificate and tunnel credentials under $HOME/.cloudflared.
    readonly string _home = Path.Combine(root, "cloudflare");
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

    public bool Connected => _exe is not null && File.Exists(CertPath);
    public bool IsPublic(string host) => Connected && Hosts.Contains(host);

    public static bool IsHostname(string host) => HostnamePattern().IsMatch(host);

    /// <summary>The hostnames version 1 published, for the upgrade.</summary>
    public static string[] ReadHostnames(string root)
    {
        try
        {
            var path = Path.Combine(root, "cloudflare", "settings.json");
            return File.Exists(path) ? HostsOf(JsonSerializer.Deserialize<Settings>(File.ReadAllText(path))) : [];
        }
        catch (JsonException) { return []; }
    }

    public async Task StartAsync()
    {
        if (_exe is null) return;
        Folders.Private(_home);
        await _gate.WaitAsync();
        try
        {
            if (File.Exists(SettingsPath))
                _settings = JsonSerializer.Deserialize<Settings>(File.ReadAllText(SettingsPath));
            if (File.Exists(CertPath) && Hosts.Length > 0) StartTunnel();
        }
        catch (JsonException) { log.Write("[cloudflare] The saved tunnel settings are unreadable; publish the addresses again."); }
        finally { _gate.Release(); }
    }

    public async Task StopAsync()
    {
        _shuttingDown = true;
        await _gate.WaitAsync();
        try
        {
            Kill(ref _login);
            Kill(ref _tunnel);
        }
        finally { _gate.Release(); }
    }

    public object Status()
    {
        var state = _exe is null ? "unavailable"
            : !File.Exists(CertPath) ? (LoginRunning ? "awaiting_login" : "not_connected")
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
                var match = LoginUrlPattern().Match(line);
                if (match.Success) url.TrySetResult(match.Value);
                else if (line.Trim().Length > 0) log.Write("[cloudflared] " + line.Trim());
            }
            proc.OutputDataReceived += (_, e) => OnLine(e.Data);
            proc.ErrorDataReceived += (_, e) => OnLine(e.Data);
            proc.Exited += (_, _) =>
            {
                url.TrySetException(new SiteException("cloudflared stopped before giving a login link. See the system log."));
                log.Write(File.Exists(CertPath)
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
                throw new SiteException("cloudflared did not give a login link. See the system log.");
            }
            _loginUrl = await url.Task;
        }
        finally { _gate.Release(); }
    }

    /// <summary>Creates the tunnel on first use and points one more hostname at it.</summary>
    public async Task PublishAsync(string hostname, bool overwriteDns)
    {
        RequireInstalled();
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
                log.Write($"[cloudflare] Created tunnel {name}.");
            }

            // Without the overwrite flag cloudflared refuses to replace a record that already
            // exists, which protects hostnames that are in use for something else.
            string[] route = overwriteDns
                ? ["tunnel", "route", "dns", "--overwrite-dns", _settings!.TunnelId, hostname]
                : ["tunnel", "route", "dns", _settings!.TunnelId, hostname];
            try { await RunAsync(route); }
            catch (SiteException e) when (!overwriteDns && e.Message.Contains("already exists", StringComparison.OrdinalIgnoreCase))
            {
                throw new SiteException($"{hostname} already has a DNS record at Cloudflare, so it may be in use for something else. Replace that record only if you are sure it is not.", "dns-exists");
            }

            Save(_settings with { Hostname = null, Hostnames = [.. Hosts.Where(h => h != hostname), hostname] });
            log.Write($"[cloudflare] {hostname} is public.");
            // Which site answers a hostname is the router's business, so a running tunnel can stay as it is.
            if (!TunnelRunning) { Kill(ref _tunnel); StartTunnel(); }
        }
        catch (JsonException)
        {
            throw new SiteException("cloudflared returned an unexpected answer when creating the tunnel.");
        }
        finally { _gate.Release(); }
    }

    /// <summary>Stops counting a hostname as public. Its DNS record is left for the user to remove.</summary>
    public async Task UnpublishAsync(string hostname)
    {
        await _gate.WaitAsync();
        try
        {
            if (_settings is null || !Hosts.Contains(hostname)) return;
            Save(_settings with { Hostname = null, Hostnames = [.. Hosts.Where(h => h != hostname)] });
            log.Write($"[cloudflare] {hostname} is no longer used. Its DNS record is left in place; remove it in the Cloudflare dashboard.");
            if (Hosts.Length == 0) Kill(ref _tunnel);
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
                catch (SiteException e) { log.Write("[cloudflare] Could not delete the tunnel at Cloudflare: " + e.Message); }
            }
            var hosts = string.Join(", ", Hosts);
            _settings = null;
            _loginUrl = null;
            Folders.Remove(_home);
            Folders.Private(_home);
            log.Write(hosts == ""
                ? "[cloudflare] Disconnected."
                : $"[cloudflare] Disconnected. The DNS records for {hosts} are left in place; remove them in the Cloudflare dashboard.");
        }
        finally { _gate.Release(); }
    }

    // ---- helpers (callers hold _gate) ----

    void StartTunnel()
    {
        var s = _settings!;
        // Only hostnames with a DNS record for this tunnel arrive here, and the router answers 404 to
        // the ones that have no site.
        File.WriteAllText(ConfigPath,
            $"""
            tunnel: {s.TunnelId}
            credentials-file: {Path.Combine(CredentialsDir, s.TunnelId + ".json")}
            ingress:
              - service: http://127.0.0.1:{Router.Port}

            """);

        var proc = new Process
        {
            StartInfo = Command(["tunnel", "--no-autoupdate", "--loglevel", "warn", "--config", ConfigPath, "run"]),
            EnableRaisingEvents = true,
        };
        proc.OutputDataReceived += (_, e) => { if (!string.IsNullOrWhiteSpace(e.Data)) log.Write("[cloudflared] " + e.Data); };
        proc.ErrorDataReceived += (_, e) => { if (!string.IsNullOrWhiteSpace(e.Data)) log.Write("[cloudflared] " + e.Data); };
        proc.Exited += (_, _) => _ = RestartLaterAsync(proc);
        proc.Start();
        proc.BeginOutputReadLine();
        proc.BeginErrorReadLine();
        _tunnel = proc;
        log.Write($"[cloudflare] Tunnel started for {string.Join(", ", Hosts)}");
    }

    async Task RestartLaterAsync(Process exited)
    {
        await Task.Delay(TimeSpan.FromSeconds(10));
        await _gate.WaitAsync();
        try
        {
            // Stopped on purpose, or already replaced.
            if (_shuttingDown || !ReferenceEquals(exited, _tunnel) || Hosts.Length == 0) return;
            log.Write("[cloudflare] The tunnel stopped; starting it again.");
            StartTunnel();
        }
        finally { _gate.Release(); }
    }

    void Save(Settings settings)
    {
        var temp = SettingsPath + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(settings));
        File.Move(temp, SettingsPath, overwrite: true);
        _settings = settings;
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
        var psi = Proc.Info(_exe!, args);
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

    string[] Hosts => HostsOf(_settings);
    static string[] HostsOf(Settings? s) => s?.Hostnames ?? (s?.Hostname is { } single ? [single] : []);

    [GeneratedRegex(@"^(?=.{4,253}$)([a-z0-9]([a-z0-9-]{0,61}[a-z0-9])?\.)+[a-z]{2,63}$")] private static partial Regex HostnamePattern();
    [GeneratedRegex(@"https://dash\.cloudflare\.com/\S+")] private static partial Regex LoginUrlPattern();
}
