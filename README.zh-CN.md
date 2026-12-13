<div align="center">

# ☀️ SunLog

**高性能、多存储可扩展、开箱即用的开源日志与异常追踪平台**

*基于 .NET 10 + Vue 3 构建 · 默认零配置 SQLite · 支持 MySQL / PostgreSQL / ClickHouse / Apache Doris · 自研 .NET & 前端 SDK · 内置 MCP Server*

[English README](./README.md) · [10 秒 Docker 一键启动](#-10-秒-docker-一键部署) · [五大存储引擎](#-五大可插拔存储引擎矩阵) · [SDK 极速接入](#-一分钟-sdk-接入) · [内置 MCP Server](#-内置-mcp-server直连开发-ide)

</div>

---

## ✨ 核心特性

相比传统自建部署动辄需要 Elasticsearch + Redis + Kafka + 8GB 内存的重型方案，**SunLog** 将 ASP.NET Core 后端与 Vue 3 中文控制台打包为**单一轻量级容器**，从个人/中小团队零配置 SQLite 起步，业务增长后无需改写任何业务代码即可平滑扩展至亿级 OLAP 数仓：

- **单容器一键部署**：内置 Vue 3 + **shadcn-vue**（Reka UI + Tailwind CSS v4）+ ECharts 现代开发者风格控制台（默认清爽浅色 + Linear 暗夜极客主题一键秒切），内置直观的 **原始日志终端流 Tab** 与结构化表格双视图，`docker compose up -d` 10 秒可用。
- **完整用户体系与项目级 RBAC 权限隔离**：默认开启认证鉴权（首次启动自动初始化 `admin / admin123`），采用 PBKDF2-SHA256 加盐哈希与 HMAC-SHA256 会话签名，支持 **超级管理员 / 研发成员 / 只读成员** 三级角色与细粒度项目访问授权（全面覆盖控制台接口与 `/mcp`）。
- **五大数据库插件化存储（支持单库与混合 OLAP 模式）**：
  - **SQLite 3**（默认零配置）：WAL 并发模式 + FTS5 全文检索。
  - **MySQL 8+**：InnoDB + `FULLTEXT KEY` + 批量多行极速写入。
  - **PostgreSQL 15+**：Npgsql Binary `COPY` 极速导入 + `JSONB` + `GIN` 全文索引。
  - **ClickHouse**：`ReplacingMergeTree` 按天分区 + `FINAL` 去重 + `tokenbf_v1` 索引 + `ClickHouseBulkCopy`。
  - **Apache Doris**：`UNIQUE KEY` Merge-on-Write + 原生 HTTP Stream Load（自动处理 307 FE→BE 重定向）+ 倒排全文索引 + MySQL 协议查询。
- **Exceptionless 级智能堆栈指纹聚合**：自动剥离 C# 异步状态机噪声（`<CreateAsync>d__14.MoveNext()`）、动态 GUID/订单号与前端 V8 框架帧，自动聚合重复报错并精准监测 **已修复 → 版本回归（Regressed）**。
- **高吞吐、不丢数据、零侵入管线**：无锁有界内存队列 + 本地磁盘 WAL 持久化 + 微批写入 + Gzip 压缩传输 + 尾部智能采样 + 入库前 **PII 敏感凭据自动脱敏**（自动擦除 JWT、API Key、Bearer Token 与数据库连接密码）。
- **自研双端零依赖 SDK + 全协议兼容**：
  - 自研 `.NET SDK`（`SunLog.Sdk` + `SunLog.Sdk.AspNetCore`，零第三方 NuGet 依赖，两行代码接入）。
  - 自研前端 `@sunlog/browser`（支持 Vue 3 插件，自动采集组件报错、Promise 拒绝、点击/路由面包屑与 5xx 请求，页面关闭前通过 `sendBeacon` 可靠上报）。
  - 开箱兼容 **OpenTelemetry OTLP**（`/v1/logs`）与 **Serilog / Seq CLEF**（`/api/events/raw`）。
- **内置原生 MCP Server（`/mcp`）**：纯粹的协议桥接（服务端零第三方 LLM 调用、日志不出内网），支持 Cursor / Claude Code / Antigravity 等 IDE 直接读取线上聚合堆栈、SourceMap 还原源码与项目隔离的分布式链路。

---

## 🚀 10 秒 Docker 一键部署

```bash
git clone https://github.com/wangsunlight/SunLog.git
cd SunLog
docker compose up -d
```

浏览器访问 **`http://localhost:5100`**，使用默认管理员账号 **`admin` / `admin123`** 登录（首次登录请及时修改密码），在 **项目管理** 中获取 API Key 并接入 `.NET SDK`、`@sunlog/browser`、OTLP 或 CLEF 上报后即可查看：
1. 24 小时 ECharts 异常尖峰趋势图与服务热点排行
2. `.NET` 后端超时、空引用与 `Vue 3` 前端报错自动聚合与去重
3. 直观的等宽 **原始日志 Tab**（高亮搜索、内联堆栈、实时流、右侧抽屉详情）与跨前后端 `TraceId` 链路联动
4. 独立项目管理、告警规则、用户角色与项目级权限隔离

> **默认管理员账号**：`admin` / `admin123`（可通过 `SUNLOG_ADMIN_PASSWORD` 覆盖） · **默认示例项目 API Key**：`sl_demo_default_key_sunlog`

---

## 🗄️ 五大可插拔存储引擎矩阵

通过环境变量或内置 `docker-compose.databases.yml` Profiles 一键切换，无需重新编译：

| 存储引擎 | 部署形态 | 推荐日日志量 | 核心性能特性 | 一键启动命令 |
| :--- | :--- | :--- | :--- | :--- |
| **SQLite 3**（默认） | 单库一体化 | ≤ 100 万条/天 | 零外部依赖、WAL + FTS5 全文检索 | `docker compose up -d` |
| **MySQL 8+** | 单库一体化 | 100 万 ~ 1000 万/天 | InnoDB + `FULLTEXT KEY` + 批量多行入库 | `docker compose -f docker-compose.databases.yml --profile mysql up -d` |
| **PostgreSQL 15+** | 单库一体化 | 100 万 ~ 3000 万/天 | Npgsql Binary `COPY` + JSONB + GIN 全文索引 | `docker compose -f docker-compose.databases.yml --profile postgres up -d` |
| **ClickHouse** | 混合 OLAP | 1 亿+ 条/天 | `ReplacingMergeTree` 按天分区 + `FINAL` + BloomFilter + BulkCopy | `docker compose -f docker-compose.databases.yml --profile clickhouse up -d` |
| **Apache Doris** | 混合 OLAP | 1 亿+ 条/天 | `UNIQUE KEY` Merge-on-Write + HTTP Stream Load + 倒排索引 | `docker compose -f docker-compose.databases.yml --profile doris up -d` |

---

## 🔌 一分钟 SDK 接入

### 1. .NET / ASP.NET Core（两行接入）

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
app.UseSunLog(); // 自动捕获未处理异常、ILogger 日志、HTTP 上下文、TraceId 与慢请求
app.Run();
```

.NET SDK 的 `SentCount` 统计收到 HTTP 成功响应的日志数。`AdmittedCount` 和 `NotAdmittedCount` 分别统计服务端确认入队和未入队的日志数；成功发送但没有有效回执的日志记为 `UnconfirmedAdmissionCount`。入队不代表已落盘。

### 2. Vue 3 / 浏览器前端（`@sunlog/browser`）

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

### 3. Serilog / Seq & OpenTelemetry OTLP 零改造接入

- **Serilog / Seq**：直接复用 `WriteTo.Seq("http://localhost:5100", apiKey: "...")`，服务端原生支持 `POST /api/events/raw`。
- **OpenTelemetry OTLP**：推送 OTLP HTTP/JSON 日志至 `POST http://localhost:5100/v1/logs`（请求头附带 `X-SunLog-Key`）。

---

## 🔌 内置 MCP Server（直连开发 IDE）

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

> 每位登录用户均可在控制台右上角账号菜单中点击 **「MCP 个人凭证」**（或调用 `POST /api/auth/mcp-token`）创建、轮换或吊销专属的 `sl_mcp_...` 凭证；个人凭证仅限调用 `/mcp` 接口并自动继承所属账号的角色与项目级 RBAC 权限隔离。

内置 5 个高频工具：`list_issues`、`get_issue_detail`、`search_logs`、`get_trace_timeline`、`resolve_issue`。

---

## 🛠️ 本地源码构建与测试

环境要求：**.NET 10 SDK** 与 **Node.js 20+**。

```bash
# 1. 构建前端 Vue 3 控制台（输出至 src/SunLog.Server/wwwroot）
cd web && npm install && npm run build && cd ..

# 2. 构建前端浏览器 SDK
cd sdks/web/sunlog-browser && npm install && npm run build && cd ../../..

# 3. 运行全套单元测试与端到端集成测试
dotnet test SunLog.sln -c Release

# 4. 启动服务端（默认监听 http://localhost:5100）
dotnet run --project src/SunLog.Server
```

---

## 📊 实机性能压测基准（默认零配置 SQLite）

通过仓库内置压测工具 `dotnet run --project benchmarks/SunLog.Bench -c Release -- 10000` 在 .NET 10 环境下实测（零外部组件，默认 SQLite WAL + FTS5 Trigram 全文索引）：

| 压测指标 | 实测结果 |
| :--- | :--- |
| **PII 自动脱敏 + 智能堆栈指纹引擎** | **171,514 条/秒**（1 万条仅 58 ms） |
| **SQLite WAL + FTS5 Trigram 批量写入** | **33,328 条/秒**（1 万条仅 300 ms） |
| **24 小时时序分桶聚合查询** | **6.26 ms**（25 个时间桶） |
| **服务端进程常驻内存（Working Set）** | **84.3 MB** |
| **单万条事件 + FTS5 索引磁盘占用** | **7.80 MB** |

> 若业务量级突破千万/亿级，只需配置环境变量 `SUNLOG_EVENT_PROVIDER=clickhouse` 或 `doris` 即可平滑切换至列式 OLAP 数仓。

---

## 🔒 生产安全基线与前端 SourceMap 源码还原

- **默认启用的用户认证与 RBAC 鉴权**：首次启动自动创建超级管理员 `admin`（默认密码 `admin123`，可通过环境变量 `SUNLOG_ADMIN_PASSWORD` 覆盖，并配置 `SUNLOG_TOKEN_SECRET` 固定签名密钥）；支持管理员后台统一创建成员账号、分配角色（超级管理员 / 研发成员 / 只读成员）及细粒度项目访问权限，严格保护所有 `/api/*` 与 `/mcp` 接口（仅本地隔离测试可按需设置 `SUNLOG_DISABLE_AUTH=true`）。
- **强制 API Key 与限流保护**：配置 `SUNLOG_REQUIRE_API_KEY=true` 禁止匿名上报；内置按 Key / IP 维度的摄取限流与载荷上限保护（超限返回 `429` / `413`），畸形 JSON 返回规范 `400`。
- **SourceMap v3 源码还原**：CI 构建后调用 `POST /api/v1/sourcemaps?release=1.0.0&fileName=app.js.map` 上传 `.map`，前端压缩报错自动还原至原始 `.vue`/`.ts` 文件路径、精准行号与上下文代码片段。

---

## 📄 开源协议

本项目基于 [Apache License 2.0](./LICENSE) 开源，欢迎 Star、Fork 与 PR！
