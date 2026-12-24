# AGENTS.md — SunLog AI 开发规范

本文件用于规范 AI 编程助手（Cursor、Claude Code、Codex、GitHub Copilot、Antigravity 等）在 **SunLog** 仓库中的代码修改、测试验证与协作行为。改动前请先阅读对应模块源码与测试，严格遵守以下架构红线与工程标准。

---

## 1. 项目概览与目录结构

**SunLog** 是基于 **.NET 10 + Vue 3** 的单容器开源日志与异常追踪平台，默认零配置 SQLite，支持五大存储引擎单库运行、自研零依赖 .NET/浏览器 SDK，以及基于官方 SDK 的无状态 Streamable HTTP MCP Server（`/mcp`）。

| 路径 | 职责 | 技术栈 / 说明 |
| :--- | :--- | :--- |
| `src/SunLog.Core` | 领域模型、存储抽象（`ISunLogEventStore` / `ISunLogMetadataStore`）、堆栈指纹引擎、安全与 JSON 配置 | .NET 10，无外部数据库依赖 |
| `src/SunLog.Pipeline` | 异步摄取管线、有界队列、分库磁盘 WAL、微批入库、SSE Live Tail、告警引擎 | .NET 10 |
| `src/SunLog.Storage.Common` | Dapper 公共基类（`DapperEventStore`、`DapperRelationalStore`、`DapperOlapStore`、`OlapStackBatchMerge`） | .NET 10 + Dapper |
| `src/SunLog.Storage.{Sqlite,MySql,PostgreSql,ClickHouse,Doris}` | 五大存储引擎实现（均同时实现事件存储与元数据存储） | 单库全量模式 |
| `src/SunLog.Server` | ASP.NET Core 服务端、REST API、摄取网关（Native/OTLP/CLEF）、RBAC 中间件、`/mcp` 服务 | .NET 10 + `ModelContextProtocol.AspNetCore` |
| `sdks/dotnet/SunLog.Sdk*` | 对外发布的 .NET / ASP.NET Core 客户端 SDK（NuGet） | 多目标 `net8.0;net9.0;net10.0`，**零第三方依赖** |
| `sdks/web/sunlog-browser` | 浏览器 / Vue 3 前端 SDK（`@sunlog/browser`） | TypeScript，**零运行时依赖** |
| `web` | 内置中文 Web 控制台 | Vue 3.5 + TS 5.8 + Tailwind CSS v4 + Reka UI + ECharts 5 |
| `tests/SunLog.Tests` | 单元测试、多存储契约测试、安全与审计回归、MCP 互操作与端到端测试 | xUnit + `WebApplicationFactory<Program>` |
| `samples/SunLog.Sample.WebApi` | SDK 接入示例项目 | .NET 10 |
| `benchmarks/SunLog.Bench` | 堆栈指纹、SQLite 写入与查询性能压测工具 | .NET 10 |

---

## 2. 构建、运行与验收命令

所有命令对齐 `.github/workflows/ci.yml`。环境要求：**.NET 10 SDK**、**Node.js 20+**（CI/Docker 使用 Node 22）。

```bash
# 1. 构建与类型检查浏览器 SDK
cd sdks/web/sunlog-browser && npm install --no-audit --no-fund && npm run typecheck && npm run build && cd ../../..

# 2. 类型检查并构建 Vue 3 控制台（产物输出到 src/SunLog.Server/wwwroot，已 gitignore）
cd web && npm install --no-audit --no-fund && npm run build && cd ..

# 3. 编译整个 .NET 解决方案（必须 0 Warning）
dotnet build SunLog.sln -c Release

# 4. 运行全量测试套件
dotnet test SunLog.sln -c Release --no-build

# 定向运行单个测试类或用例（开发调试期）
dotnet test tests/SunLog.Tests/SunLog.Tests.csproj --filter "FullyQualifiedName~McpSdkInteropTests"

# 本地联调（后端默认 http://0.0.0.0:5100；前端 Vite 5173 自动代理 /api、/v1、/mcp、/health）
dotnet run --project src/SunLog.Server
cd web && npm run dev

# 性能压测（涉及热点路径、指纹引擎或存储写入优化时运行）
dotnet run --project benchmarks/SunLog.Bench -c Release -- 10000
```

**交付前最低验收门槛**：
- 修改任何 `.cs` / `.csproj` / `.props`：必须运行 `dotnet build SunLog.sln -c Release`（**0 Warning**）与 `dotnet test SunLog.sln -c Release --no-build` 全部通过。
- 修改 `web/**`：必须运行 `cd web && npm run build`（含 `vue-tsc --noEmit`）通过。
- 修改 `sdks/web/sunlog-browser/**`：必须运行 `cd sdks/web/sunlog-browser && npm run typecheck && npm run build` 通过。
- 修改 `Dockerfile` 或部署脚本：确认多阶段构建与运行镜像兼容要求未被破坏。

