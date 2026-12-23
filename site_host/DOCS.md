# Site Host

## What you upload

A zip of a published ASP.NET app, with the built frontend in `wwwroot`:

```bash
dotnet publish -c Release -o publish
# copy your built frontend (for example Vite's dist/) into publish/wwwroot
cd publish && zip -r ../site.zip .
```

Publish without a runtime identifier (no `-r`), so the output runs on any CPU.
The zip must contain exactly one `*.runtimeconfig.json` with its matching `.dll`.
The app runs on the .NET 10 runtime; apps built for older versions roll forward.

Open **Site Host** in the Home Assistant sidebar, choose the zip and select
**Upload and start**. If the new version does not start listening within 30
seconds it is discarded and the previous version keeps running. **Go back to
previous version** swaps to the version before the last upload. Upload limit: 200 MB.

## What your site gets

| Environment variable | Value |
| --- | --- |
| `ASPNETCORE_HTTP_PORTS` | `8080`, the port the site must listen on (the ASP.NET default) |
| `ConnectionStrings__Default` | Connection string for the PostgreSQL database |
| `DATA_DIR` | A folder for files that must survive new uploads |
| `ASPNETCORE_ENVIRONMENT` | `Production` |

Do not redirect to HTTPS in the app: a tunnel or proxy terminates TLS and talks
plain HTTP to port 8080.

## Database

PostgreSQL 16 runs inside the app. It has one database, `site`, owned by the
role `site`. Read the connection string in your app with:

```csharp
var connectionString = builder.Configuration.GetConnectionString("Default");
```

The database listens only inside the app's container. It is not reachable from
your network or the internet, which is why it needs no password. Create your
tables from the app (for example with EF Core migrations at startup).

The database is kept when you upload a new version of the site or go back to a
previous one, so a previous version runs against the current database.

## Backups

Everything is stored in the app's data folder, which Home Assistant includes in
its backups (full backups, and partial backups that include this app):

- the uploaded site and the previous version
- the PostgreSQL database
- the `DATA_DIR` folder

The app is stopped while a backup is taken (`backup: cold`), so the database is
copied after a clean shutdown. The site is offline for that moment. Restoring
the backup brings back the site and the database together.

## Publishing through a Cloudflare tunnel

With the Cloudflared app, add the site as an additional host and leave Home
Assistant itself out if you only want the site public:

```yaml
additional_hosts:
  - hostname: site.example.com
    service: http://<home-assistant-ip>:8080
```

If your tunnel is managed in the Cloudflare Zero Trust dashboard, add the public
hostname there instead, with the same service URL.

If port 8080 is taken, change the host port under the app's **Configuration >
Network** and use that port in the service URL.

## Security

- Uploading a site means running its code on your Home Assistant machine. The
  panel is limited to Home Assistant administrators and is only reachable
  through Home Assistant; it is never served on the public port.
- Whatever you upload is public once a tunnel points at port 8080. Add
  authentication to anything that should not be.

## Updating the app

A future version of this app may ship a newer major version of PostgreSQL. The
app then refuses to start the database and says so in the log, instead of
risking the data; the data needs a dump and restore to move across.
