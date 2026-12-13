<div align="center">

# ☀️ SunLog

**High-Performance, Pluggable Multi-Database Logging, Error Tracking & MCP Observability Platform**

*Built with .NET 10 + Vue 3 · Zero-Config SQLite to 100M+/day ClickHouse & Apache Doris · Native .NET & Browser SDKs · Built-in MCP Server*

[中文文档](./README.zh-CN.md) · [Quick Start](#-10-second-docker-quick-start) · [Storage Engines](#-pluggable-5-database-storage-matrix) · [SDK Integration](#-1-minute-sdk-integration) · [MCP Server](#-built-in-mcp-server-mcp)

</div>

---

## ✨ Why SunLog?

Exceptionless and Sentry are powerful, yet heavy to self-host (requiring Elasticsearch, Redis, Kafka, and 8GB+ RAM). **SunLog** delivers the full error-tracking and structured logging experience inside **one single lightweight .NET 10 + Vue 3 container** that starts with zero dependencies on SQLite and scales seamlessly to PostgreSQL, MySQL, ClickHouse, or Apache Doris:

- **Single-Container One-Click Deploy**: Embedded Vue 3 + **shadcn-vue** (Reka UI + Tailwind CSS v4) + ECharts modern developer UI (Crisp Light default + Linear Obsidian Dark instant toggle) featuring a monospace **Raw Logs** terminal stream tab (`tail -f` style) + structured table, served directly by ASP.NET Core — `docker compose up -d` and go.
- **Built-in User System & Project-Scoped RBAC**: Enabled by default with seeded `admin` / `admin123` account, PBKDF2-SHA256 salted password hashing, HMAC-SHA256 sessions, 3 roles (`Admin` / `Developer` / `Viewer`), and fine-grained per-project access control across Console APIs and `/mcp`.
- **5 Pluggable Storage Engines (Single & Hybrid OLAP)**:
  - **SQLite 3** (Default, WAL + FTS5 full-text search)
  - **MySQL 8+** (InnoDB + FULLTEXT + batched multi-row inserts)
  - **PostgreSQL 15+** (Npgsql Binary `COPY` + JSONB + GIN FTS)
  - **ClickHouse** (`ReplacingMergeTree` daily partitions + `FINAL` dedup + BloomFilter + `ClickHouseBulkCopy`)
  - **Apache Doris** (`UNIQUE KEY` Merge-on-Write + HTTP Stream Load with 307 redirect + Inverted Index + MySQL protocol queries)
- **Exceptionless-Grade Smart Stacking**: Normalizes C# `async` state-machine frames (`<Method>d__14.MoveNext()`), GUIDs, IDs, and V8 JS stack frames into clean grouped Issues with automatic **Fixed → Regressed** detection.
- **High-Throughput Non-Blocking Pipeline**: Bounded lock-free queue + Disk WAL + Micro-Batching + Gzip ingestion + Tail-Based Sampling + Pre-Storage PII/Secret Scrubbing (JWT, API Keys, Bearer tokens, DB passwords).
- **First-Class Self-Developed SDKs + Open Standards**:
  - `.NET` (`SunLog.Sdk` + `SunLog.Sdk.AspNetCore`, zero third-party NuGet dependencies)
  - `Browser / Vue 3` (`@sunlog/browser`, zero runtime dependencies, `sendBeacon` reliable flush)
  - Native **OpenTelemetry OTLP** (`/v1/logs`) & **Serilog / Seq CLEF** (`/api/events/raw`) ingestion.
- **Built-in Streamable HTTP MCP Server (`/mcp`)**: Pure protocol bridge with zero external LLM calls or data egress — connect Cursor, Claude Code, or Antigravity directly to inspect production issues, SourceMap-symbolicated stack traces, FTS5 logs, and project-isolated distributed traces.

---

## 🚀 10-Second Docker Quick Start

```bash
git clone https://github.com/wangsunlight/SunLog.git
cd SunLog
docker compose up -d
```

Open **`http://localhost:5100`**, sign in with **`admin` / `admin123`** (please change on first login), copy your project API key under **Projects**, and ship events via `.NET SDK`, `@sunlog/browser`, OTLP (`/v1/logs`), or CLEF (`/api/events/raw`) to explore live charts, smart issue grouping, the monospace **Raw Logs** stream, trace correlation, PII scrubbing, and RBAC user management.

> **Default Demo Project API Key**: `sl_demo_default_key_sunlog` · **Default Admin**: `admin` / `admin123` (override via `SUNLOG_ADMIN_PASSWORD`)

---

## 🗄️ Pluggable 5-Database Storage Matrix

Switch databases purely via environment variables or the included Compose profiles (`docker-compose.databases.yml`):

| Storage Engine | Mode | Recommended Scale | Key Optimizations | Compose Command |
| :--- | :--- | :--- | :--- | :--- |
| **SQLite 3** *(Default)* | Single DB | ≤ 1M logs/day | WAL mode + FTS5 full-text search, zero external infra | `docker compose up -d` |
| **MySQL 8+** | Single DB | 1M – 10M/day | InnoDB + `FULLTEXT KEY` + batched multi-row inserts | `docker compose -f docker-compose.databases.yml --profile mysql up -d` |
| **PostgreSQL 15+** | Single DB | 1M – 30M/day | Npgsql Binary `COPY` + `JSONB` + `GIN` FTS index | `docker compose -f docker-compose.databases.yml --profile postgres up -d` |
| **ClickHouse** | Hybrid OLAP | 100M+ logs/day | `ReplacingMergeTree` daily partition + `FINAL` + `tokenbf_v1` + BulkCopy | `docker compose -f docker-compose.databases.yml --profile clickhouse up -d` |
| **Apache Doris** | Hybrid OLAP | 100M+ logs/day | `UNIQUE KEY` Merge-on-Write + HTTP Stream Load + Inverted Index | `docker compose -f docker-compose.databases.yml --profile doris up -d` |

---

## 🔌 1-Minute SDK Integration

### .NET / ASP.NET Core (`SunLog.Sdk.AspNetCore`)

```csharp
using SunLog.Sdk.AspNetCore;

var builder = WebApplication.CreateBuilder(args);

builder.AddSunLog(opt =>
{
    opt.ServerUrl = "http://localhost:5100";
    opt.ApiKey = "sl_demo_default_key_sunlog";
    opt.ServiceName = "order-api";
    opt.Release = "1.0.0";
});

var app = builder.Build();
app.UseSunLog(); // Captures unhandled exceptions, HTTP context, TraceId, breadcrumbs & slow requests
app.Run();
```

.NET SDK counters: `SentCount` counts events in successful HTTP requests; it does not confirm server queue admission. `AdmittedCount` and `NotAdmittedCount` reflect the server's acknowledgment, and `UnconfirmedAdmissionCount` counts events sent successfully without a usable acknowledgment. Admission does not guarantee persistence.

### Vue 3 / Browser (`@sunlog/browser`)

```ts
import { createApp } from 'vue';
import { SunLogVuePlugin } from '@sunlog/browser';
import App from './App.vue';

const app = createApp(App);
app.use(SunLogVuePlugin, {
  serverUrl: 'http://localhost:5100',
  apiKey: 'sl_demo_default_key_sunlog',
  serviceName: 'mall-web-vue',
  release: '1.0.0'
});
app.mount('#app');
```

### Serilog / Seq CLEF & OpenTelemetry OTLP

- **Serilog / Seq**: Point `WriteTo.Seq("http://localhost:5100", apiKey: "...")` — SunLog natively serves `POST /api/events/raw`.
- **OpenTelemetry OTLP**: Point your OTLP HTTP JSON log exporter to `POST http://localhost:5100/v1/logs` with header `X-SunLog-Key`.

---

## 🔌 Built-in MCP Server (`/mcp`)

Connect Cursor, Claude Code, or Antigravity directly to your self-hosted SunLog instance over Streamable HTTP MCP (zero external LLM keys required inside SunLog):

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

> Every SunLog user can create, rotate, and revoke their own personal MCP credential (`sl_mcp_...`) from the top-right account menu (**MCP 个人凭证** → `POST /api/auth/mcp-token`). Personal MCP tokens are strictly confined to `/mcp` and automatically inherit the owning user's RBAC role and project-level access scope.

Available MCP tools: `list_issues`, `get_issue_detail`, `search_logs`, `get_trace_timeline`, `resolve_issue`.

---

## 🛠️ Local Development

Prerequisites: **.NET 10 SDK** and **Node.js 20+**.

```bash
# 1. Build Vue 3 Console into src/SunLog.Server/wwwroot
cd web && npm install && npm run build && cd ..

# 2. Build @sunlog/browser SDK
cd sdks/web/sunlog-browser && npm install && npm run build && cd ../../..

# 3. Run full solution tests
dotnet test SunLog.sln -c Release

# 4. Run SunLog Server locally
dotnet run --project src/SunLog.Server
```

---

## 📊 Measured Performance Benchmark (Zero-Config SQLite)

Measured locally via `dotnet run --project benchmarks/SunLog.Bench -c Release -- 10000` on .NET 10 (single-container default SQLite WAL + FTS5 Trigram mode):

| Metric | Measured Result |
| :--- | :--- |
| **PII Scrubbing + Smart Stack Fingerprinting** | **171,514 events/sec** (58 ms / 10k events) |
| **SQLite WAL + FTS5 Trigram Batch Write** | **33,328 events/sec** (300 ms / 10k events) |
| **24h Time-Series Histogram Aggregation** | **6.26 ms** (25 buckets) |
| **Process Working Set Memory** | **84.3 MB** |
| **SQLite Storage Footprint (10k events + FTS5)** | **7.80 MB** |

> Need 100M+ logs/day? Switch `SUNLOG_EVENT_PROVIDER` to `clickhouse` or `doris` with zero code changes.

---

## 🔒 Production Security & Frontend SourceMap Symbolication

- **Built-in User System & RBAC (Enabled by Default)**: Seeds `admin` / `admin123` (override via `SUNLOG_ADMIN_PASSWORD`) on first boot; supports `Admin`, `Developer`, and `Viewer` roles with per-project access control across all console APIs and `/mcp` (Admin-only user provisioning, PBKDF2-SHA256 password hashing, HMAC-SHA256 stateless tokens with `SUNLOG_TOKEN_SECRET`; set `SUNLOG_DISABLE_AUTH=true` only for isolated local dev if desired).
- **Strict API Key Mode & Rate Limiting**: Set `SUNLOG_REQUIRE_API_KEY=true` to reject anonymous ingestion; built-in per-key/IP rate limiting protects server queues (`429 Too Many Requests`).
- **Frontend SourceMap v3 Symbolication**: Upload `.js.map` files during CI (`POST /api/v1/sourcemaps?release=1.0.0&fileName=app.js.map`) to automatically map minified JS frames back to original `.vue`/`.ts` files, line numbers, and source snippets.

---

## 📄 License

Licensed under the [Apache License 2.0](./LICENSE).
