# Built on the device by the Home Assistant Supervisor. Both images are multi-arch.
FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY manager/ manager/
COPY hook/ hook/
RUN dotnet publish manager -c Release -o /out --nologo \
    && dotnet publish hook -c Release -o /out/hook --nologo

FROM mcr.microsoft.com/dotnet/aspnet:10.0

# PostgreSQL runs next to the sites inside this container. Its data lives in /data/postgres.
# util-linux has setpriv and choom, which start every site as a user of its own.
RUN apt-get update \
    && apt-get install -y --no-install-recommends postgresql postgresql-client util-linux curl ca-certificates \
    && rm -rf /var/lib/apt/lists/*

# cloudflared publishes the sites through a Cloudflare Tunnel, set up from the panel.
RUN curl -fsSL -o /tmp/cloudflared.deb \
      "https://github.com/cloudflare/cloudflared/releases/latest/download/cloudflared-linux-$(dpkg --print-architecture).deb" \
    && dpkg -i /tmp/cloudflared.deb \
    && rm /tmp/cloudflared.deb

WORKDIR /manager
COPY --from=build /out ./

# 8099: admin panel (Home Assistant ingress only). 8080: the hosted sites.
# Uploads wait in /data, because the container's own disk space can be small.
ENV INGRESS_PORT=8099 \
    SITE_PORT=8080 \
    ASPNETCORE_TEMP=/data/tmp \
    DOTNET_gcServer=0
EXPOSE 8080 8099

ENTRYPOINT ["dotnet", "Manager.dll"]
