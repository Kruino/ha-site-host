using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;

[assembly: System.Runtime.Versioning.SupportedOSPlatform("linux")]

/// <summary>Starting programs as another user and with a clean environment.</summary>
static class Proc
{
    /// <summary>Users that own nothing: one makes exports, the other loads files that were uploaded.</summary>
    public const int ExportUid = 19001, ImportUid = 19002;

    // The host's own environment holds the Supervisor's token, so nothing is handed on that is not listed here.
    static readonly string[] Inherited = ["PATH", "TZ", "LANG", "LC_ALL", "HOSTNAME"];

    static readonly int OwnOomScore = int.TryParse(File.ReadAllText("/proc/self/oom_score_adj"), out var score) ? Math.Max(0, score) : 0;

    public static ProcessStartInfo Info(string file, IEnumerable<string> args, string? user = null, int oomScore = 0)
    {
        var psi = new ProcessStartInfo { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        List<string> command = [file, .. args];
        if (user is not null)
            command = ["setpriv", "--reuid", user, "--regid", user, "--clear-groups",
                "--no-new-privs", "--inh-caps=-all", "--bounding-set=-all", "--", .. command];
        // When memory runs out Linux ends the process with the highest score: a site, not the database.
        // On top of the score this program has itself: Home Assistant starts apps with 200, and going below that is refused.
        if (oomScore > 0) command = ["choom", "-n", Math.Min(1000, OwnOomScore + oomScore).ToString(), "--", .. command];
        psi.FileName = command[0];
        foreach (var a in command.Skip(1)) psi.ArgumentList.Add(a);

        psi.Environment.Clear();
        foreach (System.Collections.DictionaryEntry e in Environment.GetEnvironmentVariables())
            if (e.Key is string key && (Inherited.Contains(key) || key.StartsWith("DOTNET_") || key == "ASPNET_VERSION"))
                psi.Environment[key] = e.Value as string;
        return psi;
    }

    /// <summary>
    /// Runs to the end and returns what it printed. Input and output can be files. After it ended nothing
    /// of <paramref name="alone"/> keeps running, because what it left behind would hold on to the output.
    /// </summary>
    public static async Task<string> RunAsync(ProcessStartInfo psi, string? stdin = null, string? stdout = null, int? alone = null)
    {
        psi.RedirectStandardInput = stdin is not null;
        using var p = Process.Start(psi)!;
        var errors = p.StandardError.ReadToEndAsync();
        Task<string> output;
        if (stdout is null) output = p.StandardOutput.ReadToEndAsync();
        else output = SaveAsync();
        if (stdin is not null)
        {
            try
            {
                await using var input = File.OpenRead(stdin);
                await input.CopyToAsync(p.StandardInput.BaseStream);
                p.StandardInput.Close();
            }
            catch (IOException) { } // it stopped reading; its exit code tells why
        }
        await p.WaitForExitAsync();
        if (alone is { } uid) KillAllOf(uid);
        var printed = await output;
        if (p.ExitCode == 0) return printed;

        var lines = (await errors).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        throw new SiteException(lines.FirstOrDefault(l => l.Contains("ERROR") || l.Contains("error"))
            ?? lines.FirstOrDefault() ?? $"{Path.GetFileName(psi.FileName)} stopped with code {p.ExitCode}.");

        async Task<string> SaveAsync()
        {
            await using var file = File.Create(stdout!);
            await p.StandardOutput.BaseStream.CopyToAsync(file);
            return "";
        }
    }

    public static Task<string> RunAsync(string file, params string[] args) => RunAsync(Info(file, args));

    /// <summary>Asks a process to stop, and ends it when it does not.</summary>
    public static async Task StopAsync(Process proc, TimeSpan patience)
    {
        try
        {
            if (!proc.HasExited)
            {
                Kill(proc.Id, 15); // SIGTERM, so ASP.NET finishes what it is doing
                using var timeout = new CancellationTokenSource(patience);
                try { await proc.WaitForExitAsync(timeout.Token); }
                catch (OperationCanceledException) { proc.Kill(entireProcessTree: true); }
                proc.WaitForExit(5000);
            }
        }
        catch (InvalidOperationException) { }
        proc.Dispose();
    }

    /// <summary>Ends everything a system user is still running, including what an app left behind.</summary>
    public static void KillAllOf(int uid)
    {
        foreach (var (pid, _) in ProcessesOf(uid)) Kill(pid, 9);
    }

    public static long MemoryOf(int uid) => ProcessesOf(uid).Sum(p => p.Memory);

    static List<(int Pid, long Memory)> ProcessesOf(int uid)
    {
        List<(int, long)> found = [];
        foreach (var dir in Directory.GetDirectories("/proc"))
        {
            if (!int.TryParse(Path.GetFileName(dir), out var pid)) continue;
            try
            {
                long memory = 0;
                var owner = -1;
                foreach (var line in File.ReadLines(dir + "/status"))
                {
                    if (line.StartsWith("Uid:")) owner = int.Parse(line.Split('\t')[1]);
                    else if (line.StartsWith("VmRSS:")) memory = long.Parse(line[6..].Replace("kB", "").Trim()) * 1024;
                }
                if (owner == uid) found.Add((pid, memory));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } // it ended meanwhile
        }
        return found;
    }

    [DllImport("libc", EntryPoint = "kill")] static extern int Kill(int pid, int signal);
}

/// <summary>
/// Which user listens on which port, from the kernel. All sites share one network, so this is how a
/// port is known to be answered by the site it belongs to and not by another one that took it.
/// </summary>
static class Listeners
{
    public static List<(int Port, int Uid)> All()
    {
        List<(int, int)> found = [];
        foreach (var table in (string[])["/proc/net/tcp", "/proc/net/tcp6"])
        {
            if (!File.Exists(table)) continue;
            foreach (var line in File.ReadLines(table).Skip(1))
            {
                var f = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (f.Length < 8 || f[3] != "0A") continue; // 0A: listening
                found.Add((int.Parse(f[1][(f[1].LastIndexOf(':') + 1)..], NumberStyles.HexNumber), int.Parse(f[7])));
            }
        }
        return found;
    }

    public static bool Belongs(int port, int uid)
    {
        var owners = All().Where(l => l.Port == port).ToArray();
        return owners.Length > 0 && owners.All(o => o.Uid == uid);
    }
}

static class Folders
{
    /// <summary>Gives a folder to one user and closes it for everyone else.</summary>
    public static async Task GiveAsync(string dir, int uid)
    {
        Directory.CreateDirectory(dir);
        // -h and -P: a link an app has put in its folder is changed itself, never the file it points at.
        await Proc.RunAsync("chown", "-R", "-h", "-P", $"{uid}:{uid}", dir);
        await Proc.RunAsync("chmod", "700", dir);
    }

    /// <summary>Lets the router read a folder that only the host can change.</summary>
    public static async Task ShareAsync(string dir)
    {
        await Proc.RunAsync("chown", "-R", "-h", "-P", $"0:{Router.Uid}", dir);
        await Proc.RunAsync("chmod", "-R", "u=rwX,g=rX,o=", dir);
    }

    /// <summary>Others may pass through to a folder inside that is theirs, but cannot look around.</summary>
    public static void PassThrough(string dir)
    {
        Directory.CreateDirectory(dir);
        File.SetUnixFileMode(dir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
            | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute);
    }

    public static void Private(string dir)
    {
        Directory.CreateDirectory(dir);
        File.SetUnixFileMode(dir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    public static void Remove(string dir)
    {
        if (Directory.Exists(dir)) Directory.Delete(dir, true);
    }
}