---

## 3. 架构红线与核心不变量

以下不变量不得在未经明确需求批准的情况下破坏：

1. **全五大引擎真正单库运行**
   - SQLite、MySQL、PostgreSQL、ClickHouse、Apache Doris 全部由 `StorageFactory` 按各库专属环境变量 `SUNLOG_<DB>_*`（见 `SunLogOptionsBinder`）实例化，业务元数据与日志事件同库存储。
   - **禁止**为 ClickHouse 或 Apache Doris 引入 SQLite 副库或双库回退逻辑。
2. **五大存储契约与幂等语义同步**
   - 修改 `ISunLogEventStore`、`ISunLogMetadataStore`、核心模型或表结构时，必须同步覆盖关系型（`DapperRelationalStore` + SQLite/MySQL/PostgreSQL DDL）与 OLAP（`DapperOlapStore` + ClickHouse/Doris 分域 `partial` 文件）。
   - 必须保持 `WriteBatchIdempotentAsync` 与 `UpsertStackOccurrence(sBatch)Async` 的幂等防重计语义（防止 SDK 重试或 WAL 重放导致重复计数或跨项目覆盖）。
   - OLAP 存储（ClickHouse / Doris）必须保留批次合并写入（`SupportsBatchedStackUpsert` + `DapperOlapStore.ComputeStackBatchMerge`），禁止对热点异常执行逐条高频单行更新。
3. **摄取管线可靠性与隔离**
   - 修改 `SunLogIngestionPipeline` / `DiskWalBuffer` 时，必须维持：按 `TargetFingerprint` 隔离磁盘 WAL 目录、坏行隔离熔断（避免永久毒丸行导致无限重放）、项目删除时通过 `ExecuteWithFlushLockAsync` 与 `MarkProjectDeleted` 防止在途批次写回僵尸数据。
4. **官方 MCP SDK（无状态 Streamable HTTP）**
   - `/mcp` 必须使用 `ModelContextProtocol.AspNetCore` 无状态传输（`SunLogMcpEndpointExtensions` + `SunLogMcpTools`），**禁止**手写 JSON-RPC/MCP 协议解析。
   - 保持请求体 `512 KB` 上限（`MaxMcpPayloadBytes`）与限流策略（`McpRateLimitPolicy`）；SunLog MCP 是纯本地协议桥接，**禁止**在服务端引入外部大模型 API 调用。
   - 新增或修改 MCP 工具必须显式标注 `[McpServerTool(..., ReadOnly, Idempotent, Destructive, OpenWorld)]` 与中文 `[Description]`，并同步测试与文档。
5. **双端 SDK 零依赖约束**
   - `sdks/dotnet/SunLog.Sdk` 与 `sdks/dotnet/SunLog.Sdk.AspNetCore` 必须维持多目标 `net8.0;net9.0;net10.0`、**零第三方 NuGet 依赖**，以及全部公开 API 的完整 XML 文档注释（已开启 `GenerateDocumentationFile=true`）。
   - `sdks/web/sunlog-browser`（`@sunlog/browser`）必须维持**零运行时依赖**（`package.json` 不得新增 `dependencies`），并保留同源默认 `traceparent` 传播与降级上报机制。
6. **Docker 运行时兼容性红线**
   - `Dockerfile` 的运行时基础镜像必须固定为 `mcr.microsoft.com/dotnet/aspnet:10.0-noble`（Ubuntu 24.04 glibc），**禁止切回 Alpine / musl**（规避 CentOS 7 kernel 3.10 + Docker 默认 seccomp 下 `pwritev2(RWF_NOAPPEND)` 触发 `EPERM / SQLITE_IOERR_WRITE 778`）。
   - 保持 `SqliteSunLogStorage` 的 bind-mount 兼容降级链与 `docker-compose.yml` 默认命名卷（`sunlog_data:/app/data`）推荐配置。

---

## 4. 安全与 RBAC 基线

1. **全上报接口强制 Project API Key 鉴权**
   - `/api/v1/ingest`、`/v1/logs`、`/api/events/raw` 必须经 `IngestProjectResolver` 校验有效项目 API Key，**禁止**恢复默认项目（如 `proj-default`）或允许无 Key 上报。
2. **Fail-Closed 认证与路径归一化**
   - `SunLogAuthMiddleware` 统一保护 `/api/*`（公开白名单除外）与 `/mcp*`，路径判断必须先做尾部 `/` 归一化，防范路由绕过。
   - 处于 `MustChangePassword` 状态的用户，除 `/api/auth/*` 外必须一律返回 `403` 与 `code: "PASSWORD_CHANGE_REQUIRED"`。
   - 禁止在默认配置、测试夹具以外或生产示例中开启 `SUNLOG_DISABLE_AUTH=true`。
