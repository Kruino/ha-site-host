# Site Host for Home Assistant

A Home Assistant app (add-on) that hosts a website on your Home Assistant
machine: an ASP.NET API with its frontend, plus a PostgreSQL database. You
upload new versions of the site and set up its public Cloudflare address from a
panel inside Home Assistant.

## Install

1. In Home Assistant go to **Settings > Apps** and select **Install app**.
2. In the top-right menu select **Repositories**, enter this repository's URL
   and select **Add**.
3. Find **Site Host** in the store, **Install** it, then **Start** it.
   The first install takes a few minutes because the image is built on your device.
4. Open **Site Host** in the sidebar and upload your site.

See [site_host/DOCS.md](site_host/DOCS.md) for how to build the zip, use the
database, give the site a public address through Cloudflare, and how backups work.

Works on `aarch64` (Raspberry Pi 4/5) and `amd64`. Requires Home Assistant OS
or Supervised.
