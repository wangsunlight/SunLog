# =============================================================================
# Stage 1: Build Vue 3 + TypeScript + Tailwind + ECharts Console
# =============================================================================
FROM --platform=$BUILDPLATFORM node:22-alpine AS web-build
WORKDIR /src/web
COPY web/package.json web/package-lock.json* ./
RUN npm ci --no-audit --no-fund
COPY web/ ./
RUN mkdir -p /src/src/SunLog.Server/wwwroot && npm run build

# =============================================================================
# Stage 2: Build .NET 10 SunLog.Server (native host build; portable IL + multi-RID runtimes)
# =============================================================================
FROM --platform=$BUILDPLATFORM mcr.microsoft.com/dotnet/sdk:10.0-noble AS dotnet-build
WORKDIR /src
COPY Directory.Build.props Directory.Packages.props ./
COPY src/ src/
RUN rm -rf ./src/SunLog.Server/wwwroot
COPY --from=web-build /src/src/SunLog.Server/wwwroot ./src/SunLog.Server/wwwroot

RUN dotnet restore src/SunLog.Server/SunLog.Server.csproj
RUN dotnet publish src/SunLog.Server/SunLog.Server.csproj -c Release -o /app/publish --no-restore

# =============================================================================
# Stage 3: Ubuntu 24.04 LTS (glibc) Runtime Image
# Avoids Alpine 3.24 / musl 1.2.6 pwritev2(RWF_NOAPPEND) -> EPERM (SQLITE_IOERR_WRITE 778)
# on older Linux kernels (e.g. CentOS 7 kernel 3.10) under Docker's default seccomp profile.
# =============================================================================
FROM mcr.microsoft.com/dotnet/aspnet:10.0-noble AS runtime
WORKDIR /app

RUN apt-get update \
    && apt-get install -y --no-install-recommends curl \
    && rm -rf /var/lib/apt/lists/* \
    && mkdir -p /app/data/wal

ENV DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=false \
    ASPNETCORE_URLS=http://0.0.0.0:5100 \
    SUNLOG_STORAGE_PROVIDER=sqlite \
    SUNLOG_STORAGE_CONNECTION="Data Source=/app/data/sunlog.db"

COPY --from=dotnet-build /app/publish ./

VOLUME ["/app/data"]
EXPOSE 5100

HEALTHCHECK --interval=15s --timeout=3s --start-period=10s --retries=3 \
  CMD curl -fsS http://localhost:5100/health || exit 1

ENTRYPOINT ["dotnet", "SunLog.Server.dll"]
