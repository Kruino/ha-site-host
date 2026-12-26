# Site Host

Site Host runs as many websites, ASP.NET apps and PostgreSQL databases as your
device has room for. Every site has its own address, files, settings, log and
versions, and every app runs as its own program: one that crashes, or is being
updated, does not touch the others.

## Add a site

Example: put a website at `example.com/luckywheel`.

1. Open **Site Host** in the sidebar and select **Add site**.
2. Give it a name, such as `Lucky wheel`.
3. Choose the address. Either **A folder on a site you have**: pick `example.com`
   and type `luckywheel`. Or **An address of its own**, such as
   `luckywheel.example.com`.
4. Choose the zip and select **Add site**.

With Cloudflare connected, the address works right away.

### A folder or an address of its own?

Both are equally easy. The difference is what the pages can reach.

A browser treats everything on one hostname as one site. Pages at
`example.com/luckywheel` can therefore read everything `example.com` keeps in a
visitor's browser, **including sign-ins kept in localStorage**. Use a folder only
for sites you trust as much as the main site. A site with an address of its own
cannot read any of that. The panel shows this next to the choice.

A folder takes that part of the hostname from the main site. The panel asks
first when the main site has a page, file or API address there itself.

## What to upload

A zip, 200 MB at most. Site Host sees by itself what is in it.

**A website**: the finished build, so the folder that has `index.html` in it
(often called `dist`, `build` or `browser`), not the source code. A single
`.html` file works too.

**An ASP.NET app or API**: the output of

```bash
dotnet publish -c Release -o publish
```

Publish without a runtime identifier (no `-r`), so it runs on any processor. A
frontend goes in the `wwwroot` folder of the same output. The zip must hold one
`*.runtimeconfig.json` with the `.dll` of the same name. Apps run on .NET 10;
apps built for older versions run on it as well.

A new version of an app only takes over once it answers. If it does not do so
within 60 seconds, it is dropped and the version before keeps running. **Go back
to the version before** swaps the two.

### Websites in a folder

Plain HTML, and sites that use `<base href>` such as Angular, work in a folder
as they are: addresses in the pages are adjusted while they are sent.

Some tools write the address into the scripts while building. Those have to be
built for the folder. The panel tells you when an upload was not, and what to type:

| Built with | Build it with |
| --- | --- |
| Vite | `npx vite build --base=/luckywheel/` |
| Create React App | `PUBLIC_URL=/luckywheel npm run build` |
| Next.js | `basePath: "/luckywheel"` in `next.config` |
| Nuxt | `NUXT_APP_BASE_URL=/luckywheel/ npm run generate` |
| SvelteKit | `paths: { base: "/luckywheel" }` under `kit` in `svelte.config.js` |
| Astro | `npx astro build --base /luckywheel` |

**Unknown pages** on the page of a website decides what a visitor gets at an
address without a file: the start page, for apps with their own routes, or "not
found". By itself it chooses the start page for single-page apps.

### ASP.NET apps in a folder

An app at `example.com/scores` gets a request for `/scores/list` as `/list`, with
`PathBase` set to `/scores`. Links made with `Url.Action`, `LinkGenerator` or
`~/` are right by themselves. Addresses typed by hand as `/list` are not.
Web sockets and server-sent events work.

## What an app gets

| Environment variable | Value |
| --- | --- |
| `ASPNETCORE_HTTP_PORTS` | The port to listen on. ASP.NET does this by itself; do not set a port in the code |
| `ConnectionStrings__Default` | The linked database, when there is one |
| `DATA_DIR` | A folder for files that must survive new uploads |
| `ASPNETCORE_ENVIRONMENT` | `Production` |

Do not redirect to HTTPS in the app: Cloudflare or your proxy takes care of
HTTPS and talks plain HTTP to Site Host.

An app that stops by itself is started again after 5 seconds. After 5 quick
crashes in a row it is left off, and its log says why.

### Settings

