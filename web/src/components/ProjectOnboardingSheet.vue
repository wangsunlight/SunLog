<script setup lang="ts">
import { computed, ref, watch } from 'vue';
import { toast } from 'vue-sonner';
import { ArrowRight, Check, Copy, FlaskConical, Terminal } from 'lucide-vue-next';
import { api, type ProjectInfo } from '@/api';
import { toastError } from '@/lib/meta';
import { getOrigin, isMaskedKey } from '@/lib/format';
import { useCopyFeedback } from '@/composables/useCopyFeedback';
import UiSheet from '@/components/ui/UiSheet.vue';
import UiButton from '@/components/ui/UiButton.vue';
import UiBadge from '@/components/ui/UiBadge.vue';
import UiTabs from '@/components/ui/UiTabs.vue';

const props = defineProps<{
  open: boolean;
  project: ProjectInfo | null;
  canWrite: boolean;
}>();

const emit = defineEmits<{
  (e: 'update:open', value: boolean): void;
  (e: 'jump-trace', traceId: string): void;
}>();

type GuideTab = 'dotnet' | 'vue' | 'web' | 'otlp' | 'serilog' | 'curl';
const activeTab = ref<GuideTab>('dotnet');
const { copiedKey, copy: copyCode } = useCopyFeedback();
const testing = ref(false);
const lastTestResult = ref<{ eventId: string; traceId: string } | null>(null);

const guideTabOptions = [
  { value: 'dotnet', label: '.NET SDK' },
  { value: 'vue', label: 'Vue 3' },
  { value: 'web', label: 'React / Web' },
  { value: 'otlp', label: 'OTLP 多语言' },
  { value: 'serilog', label: 'Serilog / Seq' },
  { value: 'curl', label: 'cURL 测试' }
];

const serverUrl = computed(() => getOrigin());
const isMasked = computed(() => isMaskedKey(props.project?.apiKey));

const effectiveKey = computed(() =>
  isMasked.value ? '<请向管理员获取项目_API_Key>' : props.project?.apiKey || '<API_KEY>'
);

const serviceSlug = computed(() => props.project?.slug || 'my-service');