3. **个人 MCP 凭证边界**
   - `sl_mcp_...` 凭证仅存储 SHA-256 哈希，仅允许用于 `/mcp*`，**禁止**放行到任何 `/api/*` 控制台接口。
   - `SunLogMcpTools` 在认证上下文缺失时必须 fail-closed；MCP 工具返回值**绝不可暴露**项目上报 API Key、告警 Webhook URL 或加签密钥。
4. **SQL 下推项目级隔离**
   - 所有控制台接口、SSE Live Tail、分析统计与 MCP 工具必须通过 `ResolveProjectScope` 校验范围，并将 `AllowedProjectIds` **下推至 SQL `WHERE` 条件**；若可访问集合为空，必须直接短路返回空结果，禁止全表查出后再在内存中过滤。
5. **角色分级与审计日志**
   - 异常状态流转与评论等写操作需校验 `CanWriteIssues`（`Developer` / `Admin`）；项目、用户、告警规则、系统配置管理需校验 `IsAdmin`。
   - 敏感管理与安全操作须调用 `SunLogControllerBase.RecordAuditAsync` 落审计日志，且审计写入异常不得导致主业务失败。
6. **外发 Webhook SSRF 防护**
   - 所有告警 Webhook 校验与发送必须经过 `AlertWebhookGuard.ValidateUrlFormat` 与 `AlertWebhookGuard.CreateHardenedHttpClient`（禁用自动重定向、阻断 DNS Rebinding 及内网/回环/云元数据 IP），默认 `SUNLOG_ALLOW_PRIVATE_WEBHOOKS=false`。
7. **敏感信息防护**
   - 禁止提交真实密码、Token、私钥或内部地址；禁止在日志、异常响应或测试断言输出中打印明文凭据。

---

## 5. 后端 .NET 编码规范

1. **严格单文件单类型（One-Class-Per-File）**
   - 每个 `.cs` 文件只定义一个顶层类型（`class` / `record` / `struct` / `enum` / `interface`），文件名与类型名完全一致。
   - 较大的存储实现按领域拆分为高内聚的 `partial` 文件（参考 `ClickHouseEventStore.{cs,Schema.cs,Projects.cs,Issues.cs,Alerts.cs,Users.cs}` 与 `Rows/*.cs`）。
2. **零警告与静态分析强制执行**
   - `Directory.Build.props` 已全局启用 `Nullable=enable`、`ImplicitUsings=enable`、`EnableNETAnalyzers=true`、`AnalysisLevel=latest-recommended`、`EnforceCodeStyleInBuild=true`。
   - **禁止**引入新的编译器、代码风格或分析器警告，**禁止**为了省事随意添加 `#pragma warning disable` 或 `<NoWarn>`。
3. **集中式包版本管理（CPM）**
   - 仓库启用 `ManagePackageVersionsCentrally=true`；所有 NuGet 包版本统一维护在根目录 `Directory.Packages.props`，各 `.csproj` 中的 `<PackageReference>` **禁止**指定 `Version`。
4. **代码风格与惯用法（对齐 `.editorconfig`）**
   - 4 空格缩进、LF 换行、UTF-8；文件范围命名空间（`namespace X;`）、`using` 在命名空间外、`System.*` 排在最前。
   - 强制显式访问修饰符、使用预定义基元类型（`string`、`int`）、优先 `readonly` 字段、接口以 `I` 开头、私有实例字段用 `_camelCase`。
   - 生产代码日志统一采用源生成 `[LoggerMessage(...)]`（遵循 `CA1848` / `CA1873`）；数字与日期解析/格式化使用 `CultureInfo.InvariantCulture`；参数守卫优先 `ArgumentNullException.ThrowIfNull` / `ArgumentException.ThrowIfNullOrWhiteSpace`。
   - JSON 序列化统一复用 `SunLogJson.Default` / `SunLogJson.Configure`（camelCase、忽略 null、枚举 camelCase 字符串）。
   - Controller 继承 `SunLogControllerBase`，显式校验输入并返回本地化中文错误对象 `{ error = "..." }`（服务端已设置 `SuppressModelStateInvalidFilter = true`）。
   - 新增配置项须同时更新 `appsettings.json`、`SunLogOptionsBinder` 对应环境变量映射、与文档。

---

## 6. 前端 Vue 3 控制台规范

