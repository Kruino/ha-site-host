using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.StaticFiles;
using Microsoft.Net.Http.Headers;
using Yarp.ReverseProxy.Forwarder;

/// <summary>One address and what answers it. Kind is "app", "files" or "off".</summary>
record Route(string Host, string Path, string Kind, string State, int Port, int Uid, string? Folder, string? BuiltFor, bool Built, bool Page);

/// <summary>
/// The only part of Site Host that visitors reach. It owns the public port, sends each address to its
/// site and serves websites that are plain files. It runs as a process and a user of its own that can
/// read those files and nothing else: no settings, no databases, no panel.
/// </summary>
static partial class Router
{
    public const int Uid = 19000;
    public static readonly int Port = int.Parse(Environment.GetEnvironmentVariable("SITE_PORT") ?? "8080");

    static volatile Dictionary<string, Route[]> _routes = [];
    static readonly ConcurrentDictionary<(int Port, int Uid), HttpMessageInvoker> Clients = new();
    static readonly ConcurrentDictionary<(string File, DateTime Changed, string? From, string To, bool Base), Adjusted> Pages = new();
    static readonly FileExtensionContentTypeProvider Types = MoreTypes();
    static readonly ForwarderRequestConfig Forwarding = new() { ActivityTimeout = TimeSpan.FromHours(1) };

    public static async Task RunAsync()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.SetMinimumLevel(LogLevel.Warning);
        builder.Logging.AddFilter("Yarp", LogLevel.Error); // a site that is down is reported by the host already
        builder.WebHost.ConfigureKestrel(k =>
        {
            k.ListenAnyIP(Port);
            k.AddServerHeader = false;
            k.Limits.MaxRequestBodySize = null; // each app sets its own limit
        });
        builder.Services.AddHttpForwarder();
        var app = builder.Build();
        var forwarder = app.Services.GetRequiredService<IHttpForwarder>();
        app.Run(ctx => AnswerAsync(ctx, forwarder));
        await app.StartAsync();

