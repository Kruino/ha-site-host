using System.IO.Compression;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Text.RegularExpressions;

/// <summary>
/// What an upload turned out to be. BuiltFor is the address its files expect to live at: "" for the
/// top of a hostname, "/shop" for that path, null when it does not matter.
/// </summary>
record SiteFacts(
    bool SinglePage, string? Builder, string? BuiltFor, bool UsesBaseTag,
    string[] HardCoded, // absolute addresses inside scripts, which cannot be moved along
    string[] Pages,     // first parts of the addresses the website itself uses
    string[] ApiPaths); // the same for the API

/// <summary>Unpacks uploads and works out what they are.</summary>
static partial class Package
{
    const long MaxUnpackedBytes = 1024L * 1024 * 1024;
    const long KeepFree = 300L * 1024 * 1024;
    const int MaxFiles = 50_000;

    public static async Task UnpackAsync(Stream stream, string fileName, string target)
    {
        Directory.CreateDirectory(target);
        if (Path.GetExtension(fileName).ToLowerInvariant() is ".html" or ".htm")
        {
            await using var page = File.Create(Path.Combine(target, "index.html"));
            await stream.CopyToAsync(page);
            return;
        }

        ZipArchive zip;
        // Malformed input surfaces as several exception types depending on where parsing fails.
        try { zip = new ZipArchive(stream, ZipArchiveMode.Read); }
        catch (Exception e) when (e is InvalidDataException or ArgumentException or IOException)
        {
            throw new SiteException("That file is not a zip. Upload a zip, or a single .html file.");
        }
        using (zip)
        {
            if (zip.Entries.Count > MaxFiles) throw new SiteException($"The zip holds more than {MaxFiles:N0} files.");
            var room = new DriveInfo(target).AvailableFreeSpace - KeepFree;
            var inside = Path.GetFullPath(target) + Path.DirectorySeparatorChar;
            long total = 0;
            var buffer = new byte[128 * 1024];
            foreach (var entry in zip.Entries)
            {
                // Zips made on Windows can use backslashes.
                var name = entry.FullName.Replace('\\', '/');
                if (name.EndsWith('/') || name.StartsWith("__MACOSX/") || name.EndsWith(".DS_Store")) continue;
                var path = name.Contains('\0') ? "" : Path.GetFullPath(Path.Combine(target, name));
                if (!path.StartsWith(inside, StringComparison.Ordinal) || name.StartsWith('/') || name.Split('/').Contains(".."))
                    throw new SiteException($"The zip holds a file that points outside its own folder (\"{name}\"), so it was refused.");
                var mode = entry.ExternalAttributes >> 16;
                if ((mode & 0xF000) == 0xA000)
                    throw new SiteException($"The zip holds a link instead of a file (\"{name}\"), so it was refused.");
                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                    await using var source = await entry.OpenAsync();
                    await using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write);
                    // Counts what really comes out: the sizes written in a zip can be made up.
                    for (int read; (read = await source.ReadAsync(buffer)) > 0;)
                    {
                        total += read;
                        if (total > MaxUnpackedBytes) throw new SiteException("The zip unpacks to more than 1 GB.");
                        if (total > room) throw new SiteException("There is not enough free space on this device for the upload.");
                        await file.WriteAsync(buffer.AsMemory(0, read));
                    }
                }
                catch (Exception e) when (e is InvalidDataException or NotSupportedException)
                {
                    throw new SiteException("The zip is damaged or protected with a password.");
                }
                catch (IOException e) when (File.Exists(path) || Directory.Exists(path))
                {
                    throw new SiteException($"The zip could not be unpacked at \"{name}\": {e.Message}");
                }
                if ((mode & 0x49) != 0) File.SetUnixFileMode(path, File.GetUnixFileMode(path) | UnixFileMode.UserExecute);
            }
        }
    }

    /// <summary>Finds the site inside the unpacked files, also when it sits in folders of its own.</summary>
    public static (string Root, string Kind, string? Entry) Inspect(string dir)
    {
        for (var depth = 0; depth < 8; depth++)
        {
            var configs = Directory.GetFiles(dir, "*.runtimeconfig.json");
            if (configs.Length > 1)
                throw new SiteException("The zip holds more than one app. Publish and upload each one separately.");
            if (FindEntry(dir) is { } entry)
            {
                if (File.ReadAllText(configs[0]).Contains("\"includedFrameworks\""))
                    throw new SiteException("This app was published with .NET inside it. Publish it without a runtime: dotnet publish -c Release");
                return (dir, Release.DotNet, Path.GetFileName(entry));
            }
            // Angular puts the site in "browser", and a Blazor app for the browser has it in "wwwroot".
            foreach (var candidate in (string[])[dir, Path.Combine(dir, "browser"), Path.Combine(dir, "wwwroot")])
            {
                var index = Path.Combine(candidate, "index.html");
                if (!File.Exists(index)) continue;
                if (SourceScript().IsMatch(File.ReadAllText(index)))
                    throw new SiteException("This is the source code of a site and not the built site. Run its build (often: npm run build) and upload the folder that makes, often called dist.");
                return (candidate, Release.Static, null);
            }
            var folders = Directory.GetDirectories(dir).Where(d => !Path.GetFileName(d).StartsWith('.')).ToArray();
            var files = Directory.GetFiles(dir).Select(Path.GetFileName).Where(f => !f!.StartsWith('.')
                && f is not ("3rdpartylicenses.txt" or "prerendered-routes.json")).ToArray();
            if (folders is [var only] && files.Length == 0) { dir = only; continue; }

            if (files.Any(f => f!.EndsWith(".csproj") || f.EndsWith(".sln") || f.EndsWith(".slnx")))
                throw new SiteException("This is the source code of an app. Run dotnet publish -c Release -o publish and upload what is in the publish folder.");
            if (files.Contains("package.json"))
                throw new SiteException("This is the source code of a site and not the built site. Run its build (often: npm run build) and upload the folder that makes, often called dist.");
            break;
        }
        throw new SiteException("There is no site in this file. A website needs an index.html, and an ASP.NET app needs the output of dotnet publish.");
    }

    /// <summary>Returns the entry .dll of a published app, or null if the folder is not one.</summary>
    public static string? FindEntry(string dir)
    {
        if (Directory.GetFiles(dir, "*.runtimeconfig.json") is not [var config]) return null;
        var dll = config[..^".runtimeconfig.json".Length] + ".dll";
        return File.Exists(dll) ? dll : null;
    }

    /// <summary>
    /// Reads the files once, right after unpacking and before any of them has run. Later on an app can
    /// change its own folder, so nothing in there is read again.
    /// </summary>
    public static SiteFacts Examine(string dir, string kind, string? entry)
    {
        var web = kind == Release.Static ? dir : Path.Combine(dir, "wwwroot");
        var api = kind == Release.DotNet && entry is not null ? ApiPathsIn(Path.Combine(dir, Path.GetFileName(entry))) : [];
        var index = Path.Combine(web, "index.html");
        if (!File.Exists(index)) return new SiteFacts(false, null, null, false, [], Directory.Exists(web) ? TopNames(web) : [], api);

        var html = File.ReadAllText(index);
        var files = Directory.GetFiles(web, "*", SearchOption.AllDirectories)
            .Select(f => "/" + Path.GetRelativePath(web, f)).ToHashSet();
        var assets = AssetReference().Matches(html).Select(m => Uri.UnescapeDataString(m.Groups[1].Value.Split('?', '#')[0])).ToArray();
        var baseHref = BaseTag().Match(html) is { Success: true } b ? b.Groups[2].Value : null;

        // Where do the addresses in the page expect the files to be?
        string? builtFor = baseHref is not null && baseHref.StartsWith('/') ? baseHref.TrimEnd('/') : null;
        foreach (var asset in assets)
        {
            var at = asset;
            var skipped = "";
            while (!files.Contains(at) && at.IndexOf('/', 1) is > 0 and var next) { skipped += at[..next]; at = at[next..]; }
            if (files.Contains(at)) { builtFor = skipped; break; }
        }

        var builder = html.Contains("_framework/blazor") ? "Blazor"
            : baseHref is not null && files.Any(f => AngularMain().IsMatch(f)) ? "Angular"
            : html.Contains("/_next/") ? "Next.js"
            : html.Contains("/_nuxt/") ? "Nuxt"
            : html.Contains("/_app/immutable/") ? "SvelteKit"
            : html.Contains("/_astro/") ? "Astro"
            : html.Contains("/static/js/main.") ? "Create React App"
            : ViteScript().IsMatch(html) ? "Vite"
            : null;

        HashSet<string> hardCoded = [], pages = [.. TopNames(web)];
        long scanned = 0;
        foreach (var file in files.Where(f => f.EndsWith(".js") || f.EndsWith(".mjs")).Order())
        {
            var path = web + file;
            scanned += new FileInfo(path).Length;
            if (scanned > 60L * 1024 * 1024) break;
            var text = File.ReadAllText(path);
            foreach (Match m in ClientRoute().Matches(text)) pages.Add(m.Groups[1].Value);
            if (builtFor is null) continue;
            foreach (Match m in AbsoluteInScript().Matches(text))
                if (hardCoded.Count < 20 && m.Groups[1].Value.StartsWith(builtFor + "/") && files.Contains(m.Groups[1].Value[builtFor.Length..]))
                    hardCoded.Add(m.Groups[1].Value);
            if (VitePreload().IsMatch(text)) hardCoded.Add(builtFor + "/ (parts loaded later)");
        }

        var htmlPages = files.Count(f => f.EndsWith(".html") && !f.EndsWith("/404.html") && !f.EndsWith("/200.html"));
        return new SiteFacts(
            SinglePage: builder is "Angular" or "Blazor" || builder is not null && htmlPages == 1,
            builder, builtFor, baseHref is not null,
            [.. hardCoded.Order().Take(20)], [.. pages.Order().Take(2000)], api);
    }

    static string[] TopNames(string web) => [.. Directory.GetFileSystemEntries(web).Select(Path.GetFileName).OfType<string>()
        .Where(n => n != "index.html" && !n.EndsWith(".js") && !n.EndsWith(".css") && !n.EndsWith(".map"))
        .SelectMany(n => n.EndsWith(".html") ? [n, n[..^5]] : new[] { n })];

    /// <summary>First parts of the addresses an ASP.NET app answers, read from its program file without running it.</summary>
    static string[] ApiPathsIn(string dll)
    {
        HashSet<string> found = [];
        try
        {
            using var pe = new PEReader(File.OpenRead(dll));
            var code = pe.GetMetadataReader();
            foreach (var typeHandle in code.TypeDefinitions)
            {
                var type = code.GetTypeDefinition(typeHandle);
                var controller = code.GetString(type.Name);
                if (controller.EndsWith("Controller")) controller = controller[..^10];
                // [Route("api/[controller]")] on the class; an address on a method counts when it starts with "/".
                foreach (var template in Templates(type.GetCustomAttributes())) Add(template.Replace("[controller]", controller));
                foreach (var method in type.GetMethods())
                    foreach (var template in Templates(code.GetMethodDefinition(method).GetCustomAttributes()))
                        if (template.StartsWith('/') || template.StartsWith("~/")) Add(template);
            }
            // app.MapGet("/ping") and the like are plain texts in the code.
            for (var h = MetadataTokens.UserStringHandle(1); !h.IsNil; h = code.GetNextHandle(h))
                if (code.GetUserString(h) is ['/', ..] text) Add(text);

            IEnumerable<string> Templates(CustomAttributeHandleCollection attributes)
            {
                foreach (var handle in attributes)
                {
                    var attribute = code.GetCustomAttribute(handle);
                    if (attribute.Constructor.Kind != HandleKind.MemberReference) continue;
                    var parent = code.GetMemberReference((MemberReferenceHandle)attribute.Constructor).Parent;
                    if (parent.Kind != HandleKind.TypeReference) continue;
                    var name = code.GetString(code.GetTypeReference((TypeReferenceHandle)parent).Name);
                    if (name != "RouteAttribute" && !(name.StartsWith("Http") && name.EndsWith("Attribute"))) continue;
                    var blob = code.GetBlobReader(attribute.Value);
                    if (blob.Length < 4 || blob.ReadUInt16() != 1) continue;
                    if (blob.ReadSerializedString() is { } template) yield return template;
                }
            }
        }
        catch (Exception e) when (e is BadImageFormatException or IOException or InvalidOperationException) { }
        return [.. found.Order().Take(2000)];

        void Add(string template)
        {
            var match = FirstPart().Match(template);
            if (match.Success) found.Add(match.Groups[1].Value);
        }
    }

    [GeneratedRegex("""<(?:script|link|img|source)\b[^>]*?\s(?:src|href)\s*=\s*["']?(/(?!/)[^"'\s>]*)""", RegexOptions.IgnoreCase)] private static partial Regex AssetReference();
    [GeneratedRegex("""(<base\b[^>]*?\shref\s*=\s*["']?)([^"'\s>]*)""", RegexOptions.IgnoreCase)] public static partial Regex BaseTag();
    [GeneratedRegex("""<script\b[^>]*\ssrc\s*=\s*["']?/?src/[^"'>]*\.(?:tsx?|jsx?)["'\s>]""", RegexOptions.IgnoreCase)] private static partial Regex SourceScript();
    [GeneratedRegex(@"^/main[.\-][^/]*\.js$|^/main\.js$")] private static partial Regex AngularMain();
    [GeneratedRegex("""<script\b[^>]*type=["']module["'][^>]*crossorigin""", RegexOptions.IgnoreCase)] private static partial Regex ViteScript();
    [GeneratedRegex("""\bpath:\s*["'`]/?([A-Za-z0-9_~][A-Za-z0-9_~.\-]{0,60})(?=["'`/:*?])""")] private static partial Regex ClientRoute();
    [GeneratedRegex("""["'`(](/(?!/)[^"'`()\s\\?#$]{1,200}\.[A-Za-z0-9]{2,5})["'`)?#]""")] private static partial Regex AbsoluteInScript();
    [GeneratedRegex("""return\s*["'`]/["'`]\s*\+""")] private static partial Regex VitePreload();
    [GeneratedRegex(@"^~?/?([A-Za-z0-9_\-.]+)")] private static partial Regex FirstPart();
}
