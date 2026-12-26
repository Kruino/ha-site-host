# Site Host for Home Assistant

A Home Assistant app (add-on) that hosts your websites, ASP.NET apps and
PostgreSQL databases on your Home Assistant machine. You add sites, upload new
versions, look at the data and set up public Cloudflare addresses from a panel
inside Home Assistant.

## Install

1. In Home Assistant go to **Settings > Apps** and select **Install app**.
2. In the top-right menu select **Repositories**, enter this repository's URL
   and select **Add**.
3. Find **Site Host** in the store, **Install** it, then **Start** it.
   The first install takes a few minutes because the image is built on your device.
4. Open **Site Host** in the sidebar and select **Add site**.

See [site_host/DOCS.md](site_host/DOCS.md) for how to build the zip, choose an
address, use databases, make sites public through Cloudflare, and how backups work.

Works on `aarch64` (Raspberry Pi 4/5) and `amd64`. Requires Home Assistant OS
or Supervised.
