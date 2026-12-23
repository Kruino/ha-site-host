# Site Host

Hosts an ASP.NET API + frontend website with a PostgreSQL database on your Home
Assistant machine. Upload new versions from the **Site Host** panel; the
previous version is kept so you can go back.

- Give the site a public address from the panel: it sets up a Cloudflare Tunnel for you.
- The website is also served on port 8080 for your own tunnel or reverse proxy.
- The upload panel is only reachable through Home Assistant, by administrators.
- The site and its database are included in Home Assistant backups.
