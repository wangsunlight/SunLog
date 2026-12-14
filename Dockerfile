# =============================================================================
# Stage 1: Build Vue 3 + TypeScript + Tailwind + ECharts Console
# =============================================================================
FROM node:22-alpine AS web-build
WORKDIR /src/web
COPY web/package.json web/package-lock.json* ./
RUN npm ci --no-audit --no-fund || npm install --no-audit --no-fund
COPY web/ ./
RUN mkdir -p /src/src/SunLog.Server/wwwroot && npm run build

# =============================================================================
# Stage 2: Build .NET 10 SunLog.Server
# =============================================================================
FROM mcr.microsoft.com/dotnet/sdk:10.0-alpine AS dotnet-build
WORKDIR /src
COPY Directory.Build.props Directory.Packages.props ./
COPY src/ src/
RUN rm -rf ./src/SunLog.Server/wwwroot
COPY --from=web-build /src/src/SunLog.Server/wwwroot ./src/SunLog.Server/wwwroot

RUN dotnet restore src/SunLog.Server/SunLog.Server.csproj
RUN dotnet publish src/SunLog.Server/SunLog.Server.csproj -c Release -o /app/publish --no-restore

# =============================================================================
# Stage 3: Minimal Non-Root Alpine Runtime Image
# =============================================================================
FROM mcr.microsoft.com/dotnet/aspnet:10.0-alpine AS runtime
WORKDIR /app

RUN apk add --no-cache icu-libs curl su-exec \
    && mkdir -p /app/data/wal \
    && chown -R $APP_UID:$APP_UID /app/data \
    && printf '#!/bin/sh\nset -e\nif [ "$(id -u)" = "0" ]; then\n  mkdir -p /app/data/wal\n  chown -R "${APP_UID:-1654}:${APP_UID:-1654}" /app/data\n  exec su-exec "${APP_UID:-1654}:${APP_UID:-1654}" "$@"\nfi\nexec "$@"\n' > /usr/local/bin/docker-entrypoint.sh \
    && chmod +x /usr/local/bin/docker-entrypoint.sh

ENV DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=false \
    ASPNETCORE_URLS=http://0.0.0.0:5100 \
    SUNLOG_STORAGE_PROVIDER=sqlite \
    SUNLOG_STORAGE_CONNECTION="Data Source=/app/data/sunlog.db;Cache=Shared"

COPY --from=dotnet-build /app/publish ./

VOLUME ["/app/data"]
EXPOSE 5100

HEALTHCHECK --interval=15s --timeout=3s --start-period=10s --retries=3 \
  CMD curl -fsS http://localhost:5100/health || exit 1

ENTRYPOINT ["/usr/local/bin/docker-entrypoint.sh"]
CMD ["dotnet", "SunLog.Server.dll"]