const snippets = computed<Record<GuideTab, { title: string; install?: string; code: string; tip: string }>>(() => ({
  dotnet: {
    title: '.NET / ASP.NET Core（两行接入）',
    install: 'dotnet add package SunLog.Sdk.AspNetCore',
    code: `using SunLog.Sdk.AspNetCore;

var builder = WebApplication.CreateBuilder(args);

builder.AddSunLog(opt =>
{
    opt.ServerUrl = "${serverUrl.value}";
    opt.ApiKey = "${effectiveKey.value}";
    opt.ServiceName = "${serviceSlug.value}";
    opt.Environment = builder.Environment.EnvironmentName.ToLowerInvariant();
    opt.Release = "1.0.0";
});

var app = builder.Build();
app.UseSunLog(); // 自动捕获未处理异常、ILogger 日志、HTTP 上下文、TraceId 与慢请求
app.Run();`,
    tip: '自动附带 W3C Activity TraceId，支持 Gzip 压缩、非阻塞微批上报与优雅停机排空。'
  },
  vue: {
    title: 'Vue 3 前端应用（@sunlog/browser）',
    install: 'npm install @sunlog/browser',
    code: `import { createApp } from 'vue';
import { SunLogVuePlugin } from '@sunlog/browser';
import App from './App.vue';

const app = createApp(App);
app.use(SunLogVuePlugin, {
  serverUrl: '${serverUrl.value}',
  apiKey: '${effectiveKey.value}',
  serviceName: '${serviceSlug.value}',
  environment: import.meta.env.MODE,
  release: '1.0.0'
});
app.mount('#app');`,
    tip: '自动采集 Vue 组件异常、未捕获 Promise 拒绝、点击/路由面包屑与 5xx 请求。'
  },
  web: {
    title: 'React / 通用浏览器前端',
    install: 'npm install @sunlog/browser',
    code: `import { createRoot } from 'react-dom/client';
import { initSunLog, createReactErrorHandler } from '@sunlog/browser';

export const sunlog = initSunLog({
  serverUrl: '${serverUrl.value}',
  apiKey: '${effectiveKey.value}',
  serviceName: '${serviceSlug.value}',
  environment: 'production',
  release: '1.1.0',
  // 自动为同源或白名单 API 注入 W3C traceparent，与后端链路自动串联
  tracePropagationTargets: ['/api']
});

sunlog.setUser('user-1001', 'dev@company.com');

// React 19 一行接入（或用于 ErrorBoundary.componentDidCatch）
const onError = createReactErrorHandler(sunlog);
createRoot(document.getElementById('root')!, {
  onUncaughtError: onError,
  onCaughtError: onError
}).render(<App />);`,
    tip: '自动拦截 fetch 与 XMLHttpRequest（兼容 Axios）、透传 W3C traceparent，并内置 ResizeObserver 防噪与 sendBeacon 离页可靠冲刷。'
  },
  otlp: {
    title: 'OpenTelemetry OTLP（Java / Go / Python / Node.js）',
    code: `# 设置 OTLP HTTP/JSON 导出环境变量（零代码改造）
export OTEL_EXPORTER_OTLP_PROTOCOL=http/json
export OTEL_EXPORTER_OTLP_LOGS_ENDPOINT="${serverUrl.value}/v1/logs"
export OTEL_EXPORTER_OTLP_LOGS_HEADERS="X-SunLog-Key=${effectiveKey.value}"
export OTEL_SERVICE_NAME="${serviceSlug.value}"
export OTEL_RESOURCE_ATTRIBUTES="deployment.environment=production,service.version=1.0.0"`,
    tip: '原生兼容 OTLP HTTP/JSON 协议，自动提取 service.name、deployment.environment、traceId 与 exception.stacktrace。'
  },
  serilog: {
    title: 'Serilog / Seq CLEF 零改造迁移',
    install: 'dotnet add package Serilog.Sinks.Seq',
    code: `Log.Logger = new LoggerConfiguration()
    .Enrich.WithProperty("ServiceName", "${serviceSlug.value}")
    .Enrich.WithProperty("Environment", "production")
    .WriteTo.Seq(
        serverUrl: "${serverUrl.value}",
        apiKey: "${effectiveKey.value}")
    .CreateLogger();`,
    tip: '服务端原生兼容 POST /api/events/raw CLEF 协议，现有 Serilog 项目无需更换 Sink 即可无缝迁入 SunLog。'
  },
  curl: {
    title: 'cURL 命令行极速测试上报',
    code: `curl -X POST "${serverUrl.value}/api/v1/ingest" \\
  -H "Content-Type: application/json" \\
  -H "X-SunLog-Key: ${effectiveKey.value}" \\
  -d '[{
    "level": "error",
    "eventType": "error",
    "serviceName": "${serviceSlug.value}",
    "environment": "production",
    "release": "1.0.0",
    "message": "订单支付超时: orderId=ORD-9527",
    "exceptionType": "TimeoutException",
    "stackTrace": "TimeoutException: gateway timeout\\n   at OrderService.PayAsync() in OrderService.cs:line 42"
  }]'`,
    tip: '支持单对象 JSON、JSON 数组与 NDJSON 行分隔格式，同时支持 Content-Encoding: gzip 压缩。'
  }
}));

function pickDefaultTab(platform?: string): GuideTab {
  switch (platform) {
    case 'vue':
      return 'vue';
    case 'react':
    case 'javascript':
      return 'web';
    case 'java':
    case 'go':
    case 'python':
    case 'node':
      return 'otlp';
    default:
      return 'dotnet';
  }
}

watch(
  () => [props.open, props.project?.id] as const,
  ([isOpen]) => {
    if (isOpen) {
      activeTab.value = pickDefaultTab(props.project?.platform);
      lastTestResult.value = null;
      copiedKey.value = null;
    }
  }
);

async function triggerTestEvent() {
  if (!props.project || testing.value) return;
  testing.value = true;
  try {
    const res = await api.sendProjectTestEvent(props.project.id);
    lastTestResult.value = { eventId: res.eventId, traceId: res.traceId };
    toast.success('测试异常已成功写入并完成聚合');
  } catch (err) {
    toastError(err, '发送测试事件失败');
  } finally {
    testing.value = false;
  }
}
</script>

