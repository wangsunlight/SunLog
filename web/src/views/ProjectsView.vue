<script setup lang="ts">
import { computed, onMounted, ref } from 'vue';
import {
  Copy,
  Check,
  Plus,
  Trash2,
  KeyRound,
  Code2,
  Eye,
  EyeOff,
  Send,
  CheckCircle2,
  Loader2,
  RefreshCw
} from 'lucide-vue-next';
import { api, type ProjectInfo } from '@/api';
import { useToast } from '@/composables/useToast';

const emit = defineEmits<{
  (e: 'projects-changed'): void;
}>();

const toast = useToast();
const projects = ref<ProjectInfo[]>([]);
const selectedProjectId = ref<string>('');
const activeSdkTab = ref<'dotnet' | 'vue' | 'sourcemap' | 'clef' | 'otlp' | 'mcp'>('dotnet');
const copiedKey = ref('');
const revealedKeys = ref<Record<string, boolean>>({});
const verifyingIngest = ref(false);
const verifyPassed = ref(false);

const showCreate = ref(false);
const newName = ref('');
const newPlatform = ref('universal');
const newRetention = ref(30);
const formError = ref('');

const serverOrigin = computed(() =>
  typeof window !== 'undefined' ? window.location.origin : 'http://localhost:5100'
);

const activeProject = computed(
  () => projects.value.find((p) => p.id === selectedProjectId.value) ?? projects.value[0]
);

function maskKey(k: string, id: string): string {
  if (revealedKeys.value[id]) return k;
  if (k.length <= 12) return k;
  return `${k.slice(0, 8)}••••••••••••${k.slice(-4)}`;
}

async function loadProjects() {
  try {
    projects.value = await api.getProjects();
    if (!selectedProjectId.value && projects.value.length > 0) {
      selectedProjectId.value = projects.value[0].id;
    }
  } catch (err) {
    toast.error(`加载项目列表失败: ${err instanceof Error ? err.message : String(err)}`);
  }
}

async function createProject() {
  if (!newName.value.trim()) {
    formError.value = '请输入项目名称后再提交';
    return;
  }
  formError.value = '';
  try {
    const created = await api.createProject({
      name: newName.value.trim(),
      platform: newPlatform.value,
      retentionDays: Number(newRetention.value) || 30
    });
    projects.value.push(created);
    selectedProjectId.value = created.id;
    newName.value = '';
    showCreate.value = false;
    emit('projects-changed');
    toast.success(`项目「${created.name}」已创建，API Key 已生成`);
  } catch (err) {
    toast.error(`创建项目失败: ${err instanceof Error ? err.message : String(err)}`);
  }
}

async function rotateKey(p: ProjectInfo) {
  try {
    const updated = await api.rotateProjectKey(p.id);
    projects.value = projects.value.map((x) => (x.id === updated.id ? updated : x));
    revealedKeys.value[updated.id] = true;
    emit('projects-changed');
    toast.success(`项目「${updated.name}」的 API Key 已轮换重置`);
  } catch (err) {
    toast.error(`密钥轮换失败: ${err instanceof Error ? err.message : String(err)}`);
  }
}

async function removeProject(p: ProjectInfo) {
  try {
    await api.deleteProject(p.id);
    projects.value = projects.value.filter((x) => x.id !== p.id);
    if (selectedProjectId.value === p.id) {
      selectedProjectId.value = projects.value[0]?.id ?? '';
    }
    emit('projects-changed');
    toast.success(`已删除项目「${p.name}」`);
  } catch (err) {
    toast.error(`删除失败: ${err instanceof Error ? err.message : String(err)}`);
  }
}

async function sendTestIngest() {
  const proj = activeProject.value;
  if (!proj || verifyingIngest.value) return;
  verifyingIngest.value = true;
  verifyPassed.value = false;
  try {
    const resp = await fetch('/api/v1/ingest', {
      method: 'POST',
      headers: {
        'Content-Type': 'application/json',
        'X-SunLog-Key': proj.apiKey
      },
      body: JSON.stringify({
        level: 'info',
        eventType: 'log',
        serviceName: `${proj.slug}-onboarding`,
        environment: 'development',
        release: '1.0.0',
        message: `SDK 接入连通性自检通过（项目 ${proj.name}）`,
        tags: { source: 'onboarding-wizard' }
      })
    });
    if (!resp.ok) throw new Error(`HTTP ${resp.status}`);
    verifyPassed.value = true;
    toast.success(`测试日志已通过 API Key 鉴权并成功进入摄取管线（HTTP ${resp.status}）`);
  } catch (err) {
    toast.error(`连通性测试失败: ${err instanceof Error ? err.message : String(err)}`);
  } finally {
    verifyingIngest.value = false;
  }
}