        // The host sends the complete list of addresses as one line, every time it changes.
        while (await Console.In.ReadLineAsync() is { } line)
        {
            var routes = JsonSerializer.Deserialize<Route[]>(line)!;
            _routes = routes.GroupBy(r => r.Host).ToDictionary(g => g.Key, g => g.OrderByDescending(r => r.Path.Length).ToArray());
        }
        // The host is gone.
        await app.StopAsync(new CancellationTokenSource(TimeSpan.FromSeconds(2)).Token);
    }

    static async Task AnswerAsync(HttpContext ctx, IHttpForwarder forwarder)
    {
        var path = ctx.Request.Path.Value ?? "";
        if (Find(ctx, path) is not { } route)
        {
            await SayAsync(ctx, 404, "Nothing here", "There is no site at this address.");
            return;
        }

        var prefix = route.Path;
        if (prefix != "")
        {
            // Pages in a folder need the slash at the end, or their own files are looked up one level too high.
            // A program that calls an API is not a browser and gets its answer right away.
            var exact = path.StartsWith(prefix, StringComparison.Ordinal);
            var bare = path.Length == prefix.Length;
            if ((!exact || bare && (route.Kind == "files" ? WantsPage(ctx) : ctx.Request.Headers.Accept.ToString().Contains("text/html"))) && IsRead(ctx))
            {
                ctx.Response.Headers.CacheControl = "no-store";
                ctx.Response.Redirect(new PathString(prefix + (bare ? "/" : path[prefix.Length..])).ToUriComponent() + ctx.Request.QueryString.ToUriComponent());
                return;
            }
        }

        if (route.Kind == "off")
        {
            ctx.Response.Headers.RetryAfter = "5";
            await SayAsync(ctx, 503, route.State is "starting" or "updating" ? "Back in a moment" : "Not available",
                route.State is "starting" or "updating" ? "This site is being started." : "This site is not running right now.");
        }
        else if (route.Kind == "files") await FileAsync(ctx, route, path[prefix.Length..]);
        else
        {
            var error = await forwarder.SendAsync(ctx, $"http://127.0.0.1:{route.Port}", ClientFor(route), Forwarding, new Transformer(route));
            if (error != ForwarderError.None && !ctx.Response.HasStarted && !ctx.RequestAborted.IsCancellationRequested
                && ctx.Response.StatusCode >= 500)
            {
                ctx.Response.Headers.RetryAfter = "5";
                await SayAsync(ctx, 502, "Not available", "This site is not answering right now.");
            }
        }
    }

    static Route? Find(HttpContext ctx, string path)
    {
        var host = ctx.Request.Host.Host.TrimEnd('.').ToLowerInvariant();
        if (!_routes.TryGetValue(host, out var routes))
        {
            // The tunnel runs in this container and brings hostnames that were published once. Those must
            // not end up at the site that answers to any name on the home network.
            if (ctx.Connection.RemoteIpAddress is not { } from || IPAddress.IsLoopback(from.IsIPv4MappedToIPv6 ? from.MapToIPv4() : from)) return null;
            if (!_routes.TryGetValue(Address.AnyHost, out routes)) return null;
        }
        return routes.FirstOrDefault(r => path.StartsWith(r.Path, StringComparison.OrdinalIgnoreCase)
            && (path.Length == r.Path.Length || r.Path == "" || path[r.Path.Length] == '/'));
    }

    static bool IsRead(HttpContext ctx) => HttpMethods.IsGet(ctx.Request.Method) || HttpMethods.IsHead(ctx.Request.Method);
    static bool WantsPage(HttpContext ctx) => ctx.Request.Headers.Accept.ToString() is var a && (a.Contains("text/html") || a is "" or "*/*");

    // ---- apps ----

    static HttpMessageInvoker ClientFor(Route route) => Clients.GetOrAdd((route.Port, route.Uid), key => new HttpMessageInvoker(new SocketsHttpHandler
    {
        UseProxy = false, AllowAutoRedirect = false, UseCookies = false, AutomaticDecompression = DecompressionMethods.None,
        ActivityHeadersPropagator = new Untraced(),
        ConnectCallback = async (_, cancel) =>
        {
            var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            try
            {
                await socket.ConnectAsync(IPAddress.Loopback, key.Port, cancel);
                // While a site is down another one could take its port and receive its visitors.
                if (!Listeners.Belongs(key.Port, key.Uid)) throw new IOException($"Port {key.Port} is not answered by the site it belongs to.");
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch { socket.Dispose(); throw; }
        },
    }));

    class Untraced : DistributedContextPropagator
    {
        public override IReadOnlyCollection<string> Fields => [];
        public override void Inject(Activity? activity, object? carrier, PropagatorSetterCallback? setter) { }
        public override void ExtractTraceIdAndState(object? carrier, PropagatorGetterCallback? getter, out string? traceId, out string? traceState) => traceId = traceState = null;
        public override IEnumerable<KeyValuePair<string, string?>>? ExtractBaggage(object? carrier, PropagatorGetterCallback? getter) => null;
    }

    /// <summary>
    /// Passes requests on unchanged, so an app sees what it would see if it owned the port itself. For an
    /// app in a folder that folder is taken off, and put back where the app forgot it.
    /// </summary>
    class Transformer(Route route) : HttpTransformer
    {
        public override async ValueTask TransformRequestAsync(HttpContext ctx, HttpRequestMessage request, string destination, CancellationToken cancel)
        {
            await base.TransformRequestAsync(ctx, request, destination, cancel);
            request.RequestUri = new Uri(destination + Target(ctx), new UriCreationOptions { DangerousDisablePathAndQueryCanonicalization = true });

            // The tunnel and other proxies say who the visitor is. Without one it is whoever connected.
            if (!ctx.Request.Headers.ContainsKey("X-Forwarded-For") && ctx.Connection.RemoteIpAddress is { } ip)
                request.Headers.TryAddWithoutValidation("X-Forwarded-For", (ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4() : ip).ToString());
            if (!ctx.Request.Headers.ContainsKey("X-Forwarded-Proto"))
                request.Headers.TryAddWithoutValidation("X-Forwarded-Proto", ctx.Request.Scheme);
            request.Headers.Remove("X-Forwarded-Prefix");
            if (route.Path == "") return;
            request.Headers.TryAddWithoutValidation("X-Forwarded-Prefix", route.Path);
            // Pages may need their addresses adjusted, which takes readable text.
            if (IsRead(ctx) && ctx.Request.Headers.Accept.ToString().Contains("text/html")) request.Headers.Remove("Accept-Encoding");
        }

        /// <summary>The path exactly as the visitor sent it, minus the folder.</summary>
        string Target(HttpContext ctx)
        {
            var raw = ctx.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpRequestFeature>()!.RawTarget;
            var clean = raw.StartsWith('/') && !raw.Contains("/.") && !raw.Contains("%2e", StringComparison.OrdinalIgnoreCase);
            if (raw.StartsWith('/') && route.Path == "") return raw;
            if (clean && raw.StartsWith(route.Path, StringComparison.OrdinalIgnoreCase) && (raw.Length == route.Path.Length || raw[route.Path.Length] is '/' or '?'))
            {
                var rest = raw[route.Path.Length..];
                return rest.StartsWith('/') ? rest : "/" + rest;
            }
            var path = ctx.Request.Path.Value![route.Path.Length..];
            return new PathString(path.StartsWith('/') ? path : "/" + path).ToUriComponent() + ctx.Request.QueryString.ToUriComponent();
        }

        public override async ValueTask<bool> TransformResponseAsync(HttpContext ctx, HttpResponseMessage? response, CancellationToken cancel)
        {
            var copy = await base.TransformResponseAsync(ctx, response, cancel);
            if (route.Path == "" || response is null) return copy;

            var headers = ctx.Response.Headers;
            // These reach beyond the folder, into the site at the top of the hostname.
            headers.Remove("Service-Worker-Allowed");
            headers.Remove("Clear-Site-Data");
            var location = headers.Location.ToString();
            if (location.StartsWith('/') && !location.StartsWith("//") && location != route.Path && !location.StartsWith(route.Path + "/") && !location.StartsWith(route.Path + "?"))
                headers.Location = route.Path + location;

            if (!HttpMethods.IsGet(ctx.Request.Method) || response.StatusCode is HttpStatusCode.NotModified or HttpStatusCode.NoContent or HttpStatusCode.PartialContent
                || response.Content.Headers.ContentType?.MediaType != "text/html" || response.Content.Headers.ContentEncoding.Count > 0
                || response.Content.Headers.ContentType.CharSet is { } set && !set.Trim('"').Equals("utf-8", StringComparison.OrdinalIgnoreCase)
                || response.Content.Headers.ContentLength > 2 * 1024 * 1024)
                return copy;

            // The page is not the one the app made its ETag for.
            headers.ContentLength = null;
            headers.Remove(HeaderNames.ETag);
            headers.Remove(HeaderNames.LastModified);
            await using var body = await response.Content.ReadAsStreamAsync(cancel);
            using var page = new MemoryStream();
            var buffer = new byte[32 * 1024];
            int read;
            while (page.Length <= 2 * 1024 * 1024 && (read = await body.ReadAsync(buffer, cancel)) > 0) page.Write(buffer, 0, read);
            if (page.Length <= 2 * 1024 * 1024)
            {
                var html = Encoding.UTF8.GetString(page.GetBuffer(), 0, (int)page.Length);
                await ctx.Response.Body.WriteAsync(Encoding.UTF8.GetBytes(MadeForTop(html, route.Path) ? Move(html, "", route.Path) : html), cancel);
            }
            else
            {
                await ctx.Response.Body.WriteAsync(page.GetBuffer().AsMemory(0, (int)page.Length), cancel);
                await body.CopyToAsync(ctx.Response.Body, cancel);
            }
            return false;
        }
    }

    // ---- plain files ----

    record Adjusted(byte[] Bytes, EntityTagHeaderValue Tag);

    static async Task FileAsync(HttpContext ctx, Route route, string path)
    {
        if (!IsRead(ctx))
        {
            ctx.Response.Headers.Allow = "GET, HEAD";
            await SayAsync(ctx, 405, "Not possible", "This address only shows pages.");
            return;
        }
        var root = route.Folder!;
        var file = Locate(root, path);
        if (file is not null && Directory.Exists(file))
        {
            if (!path.EndsWith('/') && File.Exists(Path.Combine(file, "index.html")))
            {
                ctx.Response.Headers.CacheControl = "no-store";
                ctx.Response.Redirect(new PathString(route.Path + path + "/").ToUriComponent() + ctx.Request.QueryString.ToUriComponent());
                return;
            }
            file = Path.Combine(file, "index.html");
        }
        if (file is not null && !File.Exists(file)) file = !path.EndsWith('/') && File.Exists(file + ".html") ? file + ".html" : null;

        var fallback = false;
        if (file is null)
        {
            // An address inside a single-page app has no file; the page itself works out what to show.
            // A missing picture or script stays missing.
            var isPage = path.LastIndexOf('/') is var slash && !path[(slash + 1)..].Contains('.') && WantsPage(ctx);
            file = Path.Combine(root, route.Page && isPage ? "index.html" : "404.html");
            fallback = route.Page && isPage;
            if (!fallback) ctx.Response.StatusCode = 404;
            if (!File.Exists(file))
            {
                await SayAsync(ctx, 404, "Nothing here", "There is no page at this address.");
                return;
            }
        }

        var headers = ctx.Response.Headers;
        headers.XContentTypeOptions = "nosniff";
        // Build tools put a fingerprint in the name of files whose content never changes. The rest is checked every time.
        headers.CacheControl = route.Built && HashedName().IsMatch(Path.GetFileName(file)) ? "public, max-age=31536000, immutable" : "no-cache";
        var type = Types.TryGetContentType(file, out var known) ? known : "application/octet-stream";
        if (type.StartsWith("text/") || type is "application/json" or "image/svg+xml") type += "; charset=utf-8";

        var info = new FileInfo(file);
        var moved = route.BuiltFor is not null && route.BuiltFor != route.Path;
        Adjusted? page = null;
        if ((fallback || moved) && info.Extension is ".html" or ".css" && info.Length < 5 * 1024 * 1024)
        {
            var key = (file, info.LastWriteTimeUtc, moved ? route.BuiltFor : null, route.Path, fallback);
            if (!Pages.TryGetValue(key, out page))
            {
                var text = await File.ReadAllTextAsync(file);
                if (moved) text = info.Extension == ".css" ? MoveStyles(text, route.BuiltFor!, route.Path) : Move(text, route.BuiltFor!, route.Path);
                if (fallback) text = WithBase(text, route.Path + "/");
                var bytes = Encoding.UTF8.GetBytes(text);
                page = new Adjusted(bytes, new EntityTagHeaderValue($"\"{Convert.ToHexString(SHA256.HashData(bytes))[..20]}\""));
                if (Pages.Count > 300) Pages.Clear();
                Pages[key] = page;
            }
        }
        if (ctx.Response.StatusCode == 404)
        {
            // The results below would turn it into a 200 or 304.
            ctx.Response.ContentType = type;
            if (HttpMethods.IsHead(ctx.Request.Method)) return;
            if (page is not null) await ctx.Response.Body.WriteAsync(page.Bytes);
            else await ctx.Response.SendFileAsync(file);
            return;
        }
        var result = page is not null
            ? Results.Bytes(page.Bytes, type, entityTag: page.Tag)
            : Results.File(file, type, lastModified: info.LastWriteTimeUtc,
                entityTag: new EntityTagHeaderValue($"\"{info.LastWriteTimeUtc.Ticks:x}-{info.Length:x}\""), enableRangeProcessing: true);
        await result.ExecuteAsync(ctx);
    }

    /// <summary>The file or folder behind a path, or null when it is hidden or outside the site.</summary>
    static string? Locate(string root, string path)
    {
        var parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        for (var i = 0; i < parts.Length; i++)
            if (parts[i].StartsWith('.') && !(i == 0 && parts[i] == ".well-known") || parts[i].IndexOfAny(['\\', '\0']) >= 0) return null;
        var full = Path.GetFullPath(Path.Combine([root, .. parts]));
        return full == root || full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.Ordinal) ? full : null;
    }

    // ---- moving pages to another folder ----

    /// <summary>True when a page asks for its own files from the top of the hostname.</summary>
    static bool MadeForTop(string html, string folder)
    {
        if (Package.BaseTag().Match(html) is { Success: true } b) return b.Groups[2].Value == "/";
        return TopReference().Matches(html).Any(m => m.Groups[1].Value != folder && !m.Groups[1].Value.StartsWith(folder + "/"));
    }

    static string Move(string html, string from, string to)
    {
        html = Package.BaseTag().Replace(html, m => m.Groups[1].Value + Moved(m.Groups[2].Value, from, to));
        return Tag().Replace(html, tag => Reference().Replace(tag.Value, m => m.Groups[1].Value + (
            m.Groups[1].Value.Contains("srcset", StringComparison.OrdinalIgnoreCase)
                ? string.Join(",", m.Groups[2].Value.Split(',').Select(part => part[..^part.TrimStart().Length] + Moved(part.TrimStart(), from, to)))
                : Moved(m.Groups[2].Value, from, to))));
    }

    static string MoveStyles(string css, string from, string to) =>
        StyleReference().Replace(css, m => m.Groups[1].Value + Moved(m.Groups[2].Value, from, to));

    static string Moved(string address, string from, string to) =>
        !address.StartsWith('/') || address.StartsWith("//") || from == "" && (address == to || address.StartsWith(to + "/") && to != "") ? address
        : address == from ? to + "/"
        : address.StartsWith(from + "/") ? to + address[from.Length..]
        : address;

    static string WithBase(string html, string address) =>
        Package.BaseTag().IsMatch(html) ? html : HeadTag().Replace(html, m => m.Value + $"<base href=\"{address}\">", 1);

    [GeneratedRegex("""<(?:script|link|img|source)\b[^>]*?\s(?:src|href)\s*=\s*["']?(/(?!/)[^"'\s>]*)""", RegexOptions.IgnoreCase)] private static partial Regex TopReference();
    [GeneratedRegex("""<(?!base\b)[a-z][^>]*>""", RegexOptions.IgnoreCase)] private static partial Regex Tag();
    [GeneratedRegex("""(\s(?:src|href|action|poster)\s*=\s*["']?|\ssrcset\s*=\s*["'])((?<=srcset\s*=\s*["'])[^"']*|/(?!/)[^"'\s>]*)""", RegexOptions.IgnoreCase)] private static partial Regex Reference();
    [GeneratedRegex("""(url\(\s*["']?)(/(?!/)[^"')\s]*)""", RegexOptions.IgnoreCase)] private static partial Regex StyleReference();
    [GeneratedRegex(@"<head\b[^>]*>", RegexOptions.IgnoreCase)] private static partial Regex HeadTag();
    [GeneratedRegex(@"[.\-](?=[A-Za-z0-9_\-]*[0-9A-Z])[A-Za-z0-9_\-]{8,}\.(?:js|css|mjs|woff2?)$")] private static partial Regex HashedName();

    // ---- the router's own few words ----

    static async Task SayAsync(HttpContext ctx, int status, string title, string text)
    {
        ctx.Response.StatusCode = status;
        ctx.Response.Headers.CacheControl = "no-store";
        if (!ctx.Request.Headers.Accept.ToString().Contains("text/html"))
        {
            ctx.Response.ContentType = "text/plain; charset=utf-8";
            await ctx.Response.WriteAsync(text + "\n");
            return;
        }
        ctx.Response.ContentType = "text/html; charset=utf-8";
        await ctx.Response.WriteAsync(
            $$"""
            <!doctype html><html lang="en"><meta charset="utf-8"><meta name="viewport" content="width=device-width, initial-scale=1"><title>{{title}}</title>
            <style>:root{color-scheme:light dark}body{font:17px/1.5 system-ui,sans-serif;margin:18vh auto 0;max-width:26rem;padding:0 1.5rem}h1{font-size:1.4rem;margin:0 0 .3rem}p{margin:0;opacity:.75}</style>
            <h1>{{title}}</h1><p>{{text}}</p></html>
            """);
    }

    static FileExtensionContentTypeProvider MoreTypes()
    {
        var types = new FileExtensionContentTypeProvider();
        types.Mappings[".mjs"] = "text/javascript";
        types.Mappings[".avif"] = "image/avif";
        types.Mappings[".webmanifest"] = "application/manifest+json";
        types.Mappings[".glb"] = "model/gltf-binary";
        types.Mappings[".dat"] = types.Mappings[".blat"] = "application/octet-stream";
        return types;
    }
}