<template>
  <UiSheet
    :open="open"
    :title="project ? `接入指南 · ${project.name}` : '项目接入指南'"
    description="已自动填入当前服务地址与项目上报凭证，复制代码即可在 1 分钟内完成接入。"
    class="max-w-[740px]"
    @update:open="emit('update:open', $event)"
  >
    <div v-if="project" class="space-y-4">
      <!-- Project Quick Connectivity Verification Card -->
      <div class="rounded-xl border border-primary/25 bg-primary/[0.05] p-4">
        <div class="flex flex-wrap items-center justify-between gap-3">
          <div class="space-y-1">
            <div class="flex items-center gap-2 text-xs font-semibold text-foreground">
              <FlaskConical class="h-4 w-4 text-primary" />
              一键验活：发送测试异常事件
            </div>
            <p class="text-[11px] text-muted-foreground">
              直接向「{{ project.name }}」写入一条带堆栈和 TraceId 的测试异常并立即入库，验证聚合与检索链路。
            </p>
          </div>
          <UiButton v-if="canWrite" size="sm" :loading="testing" @click="triggerTestEvent">
            <Terminal v-if="!testing" class="h-3.5 w-3.5" />
            发送测试事件
          </UiButton>
          <UiBadge v-else variant="muted">只读成员不可触发测试</UiBadge>
        </div>

        <div
          v-if="lastTestResult"
          class="mt-3 flex flex-wrap items-center justify-between gap-2 rounded-lg border border-emerald-500/30 bg-emerald-500/[0.08] px-3 py-2 text-xs"
        >
          <span class="text-emerald-700 dark:text-emerald-400">
            已写入事件 <code class="font-mono">{{ lastTestResult.eventId }}</code>
          </span>
          <button
            type="button"
            class="inline-flex items-center gap-1 font-medium text-primary hover:underline"
            @click="emit('jump-trace', lastTestResult.traceId); emit('update:open', false)"
          >
            在日志中心查看该链路 <ArrowRight class="h-3 w-3" />
          </button>
        </div>
      </div>

      <!-- SDK / Protocol Tabs -->
      <div class="space-y-3">
        <UiTabs
          :model-value="activeTab"
          :options="guideTabOptions"
          class="flex flex-wrap gap-0.5"
          @update:model-value="activeTab = $event as GuideTab"
        />

        <div class="space-y-3">
          <div class="flex items-center justify-between gap-2">
            <span class="text-xs font-semibold text-foreground">{{ snippets[activeTab].title }}</span>
            <UiButton
              variant="outline"
              size="xs"
              @click="copyCode(snippets[activeTab].code, `code-${activeTab}`, '接入代码')"
            >
              <Check v-if="copiedKey === `code-${activeTab}`" class="h-3 w-3 text-emerald-600" />
              <Copy v-else class="h-3 w-3" />
              {{ copiedKey === `code-${activeTab}` ? '已复制' : '复制代码' }}
            </UiButton>
          </div>

          <div v-if="snippets[activeTab].install" class="flex items-center justify-between gap-2 rounded-lg border border-border bg-muted/40 px-3 py-2">
            <code class="font-mono text-xs text-foreground">{{ snippets[activeTab].install }}</code>
            <UiButton variant="ghost" size="xs" @click="copyCode(snippets[activeTab].install!, `inst-${activeTab}`, '安装命令')">
              <Check v-if="copiedKey === `inst-${activeTab}`" class="h-3 w-3 text-emerald-600" />
              <Copy v-else class="h-3 w-3" />
            </UiButton>
          </div>

          <pre
            class="overflow-x-auto rounded-lg border border-border bg-terminal p-3.5 font-mono text-[12px] leading-relaxed text-slate-100"
          >{{ snippets[activeTab].code }}</pre>

          <p class="text-[11px] leading-relaxed text-muted-foreground">{{ snippets[activeTab].tip }}</p>
        </div>
      </div>
    </div>
  </UiSheet>
</template>
