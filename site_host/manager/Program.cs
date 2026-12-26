using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Http.Features;

// Site Host.
//
// Two processes run from this one program. Without arguments it is the host: it keeps the sites, the
// databases and the tunnel running and serves the panel, on the ingress port only, which Home Assistant
// reaches through its authenticated proxy. With "router" it is the part that visitors reach, see Router.cs.

if (args is ["router"]) { await Router.RunAsync(); return; }

const long MaxUploadBytes = 200L * 1024 * 1024;

var builder = WebApplication.CreateBuilder(args);

var ingressPort = int.Parse(Environment.GetEnvironmentVariable("INGRESS_PORT") ?? "8099");
builder.WebHost.ConfigureKestrel(k =>
{
    k.ListenAnyIP(ingressPort);
    k.Limits.MaxRequestBodySize = MaxUploadBytes;
});
builder.Logging.AddFilter("Microsoft", LogLevel.Warning);
builder.Services.Configure<FormOptions>(o => o.MultipartBodyLengthLimit = MaxUploadBytes);
builder.Services.Configure<HostOptions>(o => o.ShutdownTimeout = TimeSpan.FromSeconds(50));
builder.Services.AddSingleton<SiteHost>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<SiteHost>());

var app = builder.Build();

// Only the Supervisor's ingress proxy may talk to the panel. Uploading a site means running its
// code, so this must not be reachable any other way, and not from the sites themselves either.
var allowedIps = (Environment.GetEnvironmentVariable("ALLOWED_IPS") ?? "172.30.32.2")
    .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
    .Select(IPAddress.Parse)
    .ToHashSet();

app.Use(async (ctx, next) =>
{
    var ip = ctx.Connection.RemoteIpAddress;
    if (ip is { IsIPv4MappedToIPv6: true }) ip = ip.MapToIPv4();
    // The Supervisor lets only administrators in (panel_admin) and newer versions also tell who it is.
    // It replaces these headers when a browser sends them itself.
    var groups = ctx.Request.Headers["X-Remote-User-Groups"].ToString();
    // A page on another site can make a browser send a form here, but not with a header of its own.
    var foreign = !HttpMethods.IsGet(ctx.Request.Method) && ctx.Request.Headers["X-Site-Host"] != "panel";
    if (ip is null || !allowedIps.Contains(ip) || groups != "" && !groups.Split(',').Contains("system-admin") || foreign)
    {
        ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
        return;
    }
    var headers = ctx.Response.Headers;
    headers.ContentSecurityPolicy = "default-src 'none'; script-src 'self'; style-src 'self'; img-src 'self' data:; connect-src 'self'; form-action 'none'; base-uri 'none'; frame-ancestors 'self'";
    headers.XContentTypeOptions = "nosniff";
    headers["Referrer-Policy"] = "no-referrer";
    headers.CacheControl = "no-cache";
    try { await next(); }
    catch (Exception e) when (e is SiteException or JsonException or BadHttpRequestException or Npgsql.NpgsqlException && !ctx.Response.HasStarted)
    {
        ctx.Response.StatusCode = StatusCodes.Status400BadRequest;
        await ctx.Response.WriteAsJsonAsync(new { error = e.Message, code = (e as SiteException)?.Code });
    }
});

app.UseDefaultFiles();
app.UseStaticFiles();

app.MapGet("/health", () => Results.Ok(new { status = "ok" }));

app.MapGet("/api/overview", (SiteHost host) => host.Overview());
app.MapGet("/api/log", (long? after, SiteHost host) => host.Log.After(after ?? 0));

// ---- sites ----

app.MapPost("/api/sites", (NewSite request, SiteHost host) => host.AddSiteAsync(request));
app.MapGet("/api/address", (string? host, string? path, string? site, SiteHost sites) => sites.CheckAddress(host, path, site));