1. **技术栈与写法**
   - 使用 Vue 3.5 `<script setup lang="ts">` 与严格 TypeScript（`web/tsconfig.json` 已开启 `strict: true`），2 空格缩进、LF 换行，统一使用 `@/*` 路径别名。
   - 优先复用 `web/src/components/ui/Ui*.vue`（基于 Reka UI + `class-variance-authority` + `cn()`）及 `web/src/composables/*`、`web/src/lib/*`，不重复造基础弹窗/按钮/表格控件。
2. **API 契约与类型同步**
   - 所有后端 HTTP 请求与 TS 类型定义集中在 `web/src/api.ts`。变更服务端 Controller 路由、查询参数、响应结构或枚举时，必须同步更新 `web/src/api.ts` 与关联视图。
3. **浅色/暗夜双主题与视觉一致性**
   - 严格使用 `web/src/style.css` 定义的语义化 CSS 变量与 Tailwind CSS v4 Token（默认浅色 + `.dark` 暗夜模式），禁止硬编码在暗黑模式下低对比度的颜色值。
   - 用户面向文案与提示保持自然、简洁的中文风格，与现有控制台一致。
4. **禁止提交构建产物**
   - `web` 构建产物输出到 `src/SunLog.Server/wwwroot/`，其中 `assets/` 与 `index.html` 已被 `.gitignore` 忽略，禁止使用 `git add -f` 提交编译产物。

---

## 7. 测试规范

- 使用 **xUnit** 与 `tests/SunLog.Tests/TestHarness.cs` 搭建隔离测试环境（独立临时目录 + `Testing` 环境 SQLite，测试结束后清理，禁止污染仓库内 `data/`）。
- 测试方法命名采用 `Unit_Scenario_Expected` 风格（`.editorconfig` 仅为 `tests/**/*.cs` 放宽 `CA1707`、`CA1848`、`CA1873`）。
- **改动必须对应回归测试**：
  - 存储接口 / SQL / Schema / OLAP 逻辑 → `MultiStorageContractTests`、`DapperStorageTests`、`ClickHouseDapperTests`、`SqliteCompatibilityFallbackTests`
  - 认证 / RBAC / 审计 / SSRF 防护 → `UserAuthAndRbacTests`、`M3GovernanceAndSecurityTests`、`SecurityAndAuditRegressionTests`
  - MCP 工具 / SDK 互操作 → `M1ProductionAndMcpV2Tests`、`McpSdkInteropTests`
  - 摄取管线 / WAL / 限流配额 / SDK → `ReliabilityAndIsolationTests`、`ProductionHardeningTests`、`ServerAndSdkE2ETests`、`SunLogSdkAdmissionTests`、`StackFingerprintTests`

---

## 8. 版本管理、Git 规范与文档同步

1. **Conventional Commits**
   - 提交信息使用英文 Conventional Commits 格式，例如：
     - `feat(storage): ...`
     - `fix(sqlite): ...`
     - `refactor(mcp,dotnet): ...`
     - `docs(readme): ...`
     - `ci(docker): ...`
     - `chore(release): ...`
2. **版本号单一来源**
   - .NET 服务端与 .NET SDK 版本统一由根目录 `Directory.Build.props` 的 `<Version>` 控制；运行时通过 `SunLogVersion.Current` 读取，**禁止**在代码或接口中硬编码版本号。
   - 浏览器 SDK 版本维护在 `sdks/web/sunlog-browser/package.json`（及 `package-lock.json`）。
   - 发布由推送 `v*` Git Tag 触发 `.github/workflows/release.yml`（构建多架构 Docker 镜像、NuGet OIDC 发布、npm/tgz 打包与 GitHub Release）。未经用户明确指令，**禁止**自行打 tag 或推送远端。
3. **双语文档同步**
   - 涉及环境变量、存储引擎配置、SDK 用法、MCP 工具清单或部署命令变更时，须同步更新 `README.md` 与 `README.zh-CN.md`。
4. **行尾与工作区整洁**
   - 严格遵守 `.gitattributes`（绝大多数文本文件使用 LF，仅 `.bat` / `.cmd` / `.ps1` 使用 CRLF）。
   - 提交前检查 `git status`，确保不含 `*.db`、`*.wal`、`data/`、`TestResults/` 等本地临时文件。

---

## 9. AI 协作工作流约定

1. **先读后改，最小改动**：修改前先阅读接口定义、已有实现与对应测试；聚焦当前任务范围，不顺手重构无关代码或格式化未改动文件。
2. **高风险变更先确认**：涉及破坏性 API/Schema 变更、删除已有配置/路由、新增第三方依赖（尤其是 SDK 或核心项目）或放宽安全限制时，必须先向开发者说明影响并征得确认。
3. **如实汇报验证结果**：最终回复需简明列出改动文件与实际执行过的构建/测试命令及结果；未执行的验证项必须明确说明，严禁虚报通过。
