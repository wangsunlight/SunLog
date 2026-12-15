<div align="center">

# ☀️ SunLog

**High-Performance, Pluggable Multi-Database Logging, Error Tracking & MCP Observability Platform**

*Built with .NET 10 + Vue 3 · Zero-Config SQLite to 100M+/day ClickHouse & Apache Doris · Native .NET & Browser SDKs · Built-in Streamable HTTP MCP Server*

[![.NET 10](https://img.shields.io/badge/.NET-10.0-512BD4?logo=dotnet)](https://dotnet.microsoft.com/)
[![Vue 3](https://img.shields.io/badge/Vue-3.5-4FC08D?logo=vuedotjs)](https://vuejs.org/)
[![NuGet](https://img.shields.io/nuget/v/SunLog.Sdk.AspNetCore?label=NuGet&logo=nuget&color=004880)](https://www.nuget.org/packages/SunLog.Sdk.AspNetCore)
[![Docker Hub](https://img.shields.io/docker/v/wsunlight55/sunlog?sort=semver&label=Docker%20Hub&logo=docker&color=2496ED)](https://hub.docker.com/r/wsunlight55/sunlog)
[![GHCR](https://img.shields.io/badge/GHCR-wangsunlight%2Fsunlog-24292F?logo=github)](https://github.com/wangsunlight/SunLog/pkgs/container/sunlog)
[![MCP Ready](https://img.shields.io/badge/MCP-Streamable%20HTTP-2563EB)](./README.md#-built-in-mcp-server-mcp)
[![License](https://img.shields.io/badge/License-Apache%202.0-10B981)](./LICENSE)

[中文文档](./README.zh-CN.md) · [Live Demo](#-live-demo) · [Screenshots](#-console-screenshots) · [Quick Start](#-10-second-docker-quick-start) · [Storage Matrix](#-pluggable-5-database-storage-matrix) · [SDK Integration](#-1-minute-sdk--protocol-integration) · [MCP Server](#-built-in-mcp-server-mcp) · [Configuration](#-production-configuration--security)

</div>

---

<p align="center">
  <img src="./docs/screenshots/overview-light.png" alt="SunLog Overview Dashboard (Light Theme)" width="100%" />
</p>

## 🌐 Live Demo

Try SunLog online with zero setup:

| Demo URL | Username | Password |
| :--- | :--- | :--- |
| [http://106.15.239.67:5100/](http://106.15.239.67:5100/) | `admin` | `123456` |

> **Note**: Shared public demo instance — please avoid changing the `admin` password or sending sensitive data.

---

## ✨ Why SunLog?

Traditional self-hosted error tracking stacks require Elasticsearch, Redis, Kafka, and 8GB+ RAM just to boot. **SunLog** packs full-stack error tracking, structured log search, alerting, RBAC, and an MCP server into **a single lightweight .NET 10 + Vue 3 container** that starts zero-config on SQLite and scales cleanly to PostgreSQL, MySQL, ClickHouse, or Apache Doris without changing a single line of application code:

- **Single-Container Developer Console**: Embedded Vue 3 + **shadcn-vue** (Reka UI + Tailwind CSS v4) + ECharts console (Crisp Light default + Linear Obsidian Dark instant switch) with a monospace **Raw Logs** terminal stream (`tail -f` style + SSE Live Tail) and structured table view.
- **Built-in User System & Project-Scoped RBAC**: Enabled by default with PBKDF2-SHA256 password hashing, HMAC-SHA256 stateless sessions, 3 roles (`Admin` / `Developer` / `Viewer`), and SQL-enforced per-project access control across both Console APIs and `/mcp`.
- **5 Pluggable Storage Engines (True Single-DB Mode Across All 5)**:
  - **SQLite 3** *(Default)*: WAL mode + FTS5 trigram full-text search, zero external dependencies.
  - **MySQL 8+**: InnoDB + `FULLTEXT KEY` (with automatic `LIKE` fallback for 1-character queries) + batched multi-row inserts.
  - **PostgreSQL 15+**: Npgsql Binary `COPY` + `JSONB` + `GIN` full-text index.
  - **ClickHouse**: `ReplacingMergeTree` daily partitions + `FINAL` batch-scoped dedup + BloomFilter + `ClickHouseBulkCopy`.
  - **Apache Doris**: `UNIQUE KEY` Merge-on-Write + native HTTP Stream Load (handles FE→BE 307 redirect) + Inverted Index + MySQL protocol queries.
- **Smart Issue Stacking**: Normalizes C# `async` state-machine frames (`<Method>d__14.MoveNext()`), GUIDs, IDs, URL query strings, and V8/Firefox/Safari JS frames so duplicate errors collapse into a single actionable Issue.
- **Resilient Non-Blocking Ingestion Pipeline**: Bounded lock-free channel + scoped Disk WAL with poison-row quarantine + micro-batching + Gzip ingestion + tail-based sampling.
- **Zero-Dependency Native SDKs + Open Standards**:
  - `.NET` (`SunLog.Sdk` + `SunLog.Sdk.AspNetCore`, zero third-party NuGet dependencies).
  - `Browser / Vue 3` (`@sunlog/browser`, zero runtime dependencies, bounded offline queue + chunked `sendBeacon` flush).
  - Native **OpenTelemetry OTLP** (`/v1/logs`) & **Serilog / Seq CLEF** (`/api/events/raw`) ingestion.
- **Built-in Streamable HTTP MCP Server (`/mcp`)**: Pure local protocol bridge with zero external LLM calls or log egress — connect Cursor, Claude Code, or Antigravity directly using per-user personal MCP credentials (`sl_mcp_...`) that inherit RBAC & project boundaries.

---

## 📸 Console Screenshots

<table>
  <tr>
    <td width="50%">
      <strong>Overview Dashboard · Linear Obsidian Dark</strong><br/>
      <sub>24h ECharts area/bar telemetry, service hotspots, and Top Issues</sub>
      <img src="./docs/screenshots/overview-dark.png" alt="SunLog Overview Dashboard Dark Theme" width="100%" />
    </td>
    <td width="50%">
      <strong>Issues &amp; Structured Stack Traces</strong><br/>
      <sub>Structured stack frames, HTTP request context, breadcrumbs, and trace waterfall</sub>
      <img src="./docs/screenshots/issues-detail.png" alt="SunLog Issues Detail" width="100%" />
    </td>
  </tr>
  <tr>
    <td width="50%">
      <strong>Monospace Raw Logs Stream &amp; Live Tail</strong><br/>
      <sub><code>tail -f</code> terminal stream, Live Tail SSE, saved search views, and TraceId pills</sub>
      <img src="./docs/screenshots/logs-raw.png" alt="SunLog Raw Logs Stream" width="100%" />
    </td>
    <td width="50%">
      <strong>Multi-Project Management &amp; Personal MCP Credentials</strong><br/>
      <sub>Independent retention policies, API key rotation, and ready-to-paste IDE MCP config</sub>
      <img src="./docs/screenshots/mcp-token.png" alt="SunLog Personal MCP Credentials Dialog" width="100%" />
    </td>
  </tr>
</table>

<details>
<summary>View Projects Management screenshot</summary>
<p align="center">
  <img src="./docs/screenshots/projects.png" alt="SunLog Projects Management" width="100%" />
</p>
</details>

---

## 🏗️ Architecture

```mermaid
flowchart LR
    subgraph Sources["Applications & Telemetry Sources"]
        NET[".NET / ASP.NET Core SDK"]
        WEB["Browser / Vue 3 SDK"]
        STD["OTLP /v1/logs & CLEF"]
    end

    subgraph Server["SunLog Server (.NET 10 Single Container)"]
        ING["Ingestion API\n(Per-Key/IP Rate Limit + Gzip)"]
        PIPE["Ingestion Pipeline\n(Channel + Disk WAL + Fingerprint)"]
        ALERT["Alert Engine\n(SSRF Guard + Cooldown)"]
        TAIL["SSE Live Tail Hub"]
        UI["Embedded Vue 3 Console"]
        MCP["Streamable HTTP /mcp\n(RBAC + 10 Tools)"]
    end

    subgraph Storage["Unified Single-DB Storage (Metadata & Events Co-located)"]
        DB["SQLite / MySQL / PostgreSQL\nClickHouse / Apache Doris"]
    end

    NET & WEB & STD --> ING --> PIPE
    PIPE --> DB & ALERT & TAIL
    UI & MCP --> DB
```

---

## 🚀 10-Second Docker Quick Start

Pull and run the pre-built multi-arch (`linux/amd64` + `linux/arm64`) image directly — no repo clone required:

```bash
# Option 1: Docker Hub (Official)
docker run -d --name sunlog \
  -p 5100:5100 \
  -v sunlog_data:/app/data \
  -e SUNLOG_ADMIN_PASSWORD="ChangeMe#2026" \
  --restart unless-stopped \
  wsunlight55/sunlog:latest

# Option 2: GitHub Container Registry (GHCR)
docker run -d --name sunlog \
  -p 5100:5100 \
  -v sunlog_data:/app/data \
  -e SUNLOG_ADMIN_PASSWORD="ChangeMe#2026" \
  --restart unless-stopped \
  ghcr.io/wangsunlight/sunlog:latest
```

> **Storage Tip**: Using a Docker named volume (`sunlog_data:/app/data`) guarantees native Linux `ext4` locking and full SQLite WAL performance across Windows, macOS, and Linux (copy backups anytime with `docker cp sunlog:/app/data/sunlog.db ./`). On native Linux local disks (`ext4`/`xfs`), you may optionally bind-mount `-v ./sunlog-data:/app/data`.

Open **`http://localhost:5100`** and sign in with **`admin` / `admin123`** (or your configured `SUNLOG_ADMIN_PASSWORD`). Create a project in **Projects**, copy its API key, and start shipping logs via `.NET SDK`, `@sunlog/browser`, OTLP, or CLEF (a valid project API key is always required for ingestion).

> **Docker Hub**: [`wsunlight55/sunlog`](https://hub.docker.com/r/wsunlight55/sunlog) · **GHCR**: [`ghcr.io/wangsunlight/sunlog`](https://github.com/wangsunlight/SunLog/pkgs/container/sunlog)

---

## 🗄️ Pluggable 5-Database Storage Matrix

Switch storage engines purely via dedicated per-database environment variables on the same `wsunlight55/sunlog:latest` image with zero code changes and no connection strings — **all 5 engines run in true single-database mode** (events + metadata stored in the same engine with zero local SQLite required for ClickHouse / Apache Doris; issue stacks are batch-aggregated in memory per flush):

| Storage Engine | Recommended Scale | Key Optimizations | Provider Env |
| :--- | :--- | :--- | :--- |
| **SQLite 3** *(Default)* | ≤ 1M logs/day | WAL mode + FTS5 trigram full-text search, zero infra | `SUNLOG_STORAGE_PROVIDER=sqlite` |
| **MySQL 8+** | 1M – 10M/day | InnoDB + `FULLTEXT KEY` + batched multi-row inserts | `SUNLOG_STORAGE_PROVIDER=mysql` |
| **PostgreSQL 15+** | 1M – 30M/day | Npgsql Binary `COPY` + `JSONB` + `GIN` FTS index | `SUNLOG_STORAGE_PROVIDER=postgres` |
| **ClickHouse** | 100M+ logs/day | `ReplacingMergeTree` daily partitions + scoped `FINAL` + `tokenbf_v1` + BulkCopy | `SUNLOG_STORAGE_PROVIDER=clickhouse` |
| **Apache Doris** | 100M+ logs/day | `UNIQUE KEY` Merge-on-Write + HTTP Stream Load + Inverted Index | `SUNLOG_STORAGE_PROVIDER=doris` |

<details>
<summary>Examples: Run <code>wsunlight55/sunlog:latest</code> with MySQL / PostgreSQL / ClickHouse / Apache Doris</summary>

```bash
# MySQL 8+
docker run -d --name sunlog -p 5100:5100 -v sunlog_data:/app/data --restart unless-stopped \
  -e SUNLOG_STORAGE_PROVIDER=mysql \
  -e SUNLOG_MYSQL_HOST=mysql-host \
  -e SUNLOG_MYSQL_PORT=3306 \
  -e SUNLOG_MYSQL_DATABASE=sunlog \
  -e SUNLOG_MYSQL_USER=sunlog \
  -e SUNLOG_MYSQL_PASSWORD="your_pass" \
  -e SUNLOG_ADMIN_PASSWORD="ChangeMe#2026" \
  wsunlight55/sunlog:latest

# PostgreSQL 15+
docker run -d --name sunlog -p 5100:5100 -v sunlog_data:/app/data --restart unless-stopped \
  -e SUNLOG_STORAGE_PROVIDER=postgres \
  -e SUNLOG_POSTGRES_HOST=pg-host \
  -e SUNLOG_POSTGRES_PORT=5432 \
  -e SUNLOG_POSTGRES_DATABASE=sunlog \
  -e SUNLOG_POSTGRES_USER=sunlog \
  -e SUNLOG_POSTGRES_PASSWORD="your_pass" \
  -e SUNLOG_ADMIN_PASSWORD="ChangeMe#2026" \
  wsunlight55/sunlog:latest

# ClickHouse (true single-DB mode: events + metadata in ClickHouse, zero SQLite)
docker run -d --name sunlog -p 5100:5100 -v sunlog_data:/app/data --restart unless-stopped \
  -e SUNLOG_STORAGE_PROVIDER=clickhouse \
  -e SUNLOG_CLICKHOUSE_HOST=ch-host \
  -e SUNLOG_CLICKHOUSE_PORT=8123 \
  -e SUNLOG_CLICKHOUSE_DATABASE=sunlog \
  -e SUNLOG_CLICKHOUSE_USER=default \
  -e SUNLOG_CLICKHOUSE_PASSWORD="your_pass" \
  -e SUNLOG_ADMIN_PASSWORD="ChangeMe#2026" \
  wsunlight55/sunlog:latest

# Apache Doris (true single-DB mode: events + metadata in Doris, zero SQLite)
docker run -d --name sunlog -p 5100:5100 -v sunlog_data:/app/data --restart unless-stopped \
  -e SUNLOG_STORAGE_PROVIDER=doris \
  -e SUNLOG_DORIS_HOST=doris-fe \
  -e SUNLOG_DORIS_QUERY_PORT=9030 \
  -e SUNLOG_DORIS_HTTP_PORT=8030 \
  -e SUNLOG_DORIS_DATABASE=sunlog \
  -e SUNLOG_DORIS_USER=root \
  -e SUNLOG_DORIS_PASSWORD="your_pass" \
  -e SUNLOG_ADMIN_PASSWORD="ChangeMe#2026" \
  wsunlight55/sunlog:latest
```

> Ports and database names have sensible defaults and can be omitted: MySQL `3306`, PostgreSQL `5432`, ClickHouse `8123`, Apache Doris query port `9030` + HTTP Stream Load port `8030`, database `sunlog`. Each network database also supports its own `SUNLOG_<DB>_SSL=true|false` flag. When database privileges allow, SunLog automatically creates the target database and all tables on first startup.

</details>

---

## 🔌 1-Minute SDK & Protocol Integration

### 1. .NET / ASP.NET Core ([`SunLog.Sdk.AspNetCore`](https://www.nuget.org/packages/SunLog.Sdk.AspNetCore) · `.NET 8 / 9 / 10`)

Install from official NuGet:

```bash
dotnet add package SunLog.Sdk.AspNetCore

# For Console / Worker apps without ASP.NET Core:
dotnet add package SunLog.Sdk
```

```csharp
using SunLog.Sdk.AspNetCore;

var builder = WebApplication.CreateBuilder(args);

builder.AddSunLog(opt =>
{
    opt.ServerUrl = "http://localhost:5100";
    opt.ApiKey = "<your-project-api-key>";
    opt.ServiceName = "order-api";
    opt.Release = "1.0.0";
});

var app = builder.Build();
app.UseSunLog(); // Captures unhandled exceptions, ILogger, HTTP context, TraceId & slow requests
app.Run();
```

> **SDK Counters**: `SentCount` tracks events sent in successful HTTP calls; `AdmittedCount` and `NotAdmittedCount` reflect server queue acknowledgments; `UnconfirmedAdmissionCount` counts events delivered without a usable acknowledgment; `DroppedCount` counts dropped/cancelled events. Queue admission does not guarantee storage persistence.

### 2. Vue 3 / Browser (`@sunlog/browser`)

> Download the pre-built `.tgz` package from [GitHub Releases](https://github.com/wangsunlight/SunLog/releases) (or reference `sdks/web/sunlog-browser` locally).

```ts
import { createApp } from 'vue';
import { SunLogVuePlugin } from '@sunlog/browser';
import App from './App.vue';

const app = createApp(App);
app.use(SunLogVuePlugin, {
  serverUrl: 'http://localhost:5100',
  apiKey: '<your-project-api-key>',
  serviceName: 'mall-web-vue',
  release: '1.0.0'
});
app.mount('#app');
```

### 3. Serilog / Seq CLEF & OpenTelemetry OTLP

- **Serilog / Seq**: Point `WriteTo.Seq("http://localhost:5100", apiKey: "...")` → natively handled at `POST /api/events/raw`.
- **OpenTelemetry OTLP**: Point your OTLP HTTP/JSON log exporter to `POST http://localhost:5100/v1/logs` with header `X-SunLog-Key`.

---

## 🤖 Built-in MCP Server (`/mcp`)

Connect Cursor, Claude Code, or Antigravity directly to your self-hosted SunLog instance over **Streamable HTTP MCP** (JSON-RPC 2.0, zero external LLM calls inside SunLog):

```json
{
  "mcpServers": {
    "sunlog": {
      "url": "http://localhost:5100/mcp",
      "transport": "streamable-http",
      "headers": {
        "Authorization": "Bearer sl_mcp_<your-personal-mcp-token>"
      }
    }
  }
}
```

> Create, rotate, or revoke your personal MCP credential (`sl_mcp_...`) from the top-right account menu (**MCP 个人凭证** → `POST /api/auth/mcp-token`). Personal tokens are stored as SHA-256 hashes, restricted strictly to `/mcp`, and automatically inherit the user's RBAC role and project scope.

### Available MCP Tools (10)

| Tool | Description |
| :--- | :--- |
| `list_projects` | List projects accessible to the caller (returns metadata; never exposes ingestion API keys). |
| `get_dashboard_summary` | Fetch health snapshot (event volume, error rate, PoP delta, open issues, top service hotspots & issues) by project/environment/window. |
| `list_issues` | Query aggregated error issues with project, environment, status (`Open`/`Fixed`/`Ignored`), `activeOnly`, service, keyword filters, and `affected_users` sorting. |
| `get_issue_detail` | Fetch full stack traces, HTTP context, breadcrumbs, correlated trace events, and team/AI investigation timeline notes. |
| `search_logs` | Full-text search logs by keyword, project, environment, service, `eventType`, `userId`, `release`, `minDurationMs`, `fromUtc`/`toUtc`, `traceId`, and `minLevel`. |
| `get_surrounding_logs` | Retrieve chronological logs from the same service within ±N seconds around an anchor `eventId`. |
| `get_trace_timeline` | Retrieve a chronological cross-service/frontend distributed trace timeline by `traceId`. |
| `list_alerts` | List accessible alert rules and recent delivery history (never exposes webhook URLs or signing secrets). |
| `resolve_issue` | Update issue lifecycle status (`Open`/`Fixed`/`Ignored`) and optional timed snooze (`snoozeHours`) *(Developer/Admin only)*. |
| `add_issue_comment` | Write AI root-cause analysis, troubleshooting notes, and fix commit / PR references directly back to an issue's activity timeline *(Developer/Admin only)*. |

---

## 🔒 Production Configuration & Security

| Environment Variable | Default | Purpose |
| :--- | :--- | :--- |
| `ASPNETCORE_URLS` | `http://0.0.0.0:5100` | HTTP bind URL(s) for Kestrel. |
| `SUNLOG_STORAGE_PROVIDER` | `sqlite` | Storage engine (true single-DB mode): `sqlite`, `mysql`, `postgres`, `clickhouse`, `doris`. |
| `SUNLOG_SQLITE_PATH` | `data/sunlog.db` | SQLite database file path (`/app/data/sunlog.db` in Docker). |
| `SUNLOG_MYSQL_*` | `3306` / `sunlog` / `root` | MySQL variables: `SUNLOG_MYSQL_HOST`, `PORT`, `DATABASE`, `USER`, `PASSWORD`, `SSL`. |
| `SUNLOG_POSTGRES_*` | `5432` / `sunlog` / `postgres` | PostgreSQL variables: `SUNLOG_POSTGRES_HOST`, `PORT`, `DATABASE`, `USER`, `PASSWORD`, `SSL`. |
| `SUNLOG_CLICKHOUSE_*` | `8123` / `sunlog` / `default` | ClickHouse variables: `SUNLOG_CLICKHOUSE_HOST`, `PORT`, `DATABASE`, `USER`, `PASSWORD`, `SSL`. |
| `SUNLOG_DORIS_*` | `9030` / `8030` / `sunlog` / `root` | Apache Doris variables: `SUNLOG_DORIS_HOST`, `QUERY_PORT`, `HTTP_PORT`, `DATABASE`, `USER`, `PASSWORD`, `SSL`. |
| `SUNLOG_ADMIN_PASSWORD` | `admin123` | Initial seeded `admin` password on first boot. |
| `SUNLOG_TOKEN_SECRET` | *(auto-persisted)* | Fixed HMAC-SHA256 signing secret for multi-replica deployments. |
| `SUNLOG_CORS_ORIGINS` | *(empty)* | Comma-separated cross-origin Console/API origins allowed with credentials (ingestion endpoints accept browser telemetry via `X-SunLog-Key`). |
| `SUNLOG_TRUSTED_PROXIES` | *(empty)* | Comma-separated reverse-proxy IPs/CIDRs for `X-Forwarded-For` rate limiting & secure cookies. |
| `SUNLOG_ALLOW_PRIVATE_WEBHOOKS` | `false` | Blocks private/loopback/IPv6-mapped SSRF webhook targets by default; set `true` only if alerting internal receivers. |
| `SUNLOG_PUBLIC_BASE_URL` | *(empty)* | Public console URL (e.g. `https://log.company.com`) embedded as clickable issue deep links inside outbound alert notifications (also configurable in System Settings). |
| `SUNLOG_DISABLE_AUTH` | `false` | Disables console auth — **use only in isolated local development**. |

---

## 📊 Measured Performance Benchmark (Zero-Config SQLite)

Measured locally via `dotnet run --project benchmarks/SunLog.Bench -c Release -- 10000` on .NET 10 (default SQLite WAL + FTS5 Trigram mode):

| Metric | Measured Result |
| :--- | :--- |
| **Smart Stack Fingerprinting** | **171,514+ events/sec** |
| **SQLite WAL + FTS5 Trigram Batch Write** | **33,328 events/sec** (300 ms / 10k events) |
| **24h Time-Series Histogram Aggregation** | **6.26 ms** (25 buckets) |
| **Process Working Set Memory** | **84.3 MB** |
| **SQLite Storage Footprint (10k events + FTS5)** | **7.80 MB** |

> Need 100M+ logs/day? Set `SUNLOG_STORAGE_PROVIDER=clickhouse` or `doris` with zero application changes.

---

## 🛠️ Local Development & Testing

Prerequisites: **.NET 10 SDK** and **Node.js 20+**.

```bash
# 1. Build Vue 3 Console into src/SunLog.Server/wwwroot
cd web && npm install && npm run build && cd ..

# 2. Build @sunlog/browser SDK
cd sdks/web/sunlog-browser && npm install && npm run build && cd ../../..

# 3. Run full solution tests (94 unit, storage, pipeline, RBAC & security tests)
dotnet test SunLog.sln -c Release

# 4. Run SunLog Server locally (http://localhost:5100)
dotnet run --project src/SunLog.Server
```

---

## 📄 License

Licensed under the [Apache License 2.0](./LICENSE).