var site = app.MapGroup("/api/sites/{id}");
site.MapGet("/log", (string id, long? after, SiteHost host) => host.Runner(id).Log.After(after ?? 0));
site.MapPost("/upload", async (string id, IFormFile? file, bool? otherKind, SiteHost host) =>
{
    if (file is null || file.Length == 0) throw new SiteException("No file was uploaded.");
    await using var stream = file.OpenReadStream();
    await host.Runner(id).DeployAsync(stream, Path.GetFileName(file.FileName), otherKind == true);
    return Results.NoContent();
}).DisableAntiforgery();
site.MapPost("/start", (string id, SiteHost host) => Done(host.Runner(id).StartAsync(byUser: true)));
site.MapPost("/stop", (string id, SiteHost host) => Done(host.Runner(id).StopAsync()));
site.MapPost("/restart", (string id, SiteHost host) => Done(host.Runner(id).RestartAsync()));
site.MapPost("/rollback", (string id, SiteHost host) => Done(host.Runner(id).RollbackAsync()));
site.MapPost("/rename", (string id, NameRequest q, SiteHost host) => { host.RenameSite(id, q.Name); return Results.NoContent(); });
site.MapPost("/remove", (string id, NameRequest q, SiteHost host) => Done(host.RemoveSiteAsync(id, q.Name)));
site.MapPost("/fallback", (string id, NameRequest q, SiteHost host) => { host.SetFallback(id, q.Name); return Results.NoContent(); });
site.MapPost("/settings", (string id, SettingsRequest q, SiteHost host) => Done(host.Runner(id).SaveSettingsAsync(q.Text ?? "", q.Remove)));
site.MapPost("/databases", (string id, DatabaseLink[] links, SiteHost host) => Done(host.SetDatabasesAsync(id, links)));
site.MapPost("/addresses", (string id, AddressRequest q, SiteHost host) => Done(host.AddAddressAsync(id, q)));
site.MapPost("/addresses/remove", (string id, AddressRequest q, SiteHost host) => Done(host.RemoveAddressAsync(id, q)));

// ---- databases ----

app.MapPost("/api/databases", async (NameRequest q, SiteHost host) => new { id = await host.AddDatabaseAsync(q.Name) });

var database = app.MapGroup("/api/databases/{id}");
database.MapPost("/rename", (string id, NameRequest q, SiteHost host) => Done(host.RenameDatabaseAsync(id, q.Name)));
database.MapPost("/remove", (string id, NameRequest q, SiteHost host) => Done(host.RemoveDatabaseAsync(id, q.Name)));
database.MapGet("/export", async (string id, SiteHost host) =>
{
    var path = await host.ExportAsync(id);
    var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None, 81920, FileOptions.DeleteOnClose);
    return Results.File(stream, "application/sql", $"{host.Store.Now.Database(id).Name}-{DateTime.Now:yyyyMMdd-HHmmss}.sql");
});
database.MapPost("/import", async (string id, IFormFile? file, SiteHost host) =>
{
    if (file is null || file.Length == 0) throw new SiteException("No file was uploaded.");
    await using var stream = file.OpenReadStream();
    await host.ImportAsync(id, stream);
    return Results.NoContent();
}).DisableAntiforgery();
database.MapGet("/copies/{name}", (string id, string name, SiteHost host) => Results.File(host.CopyFile(id, name), "application/sql", name));
database.MapPost("/copies/restore", (string id, NameRequest q, SiteHost host) => Done(host.RestoreCopyAsync(id, q.Name)));

database.MapGet("/tables", (string id, SiteHost host) => host.Browser.TablesAsync(host.Store.Now.Database(id)));
database.MapPost("/rows", (string id, RowsRequest q, SiteHost host) => host.Browser.RowsAsync(host.Store.Now.Database(id), q));
database.MapPost("/cell", (string id, CellRequest q, SiteHost host) => host.Browser.CellAsync(host.Store.Now.Database(id), q));
database.MapPost("/cell/update", (string id, CellRequest q, SiteHost host) => host.Browser.UpdateAsync(host.Store.Now.Database(id), q));
database.MapPost("/rows/add", (string id, InsertRequest q, SiteHost host) => host.Browser.InsertAsync(host.Store.Now.Database(id), q));
database.MapPost("/rows/delete", (string id, DeleteRowsRequest q, SiteHost host) => host.Browser.DeleteAsync(host.Store.Now.Database(id), q));

// ---- Cloudflare ----

app.MapPost("/api/cloudflare/login", (SiteHost host) => Done(host.Cloudflare.BeginLoginAsync()));
app.MapPost("/api/cloudflare/publish", (AddressRequest q, SiteHost host) => Done(host.PublishAsync(q.Host, q.OverwriteDns)));
app.MapPost("/api/cloudflare/disconnect", (SiteHost host) => Done(host.Cloudflare.DisconnectAsync()));

app.Run();

static async Task<IResult> Done(Task work) { await work; return Results.NoContent(); }

record NameRequest(string? Name);
record SettingsRequest(string? Text, string? Remove);
record AddressRequest(string? Host, string? Path, bool Force, bool OverwriteDns);
record NewSite(string? Name, string? Host, string? Path, bool Force, bool OverwriteDns, string? Database);