async function copyText(text: string, label: string) {
  try {
    await navigator.clipboard.writeText(text);
    copiedKey.value = label;
    toast.success(`${label}已复制到剪贴板`);
    setTimeout(() => {
      if (copiedKey.value === label) copiedKey.value = '';
    }, 1800);
  } catch {
    toast.error('剪贴板写入失败，请手动复制');
  }
}

const sdkTabs = [
  { id: 'dotnet', label: '.NET / ASP.NET Core' },
  { id: 'vue', label: 'Vue 3 / 浏览器 JS' },
  { id: 'sourcemap', label: 'SourceMap 源码还原' },
  { id: 'clef', label: 'Serilog / Seq CLEF' },
  { id: 'otlp', label: 'OpenTelemetry OTLP' },
  { id: 'mcp', label: 'MCP 协议 (IDE 接入)' }
] as const;

const currentSnippet = computed(() => {
  const key = activeProject.value?.apiKey ?? 'sl_demo_default_key_sunlog';
  const url = serverOrigin.value;
  const name = activeProject.value?.slug ?? 'my-service';

  switch (activeSdkTab.value) {
    case 'dotnet':
      return `// 1. 引用 SunLog.Sdk.AspNetCore（零第三方 NuGet 依赖）
// 2. 在 Program.cs 中两行零侵入接入（自动捕获未处理异常、ILogger、HTTP 上下文与 TraceId）
using SunLog.Sdk.AspNetCore;

var builder = WebApplication.CreateBuilder(args);

builder.AddSunLog(opt =>
{
    opt.ServerUrl = "${url}";
    opt.ApiKey = "${key}";
    opt.ServiceName = "${name}";
    opt.Environment = builder.Environment.EnvironmentName.ToLowerInvariant();
    opt.Release = "1.0.0";
});

var app = builder.Build();
app.UseSunLog();
app.Run();`;

    case 'vue':
      return `// 1. 安装前端 SDK: npm i @sunlog/browser（零运行时依赖）
// 2. 在 main.ts 注册 Vue 3 插件（自动捕获组件报错、Promise 异常、点击/路由面包屑与 5xx 接口错误）
import { createApp } from 'vue';
import { SunLogVuePlugin } from '@sunlog/browser';
import App from './App.vue';

const app = createApp(App);

app.use(SunLogVuePlugin, {
  serverUrl: '${url}',
  apiKey: '${key}',
  serviceName: '${name}-web',
  environment: import.meta.env.MODE,
  release: '1.0.0'
});

app.mount('#app');`;

    case 'sourcemap':
      return `# 在 CI/CD 构建完前端（vite build --sourcemap）后，上传 .js.map 到 SunLog：
# 异常详情将自动把压缩堆栈还原至原始 .vue / .ts 文件、精准行号与源码上下文！

curl -X POST "${url}/api/v1/sourcemaps?release=1.0.0&fileName=CheckoutView-a9c2f1.js.map" \\
  -H "X-SunLog-Key: ${key}" \\
  -H "Content-Type: application/json" \\
  --data-binary "@dist/assets/CheckoutView-a9c2f1.js.map"`;

    case 'clef':
      return `// 已有 Serilog 项目？零代码改造直接复用 Seq Sink 协议接入 SunLog：
Log.Logger = new LoggerConfiguration()
    .Enrich.WithProperty("ServiceName", "${name}")
    .WriteTo.Seq("${url}", apiKey: "${key}")
    .CreateLogger();

// 兼容端点: POST ${url}/api/events/raw (Header: X-Seq-ApiKey: ${key})`;

    case 'otlp':
      return `// 标准 OpenTelemetry HTTP/JSON 协议直连（支持 .NET / Go / Java / Python / Rust）
// OTLP Logs Endpoint: ${url}/v1/logs
// Header: X-SunLog-Key: ${key}

builder.Logging.AddOpenTelemetry(logging =>
{
    logging.AddOtlpExporter(opt =>
    {
        opt.Endpoint = new Uri("${url}/v1/logs");
        opt.Headers = "X-SunLog-Key=${key}";
    });
});`;

    case 'mcp':
      return `// 将 SunLog 内置 Streamable HTTP MCP Server 接入 Cursor / Claude Code / Antigravity
// 无需向 SunLog 配置任何外部 LLM 密钥，直接由你的 IDE 读取线上堆栈与链路日志：
{
  "mcpServers": {
    "sunlog": {
      "url": "${url}/mcp",
      "transport": "streamable-http"
    }
  }
}

// 内置工具: list_issues | get_issue_detail | search_logs | get_trace_timeline | resolve_issue`;
  }
});

onMounted(loadProjects);
</script>