Settings are environment variables: secrets and options that should not be in
the zip. Enter `NAME=value`, one per line. ASP.NET reads `Section__Key` as
`Section:Key`, and the panel accepts both. Saving restarts the app.

Values are never shown again, only their names.

## Databases

Select **Add database**, then link it to a site under **Databases** on the page
of that site. Read it in the app with:

```csharp
var connectionString = builder.Configuration.GetConnectionString("Default");
```

A site can use several databases, each under a name of its own, and several
sites can share one. PostgreSQL 16 runs inside Site Host and cannot be reached
from your network. Every database has its own login that opens no other database,
so one site cannot read the data of another.

Let the app make its own tables, for example with EF Core migrations.

### Look at and change data

Select a database, then a table. You can search, sort by a column and page
through the rows.

- **Change a value**: select the cell, type, press Enter. Esc leaves it as it
  was. **Undo** is offered right after.
- **Add row**: fields you leave empty get their default.
- **Delete rows**: tick them. You are asked first.

If a value was changed by somebody else in the meantime, your change is refused
instead of overwriting it. Tables without a primary key, and views, can only be
looked at. Binary columns only show their size.

### Export and import

**Export** downloads everything as an SQL file. **Import** replaces everything in
the database with such a file. A file that cannot be loaded changes nothing. The
database as it was is kept on the device; the last three copies can be downloaded
or put back from the same page.

Renaming a database restarts the sites that use it. A database that is still
linked to a site cannot be deleted.

Going back to an older version of an app does not change its database.

## Make sites public with Cloudflare

You need a domain whose DNS is at Cloudflare. No ports are opened on your router.

1. On the **Overview** page select **Connect to Cloudflare**, then **Open
   Cloudflare**. Sign in and choose the domain. The panel continues by itself.
2. Every address you add from then on is published by itself. Addresses you
   added before have a **Publish** button.

If the name already has a DNS record, you are asked before it is replaced. Say
yes only when the name is not used for something else.

Cloudflare's free certificate covers `example.com` and `name.example.com`, but
not `deeper.name.example.com`. Uploads by visitors are limited to 100 MB on the
free plan.

Removing an address stops it here but leaves the DNS record at Cloudflare for you
to remove. **Disconnect** deletes the tunnel and forgets the account. The tunnel
serves only the hosted sites, never Home Assistant.

### With your own tunnel or proxy

All sites are also served on port 8080 of the Home Assistant machine. Point your
proxy there and keep the original `Host` header, because it decides which site
answers. The site with the address **Any other name on port 8080** answers names
that belong to no site, on your home network only. If port 8080 is taken, change
it under the app's **Configuration > Network**.

## Backups

Everything is in the app's data folder, which Home Assistant includes in its
backups: all sites with their previous versions, files and settings, all
databases and the Cloudflare tunnel. The app stops while a backup is made, so
the databases are copied after a clean stop. The sites are offline for that moment.

Backups hold secret settings, database passwords and the key to your Cloudflare
DNS. Keep them safe.

## Security

- The panel is only reachable through Home Assistant and only for administrators.
  It is never served on the public port.
- An uploaded app is a program that runs on your device. Each one runs as a user
  of its own without extra rights, cannot read the files, settings or databases
  of the others, and gets no access to Home Assistant from Site Host. It can use
  your network, so upload only apps you trust.
- Whatever has a public address can be seen by anyone. Add a sign-in to
  anything that should not be.

## Updating from version 1

Your site, settings, database, previous version and Cloudflare tunnel are taken
over as they are and become **Main site**. Nothing is moved or rebuilt, and an
update that is interrupted continues at the next start.

What is different for your app:

- It listens on another port, given in `ASPNETCORE_HTTP_PORTS`. Only an app with
  a fixed port in its code notices.
- The database now needs a password, which is part of the connection string.
- It runs as a user of its own and can write only in `DATA_DIR` and its own home
  and temporary folders.

Make a Home Assistant backup before the update. To go back to version 1, restore
that backup.

A later version may bring a newer PostgreSQL. Site Host then refuses to start the
databases and says so in the log, instead of risking the data.
