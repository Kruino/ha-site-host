# Site Host

Runs your websites, ASP.NET apps and PostgreSQL databases on your Home Assistant
machine, each managed on its own from the **Site Host** panel.

- Put a site in a folder such as `example.com/luckywheel` or on an address of its own.
- Upload a zip. The version before is kept, so you can go back.
- Every app runs separately: one that crashes or is updated does not touch the others.
- Make databases, and look at and change their rows in the panel.
- Sites become public through a Cloudflare Tunnel that the panel sets up for you.
- Only administrators can open the panel, and only through Home Assistant.
- Everything is part of Home Assistant backups.