<template>
  <div class="sun-enter space-y-5">
    <!-- Projects & API Key Management -->
    <div class="sun-panel p-5 space-y-4">
      <div class="flex flex-wrap items-center justify-between gap-3">
        <div>
          <h2 class="text-sm font-bold" style="color: var(--text-primary)">多应用项目与 API Key 凭证</h2>
          <p class="mt-0.5 text-xs" style="color: var(--text-muted)">
            每个应用拥有独立密钥与数据保留天数；点击任意项目卡片即可自动刷新下方接入向导
          </p>
        </div>
        <button
          type="button"
          class="sun-btn-primary inline-flex items-center gap-1.5 px-3.5 py-2 text-xs"
          @click="showCreate = !showCreate; formError = ''"
        >
          <Plus class="h-3.5 w-3.5" aria-hidden="true" />
          新建项目
        </button>
      </div>

      <!-- Accessible Create Project Form -->
      <div v-if="showCreate" class="sun-inset p-4 space-y-3">
        <div class="grid grid-cols-1 gap-3 sm:grid-cols-4">
          <div class="sm:col-span-2 space-y-1">
            <label for="proj-name" class="block text-[11px] font-medium" style="color: var(--text-secondary)">
              项目名称 <span style="color: var(--status-error)">*</span>
            </label>
            <input
              id="proj-name"
              v-model="newName"
              type="text"
              placeholder="例如：电商订单中台"
              class="sun-input w-full px-3 py-2 text-xs"
              @input="formError = ''"
            />
          </div>

          <div class="space-y-1">
            <label for="proj-platform" class="block text-[11px] font-medium" style="color: var(--text-secondary)">
              技术栈分类
            </label>
            <select id="proj-platform" v-model="newPlatform" class="sun-input w-full px-3 py-2 text-xs">
              <option value="universal">全栈 (.NET + Vue)</option>
              <option value="dotnet">.NET 后端服务</option>
              <option value="web">前端 Web / SPA</option>
            </select>
          </div>

          <div class="space-y-1">
            <label for="proj-retention" class="block text-[11px] font-medium" style="color: var(--text-secondary)">
              日志保留（天）
            </label>
            <div class="flex items-center gap-2">
              <input
                id="proj-retention"
                v-model.number="newRetention"
                type="number"
                min="1"
                max="3650"
                class="sun-input w-20 px-2.5 py-2 font-mono text-xs"
              />
              <button type="button" class="sun-btn-primary flex-1 px-3 py-2 text-xs" @click="createProject">
                创建
              </button>
            </div>
          </div>
        </div>
        <p v-if="formError" class="text-xs font-medium" style="color: var(--status-error)">{{ formError }}</p>
      </div>

      <!-- Project Cards Grid -->
      <div class="grid grid-cols-1 gap-3 md:grid-cols-2 xl:grid-cols-3">
        <div
          v-for="p in projects"
          :key="p.id"
          role="button"
          tabindex="0"
          class="rounded-xl border p-4 transition"
          :style="
            selectedProjectId === p.id
              ? { background: 'var(--brand-soft)', borderColor: 'var(--brand-border)' }
              : { background: 'var(--bg-inset)', borderColor: 'var(--border-subtle)' }
          "
          @click="selectedProjectId = p.id; verifyPassed = false"
          @keydown.enter="selectedProjectId = p.id; verifyPassed = false"
        >
          <div class="flex items-start justify-between gap-2">
            <div class="min-w-0">
              <div class="flex flex-wrap items-center gap-2">
                <span class="truncate text-sm font-bold" style="color: var(--text-primary)">{{ p.name }}</span>
                <span
                  class="sun-badge font-mono uppercase"
                  style="background: var(--bg-surface); color: var(--text-secondary); border-color: var(--border-subtle)"
                >
                  {{ p.platform }}
                </span>
              </div>
              <div class="mt-0.5 font-mono text-[11px]" style="color: var(--text-muted)">
                {{ p.id }} · 保留 {{ p.retentionDays }} 天
              </div>
            </div>

            <button
              v-if="p.id !== 'proj-default'"
              type="button"
              class="rounded-lg p-1.5 transition"
              style="color: var(--text-muted)"
              aria-label="删除项目"
              @click.stop="removeProject(p)"
            >
              <Trash2 class="h-3.5 w-3.5" aria-hidden="true" />
            </button>
          </div>

          <div
            class="mt-3 flex items-center justify-between gap-2 rounded-lg border px-2.5 py-1.5"
            style="background: var(--bg-surface); border-color: var(--border-subtle)"
          >
            <div class="flex min-w-0 items-center gap-1.5 font-mono text-[11px]" style="color: var(--brand-primary)">
              <KeyRound class="h-3 w-3 shrink-0" aria-hidden="true" />
              <span class="truncate">{{ maskKey(p.apiKey, p.id) }}</span>
            </div>
            <div class="flex shrink-0 items-center gap-1">
              <button
                type="button"
                class="rounded p-1 transition"
                style="color: var(--text-muted)"
                :aria-label="revealedKeys[p.id] ? '隐藏 API Key' : '显示明文 API Key'"
                @click.stop="revealedKeys[p.id] = !revealedKeys[p.id]"
              >
                <EyeOff v-if="revealedKeys[p.id]" class="h-3.5 w-3.5" aria-hidden="true" />
                <Eye v-else class="h-3.5 w-3.5" aria-hidden="true" />
              </button>
              <button
                type="button"
                class="rounded p-1 transition"
                style="color: var(--text-muted)"
                aria-label="轮换重置 API Key"
                title="轮换重置 API Key"
                @click.stop="rotateKey(p)"
              >
                <RefreshCw class="h-3.5 w-3.5" aria-hidden="true" />
              </button>
              <button
                type="button"
                class="rounded p-1 transition"
                style="color: var(--text-muted)"
                aria-label="复制 API Key"
                @click.stop="copyText(p.apiKey, `API Key (${p.name})`)"
              >
                <Check v-if="copiedKey === `API Key (${p.name})`" class="h-3.5 w-3.5" style="color: var(--status-live)" aria-hidden="true" />
                <Copy v-else class="h-3.5 w-3.5" aria-hidden="true" />
              </button>
            </div>
          </div>
        </div>
      </div>
    </div>

    <!-- Interactive SDK Onboarding Wizard + Live Connectivity Verifier -->
    <div class="sun-panel p-5 space-y-4">
      <div class="flex flex-wrap items-center justify-between gap-3">
        <div class="flex items-center gap-2.5">
          <div
            class="flex h-8 w-8 shrink-0 items-center justify-center rounded-lg"
            style="background: var(--brand-soft); color: var(--brand-primary)"
          >
            <Code2 class="h-4 w-4" aria-hidden="true" />
          </div>
          <div>
            <h2 class="text-sm font-bold" style="color: var(--text-primary)">
              多语言 SDK 极速接入向导
              <span v-if="activeProject" class="font-mono text-xs font-normal" style="color: var(--brand-primary)">
                · {{ activeProject.name }}
              </span>
            </h2>
            <p class="text-xs" style="color: var(--text-muted)">
              已自动注入当前项目 API Key 与服务地址，复制即用并支持下方一键联调验证
            </p>
          </div>
        </div>

        <div class="flex flex-wrap items-center gap-2">
          <button
            type="button"
            class="inline-flex items-center gap-1.5 rounded-lg border px-3 py-1.5 text-xs font-semibold transition"
            :style="
              verifyPassed
                ? { background: 'var(--status-live-soft)', borderColor: 'var(--status-live-border)', color: 'var(--status-live)' }
                : { background: 'var(--bg-surface-elevated)', borderColor: 'var(--border-default)', color: 'var(--text-primary)' }
            "
            :disabled="verifyingIngest"
            @click="sendTestIngest"
          >
            <Loader2 v-if="verifyingIngest" class="h-3.5 w-3.5 animate-spin" aria-hidden="true" />
            <CheckCircle2 v-else-if="verifyPassed" class="h-3.5 w-3.5" aria-hidden="true" />
            <Send v-else class="h-3.5 w-3.5" aria-hidden="true" />
            <span>{{ verifyPassed ? '联调已通过 (HTTP 202)' : '发送测试事件验证' }}</span>
          </button>

          <button
            type="button"
            class="sun-btn-secondary inline-flex items-center gap-1.5 px-3 py-1.5 text-xs"
            @click="copyText(currentSnippet, '接入代码')"
          >
            <Check v-if="copiedKey === '接入代码'" class="h-3.5 w-3.5" style="color: var(--status-live)" aria-hidden="true" />
            <Copy v-else class="h-3.5 w-3.5" aria-hidden="true" />
            <span>{{ copiedKey === '接入代码' ? '已复制代码' : '复制代码' }}</span>
          </button>
        </div>
      </div>

      <div class="sun-segmented inline-flex flex-wrap items-center" role="tablist" aria-label="SDK 协议选择">
        <button
          v-for="t in sdkTabs"
          :key="t.id"
          type="button"
          role="tab"
          :aria-selected="activeSdkTab === t.id"
          class="rounded-md px-3 py-1.5 text-xs font-medium transition"
          :style="activeSdkTab === t.id ? { background: 'var(--brand-soft)', color: 'var(--brand-primary)' } : { color: 'var(--text-muted)' }"
          @click="activeSdkTab = t.id"
        >
          {{ t.label }}
        </button>
      </div>

      <pre
        class="sun-inset overflow-x-auto p-4 font-mono text-xs leading-relaxed"
        style="color: var(--text-primary)"
      >{{ currentSnippet }}</pre>
    </div>
  </div>
</template>
