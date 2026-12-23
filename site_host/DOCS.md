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
- the Cloudflare tunnel credentials

The app is stopped while a backup is taken (`backup: cold`), so the database is
copied after a clean shutdown. The site is offline for that moment. Restoring
the backup brings back the site and the database together.

## Making the site public (Cloudflare)

The **Public address (Cloudflare)** section of the panel sets up a Cloudflare
Tunnel for the site. You need a domain whose DNS is managed by Cloudflare. No
ports are opened on your router.

1. Select **Connect to Cloudflare**, then **Open Cloudflare to authorize**. Sign
   in and choose the domain to use. The panel continues by itself.
2. Enter the address for the site, for example `site.example.com`, and select
   **Publish**. The app creates a tunnel named `site-host-xxxxxx`, creates the
   DNS record and starts the tunnel.

If a DNS record with that name already exists, publishing fails rather than
replacing it. Tick **Replace an existing DNS record with this name** only if you
are sure the name is not used for something else.

**Change address** points a new name at the site; the old DNS record is left in
place for you to remove in the Cloudflare dashboard. **Disconnect from
Cloudflare** deletes the tunnel and forgets the account, and also leaves the DNS
record in place.

The tunnel serves only the hosted site. It does not expose Home Assistant, and
it is independent of the separate Cloudflared app if you use that as well.

### Using your own tunnel or proxy instead

The site is also served on port 8080 of the Home Assistant machine, so you can
point any tunnel or reverse proxy at `http://<home-assistant-ip>:8080`. If port
8080 is taken, change the host port under the app's **Configuration > Network**.

## Security

- Uploading a site means running its code on your Home Assistant machine. The
  panel is limited to Home Assistant administrators and is only reachable
  through Home Assistant; it is never served on the public port.
- Connecting to Cloudflare stores a certificate for the chosen domain in the
  app's data folder (and so in your backups). It allows managing tunnels and DNS
  records for that domain, so treat backups of this app as sensitive.
- Whatever you upload is public once it has a public address. Add
  authentication to anything that should not be.

## Updating the app

A future version of this app may ship a newer major version of PostgreSQL. The
app then refuses to start the database and says so in the log, instead of
risking the data; the data needs a dump and restore to move across.
