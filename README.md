<div align="center">

# ☀️ SunLog

**High-Performance, Pluggable Multi-Database Logging, Error Tracking & MCP Observability Platform**

*Built with .NET 10 + Vue 3 · Zero-Config SQLite to 100M+/day ClickHouse & Apache Doris · Native .NET & Browser SDKs · Built-in MCP Server*

[中文文档](./README.zh-CN.md) · [Quick Start](#-10-second-docker-quick-start) · [Storage Engines](#-pluggable-5-database-storage-matrix) · [SDK Integration](#-1-minute-sdk-integration) · [MCP Server](#-built-in-mcp-server-mcp)

</div>

---

## ✨ Why SunLog?

Exceptionless and Sentry are powerful, yet heavy to self-host (requiring Elasticsearch, Redis, Kafka, and 8GB+ RAM). **SunLog** delivers the full error-tracking and structured logging experience inside **one single lightweight .NET 10 + Vue 3 container** that starts with zero dependencies on SQLite and scales seamlessly to PostgreSQL, MySQL, ClickHouse, or Apache Doris:

- **Single-Container One-Click Deploy**: Embedded Vue 3 + Tailwind + ECharts UI served directly by ASP.NET Core — `docker compose up -d` and go.
- **5 Pluggable Storage Engines (Single & Hybrid OLAP)**:
  - **SQLite 3** (Default, WAL + FTS5 full-text search)
  - **MySQL 8+** (InnoDB + FULLTEXT + batched multi-row inserts)
  - **PostgreSQL 15+** (Npgsql Binary `COPY` + JSONB + GIN FTS)
  - **ClickHouse** (`MergeTree` daily partitions + TTL + BloomFilter + `ClickHouseBulkCopy`)
  - **Apache Doris** (HTTP Stream Load with 307 redirect + Inverted Index + MySQL protocol queries)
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

Open **`http://localhost:5100`** and click **「模拟生产流量」** to explore live charts, smart issue grouping, trace correlation, PII scrubbing, and FTS5 log search immediately.

> **Default Demo Project API Key**: `sl_demo_default_key_sunlog`

---

## 🗄️ Pluggable 5-Database Storage Matrix

Switch databases purely via environment variables or the included Compose profiles (`docker-compose.databases.yml`):

| Storage Engine | Mode | Recommended Scale | Key Optimizations | Compose Command |
| :--- | :--- | :--- | :--- | :--- |
| **SQLite 3** *(Default)* | Single DB | ≤ 1M logs/day | WAL mode + FTS5 full-text search, zero external infra | `docker compose up -d` |
| **MySQL 8+** | Single DB | 1M – 10M/day | InnoDB + `FULLTEXT KEY` + batched multi-row inserts | `docker compose -f docker-compose.databases.yml --profile mysql up -d` |
| **PostgreSQL 15+** | Single DB | 1M – 30M/day | Npgsql Binary `COPY` + `JSONB` + `GIN` FTS index | `docker compose -f docker-compose.databases.yml --profile postgres up -d` |
| **ClickHouse** | Hybrid OLAP | 100M+ logs/day | `MergeTree` daily partition + TTL + `tokenbf_v1` + BulkCopy | `docker compose -f docker-compose.databases.yml --profile clickhouse up -d` |
| **Apache Doris** | Hybrid OLAP | 100M+ logs/day | HTTP Stream Load JSON + Inverted Index + MySQL FE query | `docker compose -f docker-compose.databases.yml --profile doris up -d` |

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
      "transport": "streamable-http"
    }
  }
}
```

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

- **Optional Admin Auth Gate**: Set `SUNLOG_ADMIN_PASSWORD=<secret>` to lock the Web Console, management APIs, and `/mcp` behind stateless HMAC-SHA256 authentication (leave empty for zero-config local open mode).
- **Strict API Key Mode & Rate Limiting**: Set `SUNLOG_REQUIRE_API_KEY=true` to reject anonymous ingestion; built-in per-key/IP rate limiting protects server queues (`429 Too Many Requests`).
- **Frontend SourceMap v3 Symbolication**: Upload `.js.map` files during CI (`POST /api/v1/sourcemaps?release=1.0.0&fileName=app.js.map`) to automatically map minified JS frames back to original `.vue`/`.ts` files, line numbers, and source snippets.

---

## 📄 License

Licensed under the [Apache License 2.0](./LICENSE).
