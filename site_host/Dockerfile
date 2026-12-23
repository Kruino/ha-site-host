# Built on the device by the Home Assistant Supervisor. Both images are multi-arch.
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY manager/ ./
RUN dotnet publish -c Release -o /out --nologo

FROM mcr.microsoft.com/dotnet/aspnet:10.0

# PostgreSQL runs next to the site inside this container. Its data lives in /data/postgres.
RUN apt-get update \
    && apt-get install -y --no-install-recommends postgresql postgresql-client util-linux curl ca-certificates \
    && rm -rf /var/lib/apt/lists/*

# cloudflared publishes the site through a Cloudflare Tunnel, set up from the panel.
RUN curl -fsSL -o /tmp/cloudflared.deb \
      "https://github.com/cloudflare/cloudflared/releases/latest/download/cloudflared-linux-$(dpkg --print-architecture).deb" \
    && dpkg -i /tmp/cloudflared.deb \
    && rm /tmp/cloudflared.deb

WORKDIR /manager
COPY --from=build /out ./

# 8099: admin panel (Home Assistant ingress only). 8080: the uploaded website.
ENV INGRESS_PORT=8099 \
    SITE_PORT=8080 \
    DOTNET_gcServer=0
EXPOSE 8080 8099

ENTRYPOINT ["dotnet", "Manager.dll"]
