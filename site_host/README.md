# Site Host

Hosts an ASP.NET API + frontend website with a PostgreSQL database on your Home
Assistant machine. Upload new versions from the **Site Host** panel; the
previous version is kept so you can go back.

- The website is served on port 8080. Point a Cloudflare tunnel (or reverse proxy) at it.
- The upload panel is only reachable through Home Assistant, by administrators.
- The site and its database are included in Home Assistant backups.
