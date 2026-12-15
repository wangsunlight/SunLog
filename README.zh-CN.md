<div align="center">

# ☀️ SunLog

**高性能、多存储可扩展、开箱即用的开源日志与异常追踪平台**

*基于 .NET 10 + Vue 3 构建 · 默认零配置 SQLite · 支持 MySQL / PostgreSQL / ClickHouse / Apache Doris · 自研 .NET & 前端 SDK · 内置 Streamable HTTP MCP Server*

[![.NET 10](https://img.shields.io/badge/.NET-10.0-512BD4?logo=dotnet)](https://dotnet.microsoft.com/)
[![Vue 3](https://img.shields.io/badge/Vue-3.5-4FC08D?logo=vuedotjs)](https://vuejs.org/)
[![NuGet](https://img.shields.io/nuget/v/SunLog.Sdk.AspNetCore?label=NuGet&logo=nuget&color=004880)](https://www.nuget.org/packages/SunLog.Sdk.AspNetCore)
[![Docker Hub](https://img.shields.io/docker/v/wsunlight55/sunlog?sort=semver&label=Docker%20Hub&logo=docker&color=2496ED)](https://hub.docker.com/r/wsunlight55/sunlog)
[![GHCR](https://img.shields.io/badge/GHCR-wangsunlight%2Fsunlog-24292F?logo=github)](https://github.com/wangsunlight/SunLog/pkgs/container/sunlog)
[![MCP Ready](https://img.shields.io/badge/MCP-Streamable%20HTTP-2563EB)](./README.zh-CN.md#-内置-mcp-server直连开发-ide)
[![License](https://img.shields.io/badge/License-Apache%202.0-10B981)](./LICENSE)

[English README](./README.md) · [在线体验](#-在线体验) · [界面截图](#-控制台实机截图) · [10 秒部署](#-10-秒-docker-一键部署) · [五大存储引擎](#-五大可插拔存储引擎矩阵) · [SDK 接入](#-一分钟-sdk-与标准协议接入) · [内置 MCP](#-内置-mcp-server直连开发-ide) · [安全配置](#-生产环境变量与安全基线)

</div>

---

<p align="center">
  <img src="./docs/screenshots/overview-light.png" alt="SunLog 总览仪表盘（清爽浅色模式）" width="100%" />
</p>

## 🌐 在线体验

无需部署，可直接访问公开示例站点体验 SunLog 控制台：

| 示例站点地址 | 账号 | 密码 |
| :--- | :--- | :--- |
| [http://106.15.239.67:5100/](http://106.15.239.67:5100/) | `admin` | `123456` |

> **提示**：公开演示环境仅供功能体验，请勿修改 `admin` 密码或上报敏感数据。

---

## ✨ 为什么选择 SunLog？

传统自建日志与异常追踪方案动辄需要 Elasticsearch + Redis + Kafka + 8GB+ 内存。**SunLog** 将 ASP.NET Core 后端、Vue 3 现代中文控制台、告警引擎、RBAC 权限隔离与 MCP Server 全部打包为**单一轻量级容器**，个人或中小团队从零配置 SQLite 10 秒起步，业务增长后无需修改业务代码即可平滑切换至 PostgreSQL、MySQL、ClickHouse 或 Apache Doris：

- **单容器现代控制台**：内置 Vue 3 + **shadcn-vue**（Reka UI + Tailwind CSS v4）+ ECharts 开发者控制台（清爽浅色默认 + Linear 暗夜极客主题一键秒切），提供等宽 **原始日志终端流 Tab**（`tail -f` 风格 + SSE 实时流）与结构化表格双视图。
- **完整用户体系与项目级 RBAC 权限隔离**：默认启用认证鉴权，PBKDF2-SHA256 加盐密码哈希 + HMAC-SHA256 会话令牌，支持 **超级管理员 / 研发成员 / 只读成员** 三级角色与 SQL 下推的项目级隔离（全覆盖控制台 API 与 `/mcp`）。
- **五大可插拔存储引擎（全引擎真正单库运行）**：
  - **SQLite 3**（默认零配置）：WAL 并发模式 + FTS5 Trigram 全文检索。
  - **MySQL 8+**：InnoDB + `FULLTEXT KEY`（单字检索自动降级 `LIKE`）+ 批量多行极速写入。
  - **PostgreSQL 15+**：Npgsql Binary `COPY` 极速导入 + `JSONB` + `GIN` 全文索引。
  - **ClickHouse**：`ReplacingMergeTree` 按天分区 + 批次范围 `FINAL` 去重 + `tokenbf_v1` 索引 + `ClickHouseBulkCopy`。
  - **Apache Doris**：`UNIQUE KEY` Merge-on-Write + 原生 HTTP Stream Load（自动处理 FE→BE 307 重定向）+ 倒排全文索引 + MySQL 协议查询。
- **智能堆栈指纹聚合**：自动归一化 C# 异步状态机噪声（`<CreateAsync>d__14.MoveNext()`）、动态 GUID/订单号、URL 查询参数与 V8/Firefox/Safari JS 栈帧，将重复报错自动归并成可追踪的异常项。
- **高吞吐、不丢数据、零侵入管线**：无锁有界内存队列 + 分库隔离磁盘 WAL（含坏行隔离熔断）+ 微批写入 + Gzip 压缩 + 尾部智能采样。
- **自研双端零依赖 SDK + 全协议兼容**：
  - `.NET SDK`（`SunLog.Sdk` + `SunLog.Sdk.AspNetCore`，零第三方 NuGet 依赖，两行代码接入）。
  - 前端 `@sunlog/browser`（Vue 3 插件，零运行时依赖，有界离线队列 + 分片 `sendBeacon` 可靠上报）。
  - 原生兼容 **OpenTelemetry OTLP**（`/v1/logs`）与 **Serilog / Seq CLEF**（`/api/events/raw`）。
- **内置 Streamable HTTP MCP Server（`/mcp`）**：纯粹的本地协议桥接（服务端零第三方 LLM 调用、日志不出内网），每位用户可生成专属 `sl_mcp_...` 凭证直连 Cursor / Claude Code / Antigravity，并严格继承所属账号的 RBAC 与项目边界。

---

## 📸 控制台实机截图

<table>
  <tr>
    <td width="50%">
      <strong>总览仪表盘 · Linear 暗夜极客模式</strong><br/>
      <sub>24 小时 ECharts 面积/柱状时序分布、服务异常热点与高频异常</sub>
      <img src="./docs/screenshots/overview-dark.png" alt="SunLog 总览仪表盘（暗夜模式）" width="100%" />
    </td>
    <td width="50%">
      <strong>异常聚合与结构化调用堆栈</strong><br/>
      <sub>结构化调用栈帧、HTTP 请求上下文、用户行为面包屑与链路瀑布</sub>
      <img src="./docs/screenshots/issues-detail.png" alt="SunLog 异常聚合详情" width="100%" />
    </td>
  </tr>
  <tr>
    <td width="50%">
      <strong>原始日志终端流与实时尾随</strong><br/>
      <sub><code>tail -f</code> 风格终端视图、SSE Live Tail、常用查询视图与 Trace 链路胶囊</sub>
      <img src="./docs/screenshots/logs-raw.png" alt="SunLog 原始日志终端流" width="100%" />
    </td>
    <td width="50%">
      <strong>项目管理与 MCP 个人凭证配置</strong><br/>
      <sub>独立数据保留策略、API Key 轮换与一键复制 IDE MCP 配置</sub>
      <img src="./docs/screenshots/mcp-token.png" alt="SunLog MCP 个人凭证弹窗" width="100%" />
    </td>
  </tr>
</table>

<details>
<summary>展开查看「项目管理」完整界面截图</summary>
<p align="center">
  <img src="./docs/screenshots/projects.png" alt="SunLog 项目管理界面" width="100%" />
</p>
</details>

---

## 🏗️ 系统架构

```mermaid
flowchart LR
    subgraph Sources["应用与遥测数据源"]
        NET[".NET / ASP.NET Core SDK"]
        WEB["Browser / Vue 3 SDK"]
        STD["OTLP /v1/logs & CLEF"]
    end

    subgraph Server["SunLog Server (.NET 10 单容器)"]
        ING["摄取网关\n(按 Key/IP 限流 + Gzip)"]
        PIPE["异步摄取管线\n(内存通道 + 磁盘 WAL + 指纹聚合)"]
        ALERT["告警引擎\n(SSRF 防护 + 冷却防风暴)"]
        TAIL["SSE Live Tail 推送"]
        UI["内置 Vue 3 控制台"]
        MCP["Streamable HTTP /mcp\n(RBAC + 10 个工具)"]
    end

    subgraph Storage["统一单库存储层（元数据与海量日志同库存储）"]
        DB["SQLite / MySQL / PostgreSQL\nClickHouse / Apache Doris"]
    end

    NET & WEB & STD --> ING --> PIPE
    PIPE --> DB & ALERT & TAIL
    UI & MCP --> DB
```

---

## 🚀 10 秒 Docker 一键部署

直接拉取已构建好的多架构镜像（`linux/amd64` + `linux/arm64`），无需克隆源码：

```bash
# 方式一：Docker Hub 官方镜像
docker run -d --name sunlog \
  -p 5100:5100 \
  -v sunlog_data:/app/data \
  -e SUNLOG_ADMIN_PASSWORD="ChangeMe#2026" \
  --restart unless-stopped \
  wsunlight55/sunlog:latest

# 方式二：GitHub Container Registry (GHCR)
docker run -d --name sunlog \
  -p 5100:5100 \
  -v sunlog_data:/app/data \
  -e SUNLOG_ADMIN_PASSWORD="ChangeMe#2026" \
  --restart unless-stopped \
  ghcr.io/wangsunlight/sunlog:latest
```

> **持久化建议**：默认使用 Docker 命名卷（`sunlog_data:/app/data`），数据落在原生 Linux `ext4` 上，Windows / macOS / Linux 全平台零权限报错且发挥满血 SQLite WAL 性能（随时可用 `docker cp sunlog:/app/data/sunlog.db ./` 导出备份）。如部署在原生 Linux 本地磁盘（`ext4`/`xfs`），也可按需改为目录挂载 `-v ./sunlog-data:/app/data`。

浏览器访问 **`http://localhost:5100`**，使用默认管理员账号 **`admin` / `admin123`**（或你通过 `SUNLOG_ADMIN_PASSWORD` 指定的密码）登录，在 **项目管理** 中新建项目并获取专属 API Key 后，即可接入 `.NET SDK`、`@sunlog/browser`、OTLP 或 CLEF（所有上报接口强制校验有效项目 API Key）。

> **Docker Hub**：[`wsunlight55/sunlog`](https://hub.docker.com/r/wsunlight55/sunlog) · **GHCR**：[`ghcr.io/wangsunlight/sunlog`](https://github.com/wangsunlight/SunLog/pkgs/container/sunlog)

---

## 🗄️ 五大可插拔存储引擎矩阵

同一个线上镜像 `wsunlight55/sunlog:latest` 只需通过各数据库专属环境变量即可一键切换，**五大引擎全部支持真正单库运行**（业务元数据与海量日志同库存储，ClickHouse / Apache Doris 无需额外本地 SQLite 或外部 MySQL/PG；热点异常聚合按批次合并写入，避免单行高频更新冲击）：

| 存储引擎 | 推荐日日志量 | 核心性能特性 | 切换环境变量 |
| :--- | :--- | :--- | :--- |
| **SQLite 3**（默认） | ≤ 100 万条/天 | 零外部依赖、WAL + FTS5 Trigram 全文检索 | `SUNLOG_STORAGE_PROVIDER=sqlite` |
| **MySQL 8+** | 100 万 ~ 1000 万/天 | InnoDB + `FULLTEXT KEY` + 批量多行入库 | `SUNLOG_STORAGE_PROVIDER=mysql` |
| **PostgreSQL 15+** | 100 万 ~ 3000 万/天 | Npgsql Binary `COPY` + `JSONB` + `GIN` 全文索引 | `SUNLOG_STORAGE_PROVIDER=postgres` |
| **ClickHouse** | 1 亿+ 条/天 | `ReplacingMergeTree` 按天分区 + 范围 `FINAL` + `tokenbf_v1` + BulkCopy | `SUNLOG_STORAGE_PROVIDER=clickhouse` |
| **Apache Doris** | 1 亿+ 条/天 | `UNIQUE KEY` Merge-on-Write + HTTP Stream Load + 倒排索引 | `SUNLOG_STORAGE_PROVIDER=doris` |

<details>
<summary>展开查看：使用线上镜像 <code>wsunlight55/sunlog:latest</code> 连接 MySQL / PostgreSQL / ClickHouse / Apache Doris</summary>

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

# ClickHouse（单库全量模式：日志与业务元数据全存 ClickHouse，零 SQLite）
docker run -d --name sunlog -p 5100:5100 -v sunlog_data:/app/data --restart unless-stopped \
  -e SUNLOG_STORAGE_PROVIDER=clickhouse \
  -e SUNLOG_CLICKHOUSE_HOST=ch-host \
  -e SUNLOG_CLICKHOUSE_PORT=8123 \
  -e SUNLOG_CLICKHOUSE_DATABASE=sunlog \
  -e SUNLOG_CLICKHOUSE_USER=default \
  -e SUNLOG_CLICKHOUSE_PASSWORD="your_pass" \
  -e SUNLOG_ADMIN_PASSWORD="ChangeMe#2026" \
  wsunlight55/sunlog:latest

# Apache Doris（单库全量模式：日志与业务元数据全存 Doris，零 SQLite）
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

> 端口与数据库名均有默认值，可按需省略：MySQL 默认 `3306`、PostgreSQL 默认 `5432`、ClickHouse 默认 `8123`、Apache Doris 默认查询端口 `9030` + HTTP Stream Load 端口 `8030`，数据库默认 `sunlog`；每种数据库还支持各自的 `SUNLOG_<DB>_SSL=true|false` 变量。若账号具备建库权限，首次启动会自动创建目标数据库与全部表结构。

</details>

---

## 🔌 一分钟 SDK 与标准协议接入

### 1. .NET / ASP.NET Core（[`SunLog.Sdk.AspNetCore`](https://www.nuget.org/packages/SunLog.Sdk.AspNetCore) · 支持 `.NET 8 / 9 / 10`）

从 NuGet 官方仓库安装：

```bash
dotnet add package SunLog.Sdk.AspNetCore

# 若为控制台 / Worker 等非 Web 项目，仅安装核心客户端即可：
dotnet add package SunLog.Sdk
```

```csharp
using SunLog.Sdk.AspNetCore;

var builder = WebApplication.CreateBuilder(args);

builder.AddSunLog(opt =>
{
    opt.ServerUrl = "http://localhost:5100";
    opt.ApiKey = "<你的项目 API Key>";
    opt.ServiceName = "order-api";
    opt.Release = "1.0.0";
});

var app = builder.Build();
app.UseSunLog(); // 自动捕获未处理异常、ILogger 日志、HTTP 上下文、TraceId 与慢请求
app.Run();
```

> **SDK 指标说明**：`SentCount` 统计收到 HTTP 成功响应的事件数；`AdmittedCount` / `NotAdmittedCount` 对应服务端入队回执；`UnconfirmedAdmissionCount` 统计成功发送但缺少回执的事件数；`DroppedCount` 统计丢弃或取消的事件数。服务端入队不代表已落盘。

### 2. Vue 3 / 浏览器前端（`@sunlog/browser`）

> 可从 [GitHub Releases](https://github.com/wangsunlight/SunLog/releases) 下载打包好的 `.tgz` 文件本地安装，或直接引用源码目录 `sdks/web/sunlog-browser`。

```ts
import { createApp } from 'vue';
import { SunLogVuePlugin } from '@sunlog/browser';
import App from './App.vue';

const app = createApp(App);
app.use(SunLogVuePlugin, {
  serverUrl: 'http://localhost:5100',
  apiKey: '<你的项目 API Key>',
  serviceName: 'mall-web-vue',
  release: '1.0.0'
});
app.mount('#app');
```

### 3. Serilog / Seq CLEF & OpenTelemetry OTLP 零改造接入

- **Serilog / Seq**：直接复用 `WriteTo.Seq("http://localhost:5100", apiKey: "...")`，服务端原生支持 `POST /api/events/raw`。
- **OpenTelemetry OTLP**：推送 OTLP HTTP/JSON 日志至 `POST http://localhost:5100/v1/logs`（请求头附带 `X-SunLog-Key`）。

---

## 🤖 内置 MCP Server（直连开发 IDE）

支持 Cursor、Claude Code、Antigravity 等 AI IDE 通过 **Streamable HTTP MCP**（JSON-RPC 2.0）直连本地或内网 SunLog（服务端无任何外部大模型调用）：

```json
{
  "mcpServers": {
    "sunlog": {
      "url": "http://localhost:5100/mcp",
      "transport": "streamable-http",
      "headers": {
        "Authorization": "Bearer sl_mcp_<你的个人MCP凭证>"
      }
    }
  }
}
```

> 每位登录用户均可在控制台右上角账号菜单中点击 **「MCP 个人凭证」**（或调用 `POST /api/auth/mcp-token`）创建、轮换或吊销专属的 `sl_mcp_...` 凭证；数据库仅保存 SHA-256 哈希，凭证仅限调用 `/mcp` 并严格继承账号的角色与项目级 RBAC 权限隔离。

### 内置 10 个核心 MCP 工具

| 工具名称 | 功能说明 |
| :--- | :--- |
| `list_projects` | 列出当前用户有权访问的项目清单（仅返回元数据，绝不暴露上报 API Key）。 |
| `get_dashboard_summary` | 按项目、环境与时间窗获取线上健康快照（事件量、错误率、环比变化、活跃异常数、Top 服务热点与高频异常）。 |
| `list_issues` | 按项目、环境、状态（`Open`/`Fixed`/`Ignored`）、活跃态、服务名与关键词检索聚合异常，支持按影响用户数排序。 |
| `get_issue_detail` | 获取指定 Issue 的完整堆栈、HTTP 上下文、用户面包屑、关联链路与团队/AI 排查笔记时间线。 |
| `search_logs` | 按全文关键词、项目、环境、服务名、来源、用户、版本、最小耗时、时间范围、`traceId` 与最低级别检索日志。 |
| `get_surrounding_logs` | 按指定日志 `eventId` 拉取同一服务前后 ±N 秒窗口内的上下文日志（无 TraceId 时的故障现场还原）。 |
| `get_trace_timeline` | 按 `traceId`（可选 `projectId` 隔离）拉取跨前后端与微服务的完整时间线日志。 |
| `list_alerts` | 列出当前用户可见项目的告警规则及近期推送历史（绝不暴露 Webhook 地址与加签密钥）。 |
| `resolve_issue` | 更新异常生命周期状态（`Open`/`Fixed`/`Ignored`）及可选定时忽略 `snoozeHours`（需研发/管理员权限）。 |
| `add_issue_comment` | 将 IDE AI 排查完成的根因分析、修复说明与 Commit / PR 链接直接回写到对应 Issue 的团队时间线中（需研发/管理员权限）。 |

---

## 🔒 生产环境变量与安全基线

| 环境变量 | 默认值 | 说明 |
| :--- | :--- | :--- |
| `ASPNETCORE_URLS` | `http://0.0.0.0:5100` | Kestrel 监听地址与端口。 |
| `SUNLOG_STORAGE_PROVIDER` | `sqlite` | 存储引擎（全引擎单库运行）：`sqlite`、`mysql`、`postgres`、`clickhouse`、`doris`。 |
| `SUNLOG_SQLITE_PATH` | `data/sunlog.db` | SQLite 数据文件路径（容器内默认 `/app/data/sunlog.db`）。 |
| `SUNLOG_MYSQL_*` | `3306` / `sunlog` / `root` | MySQL 专属配置：`SUNLOG_MYSQL_HOST` / `PORT` / `DATABASE` / `USER` / `PASSWORD` / `SSL`。 |
| `SUNLOG_POSTGRES_*` | `5432` / `sunlog` / `postgres` | PostgreSQL 专属配置：`SUNLOG_POSTGRES_HOST` / `PORT` / `DATABASE` / `USER` / `PASSWORD` / `SSL`。 |
| `SUNLOG_CLICKHOUSE_*` | `8123` / `sunlog` / `default` | ClickHouse 专属配置：`SUNLOG_CLICKHOUSE_HOST` / `PORT` / `DATABASE` / `USER` / `PASSWORD` / `SSL`。 |
| `SUNLOG_DORIS_*` | `9030` / `8030` / `sunlog` / `root` | Apache Doris 专属配置：`SUNLOG_DORIS_HOST` / `QUERY_PORT` / `HTTP_PORT` / `DATABASE` / `USER` / `PASSWORD` / `SSL`。 |
| `SUNLOG_ADMIN_PASSWORD` | `admin123` | 首次初始化超级管理员 `admin` 的默认密码。 |
| `SUNLOG_TOKEN_SECRET` | *（自动持久化生成）* | 多副本部署建议显式指定固定 HMAC-SHA256 签名密钥。 |
| `SUNLOG_CORS_ORIGINS` | *（空）* | 允许携带凭证跨域访问控制台 API 的 Origin 列表（逗号分隔；前端遥测上报接口独立通过 `X-SunLog-Key` 鉴权）。 |
| `SUNLOG_TRUSTED_PROXIES` | *（空）* | 反向代理可信 IP / CIDR 列表，用于准确识别 `X-Forwarded-For` 与 HTTPS Cookie。 |
| `SUNLOG_ALLOW_PRIVATE_WEBHOOKS` | `false` | 默认拦截内网/回环/IPv6 映射地址防 SSRF；如需向内网机器人推送再设为 `true`。 |
| `SUNLOG_PUBLIC_BASE_URL` | *（空）* | 控制台公开访问地址（如 `https://log.company.com`），用于飞书/钉钉/企微告警卡片附带异常详情深链（亦可在「系统运维」页动态配置）。 |
| `SUNLOG_DISABLE_AUTH` | `false` | 关闭鉴权开关——**仅限完全隔离的本地开发调试使用**。 |

---

## 📊 实机性能压测基准（默认零配置 SQLite）

通过仓库内置压测工具 `dotnet run --project benchmarks/SunLog.Bench -c Release -- 10000` 在 .NET 10 环境下实测（零外部组件，默认 SQLite WAL + FTS5 Trigram 全文索引）：

| 压测指标 | 实测结果 |
| :--- | :--- |
| **智能堆栈指纹引擎** | **171,514+ 条/秒** |
| **SQLite WAL + FTS5 Trigram 批量写入** | **33,328 条/秒**（1 万条仅 300 ms） |
| **24 小时时序分桶聚合查询** | **6.26 ms**（25 个时间桶） |
| **服务端进程常驻内存（Working Set）** | **84.3 MB** |
| **单万条事件 + FTS5 索引磁盘占用** | **7.80 MB** |

> 业务量级突破千万/亿级时，只需设置 `SUNLOG_STORAGE_PROVIDER=clickhouse` 或 `doris` 即可平滑切换至列式 OLAP 数仓。

---

## 🛠️ 本地源码构建与测试

环境要求：**.NET 10 SDK** 与 **Node.js 20+**。

```bash
# 1. 构建前端 Vue 3 控制台（输出至 src/SunLog.Server/wwwroot）
cd web && npm install && npm run build && cd ..

# 2. 构建前端浏览器 SDK
cd sdks/web/sunlog-browser && npm install && npm run build && cd ../../..

# 3. 运行全套单元测试、安全回归与端到端集成测试（94 项测试）
dotnet test SunLog.sln -c Release

# 4. 启动服务端（默认监听 http://localhost:5100）
dotnet run --project src/SunLog.Server
```

---

## 📄 开源协议

本项目基于 [Apache License 2.0](./LICENSE) 开源，欢迎 Star、Fork 与 PR！
