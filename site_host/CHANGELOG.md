# Changelog

## 2.0.2

- Fixed: next to the Home Assistant sidebar, texts on the overview ran over each other and a site's page scrolled sideways.

## 2.0.1

- Fixed: sites could not be reached under Home Assistant, because the program that takes in visitors did not start there.

## 2.0.0

- Several sites: each has its own address, upload, versions, settings, log, and start and stop.
- Addresses: a folder such as `example.com/luckywheel`, or a hostname of its own. The panel warns when a folder is in use, or when a build will not work there.
- Several ASP.NET apps at once, each as a program and user of its own. One that crashes or is updated does not touch the others.
- Websites of plain files, without an ASP.NET app.
- Several databases, each with a login of its own. Export, import and rename them, and put back a copy from before an import.
- Look at tables in the panel: search, sort, change a value, add and delete rows.
- New panel, also for phones.
- PostgreSQL is started again when it stops by itself, and starts after a power cut that left its lock files empty.

Your existing site, settings, database, previous version and Cloudflare tunnel are taken over as **Main site**. Make a Home Assistant backup first: going back to version 1 means restoring it.

Different for your app: it listens on the port in `ASPNETCORE_HTTP_PORTS` instead of always 8080, and the database needs the password in the connection string. Only apps that have these fixed in their code notice.

## 1.2.0

- Settings: environment variables for the site, entered in the panel.
- Database: download a backup, or replace the database with a SQL dump.
- Cloudflare: several public addresses for the same site.

## 1.1.0

- Set up a public address from the panel: the app creates and runs its own Cloudflare Tunnel.

## 1.0.0

- First version: upload an ASP.NET site from the panel, PostgreSQL database, rollback to the previous version.
