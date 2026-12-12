<script setup lang="ts">
import { computed, onBeforeUnmount, onMounted, ref, shallowRef, watch } from 'vue';
import {
  Radio,
  Search,
  Pause,
  Play,
  X,
  ChevronDown,
  ChevronRight,
  ChevronLeft,
  Copy,
  Check,
  Trash2,
  Download
} from 'lucide-vue-next';
import { api, formatTimestamp, type LogEvent } from '@/api';
import { useToast } from '@/composables/useToast';

const props = defineProps<{
  projectId: string;
  initialTraceId?: string;
  initialMinLevel?: string;
  initialSearch?: string;
  refreshTrigger: number;
}>();

const toast = useToast();
const events = shallowRef<LogEvent[]>([]);
const totalCount = ref(0);
const page = ref(1);
const pageSize = 50;
const loading = ref(false);
const search = ref(props.initialSearch ?? '');
const levelFilter = ref(props.initialMinLevel ?? '');
const eventTypeFilter = ref('');
const traceIdFilter = ref(props.initialTraceId ?? '');
const expandedId = ref<string>('');
const copiedEventId = ref('');

const liveTailActive = ref(false);
const liveReceived = ref(0);
let eventSource: EventSource | null = null;

const totalPages = computed(() => Math.max(1, Math.ceil(totalCount.value / pageSize)));

const quickFilterPresets: { label: string; search?: string; minLevel?: string; eventType?: string }[] = [
  { label: '仅看错误', minLevel: 'error' },
  { label: '前端报错', minLevel: 'error', eventType: 'frontend' },
  { label: '支付超时', search: '超时', minLevel: 'error' },
  { label: 'skuPrice 异常', search: 'skuPrice' },
  { label: '数据库死锁', search: 'deadlock' }
];

const levelBreakdown = computed(() => {
  let err = 0;
  let warn = 0;
  let info = 0;
  for (const ev of events.value) {
    if (ev.level === 'error' || ev.level === 'fatal') err++;
    else if (ev.level === 'warning') warn++;
    else info++;
  }
  const total = Math.max(events.value.length, 1);
  return {
    err,
    warn,
    info,
    errPct: Math.round((err / total) * 100),
    warnPct: Math.round((warn / total) * 100),
    infoPct: Math.round((info / total) * 100)
  };
});

async function loadEvents(resetPage = false) {
  if (resetPage) page.value = 1;
  loading.value = true;
  try {
    const res = await api.getEvents({
      projectId: props.projectId || undefined,
      minLevel: levelFilter.value || undefined,
      eventType: eventTypeFilter.value || undefined,
      traceId: traceIdFilter.value.trim() || undefined,
      search: search.value.trim() || undefined,
      page: page.value,
      pageSize
    });
    events.value = res.items;
    totalCount.value = res.totalCount;
  } catch (err) {
    toast.error(`检索日志失败: ${err instanceof Error ? err.message : String(err)}`);
  } finally {
    loading.value = false;
  }
}

function applyPreset(preset: { search?: string; minLevel?: string; eventType?: string }) {
  search.value = preset.search ?? '';
  levelFilter.value = preset.minLevel ?? '';
  eventTypeFilter.value = preset.eventType ?? '';
  traceIdFilter.value = '';
  loadEvents(true);
}

function exportFiltered(format: 'csv' | 'json') {
  const url = api.getExportEventsUrl(format, {
    projectId: props.projectId || undefined,
    minLevel: levelFilter.value || undefined,
    eventType: eventTypeFilter.value || undefined,
    traceId: traceIdFilter.value.trim() || undefined,
    search: search.value.trim() || undefined
  });
  window.open(url, '_blank', 'noopener');
  toast.success(`正在导出当前筛选结果为 ${format.toUpperCase()} 文件`);
}

function toggleLiveTail() {
  if (liveTailActive.value) stopLiveTail();
  else startLiveTail();
}

function startLiveTail() {
  stopLiveTail();
  liveReceived.value = 0;
  const params = new URLSearchParams();
  if (props.projectId) params.set('projectId', props.projectId);
  if (levelFilter.value) params.set('minLevel', levelFilter.value);
  const url = `/api/live-tail${params.toString() ? `?${params.toString()}` : ''}`;

  eventSource = new EventSource(url);
  liveTailActive.value = true;
  toast.info('已建立 SSE Live Tail 实时日志流连接');

  eventSource.onmessage = (msg) => {
    try {
      const ev = JSON.parse(msg.data) as LogEvent;
      events.value = [ev, ...events.value].slice(0, 200);
      totalCount.value += 1;
      liveReceived.value += 1;
    } catch {
      // Ignore heartbeat/malformed line
    }
  };

  eventSource.onerror = () => {
    if (liveTailActive.value) {
      toast.error('Live Tail 连接已断开');
      stopLiveTail();
    }
  };
}

function stopLiveTail() {
  if (eventSource) {
    eventSource.close();
    eventSource = null;
  }
  liveTailActive.value = false;
}

async function copyEventJson(ev: LogEvent) {
  try {
    await navigator.clipboard.writeText(JSON.stringify(ev, null, 2));
    copiedEventId.value = ev.id;
    toast.success('完整日志 JSON 已复制');
    setTimeout(() => {
      if (copiedEventId.value === ev.id) copiedEventId.value = '';
    }, 1600);
  } catch {
    toast.error('复制失败');
  }
}

function levelStyle(level: string) {
  switch (level) {
    case 'fatal':
      return { bg: 'var(--status-regressed-soft)', color: 'var(--status-regressed)', border: 'var(--status-regressed-border)', stripe: 'var(--status-regressed)' };
    case 'error':
      return { bg: 'var(--status-error-soft)', color: 'var(--status-error)', border: 'var(--status-error-border)', stripe: 'var(--status-error-solid)' };
    case 'warning':
      return { bg: 'var(--status-warn-soft)', color: 'var(--status-warn)', border: 'var(--status-warn-border)', stripe: 'var(--brand-primary)' };
    case 'info':
      return { bg: 'var(--status-info-soft)', color: 'var(--status-info)', border: 'var(--status-info-border)', stripe: 'var(--status-info)' };
    default:
      return { bg: 'var(--bg-inset)', color: 'var(--text-muted)', border: 'var(--border-subtle)', stripe: 'var(--border-default)' };
  }
}

watch(
  () => props.initialTraceId,
  (tid) => {
    if (tid !== undefined) {
      traceIdFilter.value = tid;
      if (tid) loadEvents(true);
    }
  }
);

watch(
  () => props.initialMinLevel,
  (lv) => {
    if (lv !== undefined) {
      levelFilter.value = lv;
      loadEvents(true);
    }
  }
);

watch(
  () => props.initialSearch,
  (q) => {
    if (q !== undefined && q !== search.value) {
      search.value = q;
      loadEvents(true);
    }
  }
);

watch(
  () => [props.projectId, props.refreshTrigger, levelFilter.value, eventTypeFilter.value],
  () => {
    if (!liveTailActive.value) loadEvents(true);
  }
);

watch(page, () => {
  if (!liveTailActive.value) loadEvents(false);
});

onMounted(() => loadEvents(false));
onBeforeUnmount(stopLiveTail);
</script>

<template>
  <div class="sun-enter space-y-4">
    <!-- Structured FTS5 Search & Live Tail Toolbar -->
    <div class="sun-panel p-4 space-y-3">
      <div class="flex flex-wrap items-center gap-2.5">
        <div class="relative min-w-[240px] flex-1">
          <Search class="pointer-events-none absolute left-3 top-1/2 h-4 w-4 -translate-y-1/2" style="color: var(--brand-primary)" aria-hidden="true" />
          <input
            v-model="search"
            type="text"
            placeholder="FTS5 全文检索：输入异常消息、方法名、服务名、TraceId 或中英文关键词回车即查…"
            class="sun-input w-full py-2 pl-9 pr-20 text-xs"
            aria-label="全文关键词检索"
            @keydown.enter="loadEvents(true)"
          />
          <button
            type="button"
            class="sun-btn-primary absolute right-1.5 top-1/2 -translate-y-1/2 px-3 py-1 text-[11px]"
            @click="loadEvents(true)"
          >
            检索
          </button>
        </div>

        <button
          type="button"
          class="inline-flex h-9 items-center gap-2 rounded-lg border px-3.5 text-xs font-semibold transition"
          :style="
            liveTailActive
              ? { background: 'var(--status-live-soft)', borderColor: 'var(--status-live-border)', color: 'var(--status-live)' }
              : { background: 'var(--bg-surface-elevated)', borderColor: 'var(--border-default)', color: 'var(--text-primary)' }
          "
          :aria-pressed="liveTailActive"
          @click="toggleLiveTail"
        >
          <span v-if="liveTailActive" class="relative flex h-2 w-2" aria-hidden="true">
            <span class="absolute inline-flex h-full w-full animate-ping rounded-full opacity-75" style="background: var(--status-live)" />
            <span class="relative inline-flex h-2 w-2 rounded-full" style="background: var(--status-live)" />
          </span>
          <Radio v-else class="h-3.5 w-3.5" style="color: var(--text-muted)" aria-hidden="true" />
          <span>{{ liveTailActive ? `Live Tail (+${liveReceived})` : '开启 Live Tail' }}</span>
          <Pause v-if="liveTailActive" class="h-3 w-3" aria-hidden="true" />
          <Play v-else class="h-3 w-3" aria-hidden="true" />
        </button>
      </div>

      <!-- Quick Filter Presets -->
      <div class="flex flex-wrap items-center gap-1.5 text-[11px]">
        <span style="color: var(--text-subtle)">常用筛选：</span>
        <button
          v-for="preset in quickFilterPresets"
          :key="preset.label"
          type="button"
          class="rounded-md border px-2 py-0.5 transition"
          style="background: var(--bg-inset); border-color: var(--border-subtle); color: var(--text-secondary)"
          @click="applyPreset(preset)"
        >
          {{ preset.label }}
        </button>
      </div>

      <!-- Structured Filters & Export -->
      <div class="flex flex-wrap items-center gap-2 border-t pt-3" style="border-color: var(--border-subtle)">
        <select v-model="levelFilter" class="sun-input px-2.5 py-1.5 text-xs" aria-label="日志级别过滤">
          <option value="">全部级别</option>
          <option value="info">≥ Info</option>
          <option value="warning">≥ Warning</option>
          <option value="error">≥ Error</option>
          <option value="fatal">仅 Fatal</option>
        </select>

        <select v-model="eventTypeFilter" class="sun-input px-2.5 py-1.5 text-xs" aria-label="日志来源过滤">
          <option value="">全部来源</option>
          <option value="log">后端日志</option>
          <option value="error">后端异常</option>
          <option value="frontend">前端浏览器</option>
          <option value="trace">分布式链路</option>
        </select>

        <div class="relative flex items-center">
          <input
            v-model="traceIdFilter"
            type="text"
            placeholder="TraceId 链路追踪"
            class="sun-input w-44 py-1.5 pl-2.5 pr-7 font-mono text-xs"
            aria-label="按 TraceId 过滤"
            @keydown.enter="loadEvents(true)"
          />
          <button
            v-if="traceIdFilter"
            type="button"
            class="absolute right-2"
            style="color: var(--text-muted)"
            aria-label="清除 TraceId"
            @click="traceIdFilter = ''; loadEvents(true)"
          >
            <X class="h-3.5 w-3.5" aria-hidden="true" />
          </button>
        </div>

        <button
          type="button"
          class="sun-btn-secondary inline-flex items-center gap-1 px-2.5 py-1.5 text-xs"
          title="导出 CSV（带 UTF-8 BOM 兼容 Excel）"
          @click="exportFiltered('csv')"
        >
          <Download class="h-3.5 w-3.5" aria-hidden="true" />
          CSV
        </button>
        <button
          type="button"
          class="sun-btn-secondary inline-flex items-center gap-1 px-2.5 py-1.5 text-xs"
          title="导出 JSON"
          @click="exportFiltered('json')"
        >
          <Download class="h-3.5 w-3.5" aria-hidden="true" />
          JSON
        </button>

        <button
          v-if="search || levelFilter || eventTypeFilter || traceIdFilter"
          type="button"
          class="inline-flex items-center gap-1 rounded-lg px-2 py-1.5 text-xs transition"
          style="color: var(--text-muted)"
          @click="search = ''; levelFilter = ''; eventTypeFilter = ''; traceIdFilter = ''; loadEvents(true)"
        >
          <Trash2 class="h-3 w-3" aria-hidden="true" />
          重置
        </button>

        <span class="ml-auto font-mono text-xs tabular-nums" style="color: var(--text-muted)">
          匹配 {{ totalCount.toLocaleString() }} 条
        </span>
      </div>
    </div>

    <!-- Level Ratio Micro-Distribution Bar -->
    <div v-if="events.length > 0" class="sun-panel flex flex-wrap items-center gap-4 px-4 py-2.5 text-[11px]">
      <div class="flex items-center gap-3 font-mono tabular-nums">
        <span style="color: var(--status-info)">常规 {{ levelBreakdown.info }}</span>
        <span style="color: var(--status-warn)">警告 {{ levelBreakdown.warn }}</span>
        <span style="color: var(--status-error)">错误 {{ levelBreakdown.err }}</span>
      </div>
      <div class="flex h-2 min-w-[140px] flex-1 overflow-hidden rounded-full" style="background: var(--bg-inset)">
        <div :style="{ width: `${levelBreakdown.infoPct}%`, background: 'var(--status-info)' }" />
        <div :style="{ width: `${levelBreakdown.warnPct}%`, background: 'var(--brand-primary)' }" />
        <div :style="{ width: `${levelBreakdown.errPct}%`, background: 'var(--status-error-solid)' }" />
      </div>
    </div>

    <!-- Dense Log Stream Table -->
    <div class="sun-panel overflow-hidden">
      <div
        class="hidden grid-cols-12 border-b px-4 py-2.5 text-[11px] font-semibold md:grid"
        style="background: var(--bg-inset); border-color: var(--border-subtle); color: var(--text-muted)"
      >
        <div class="col-span-2">毫秒时间戳</div>
        <div class="col-span-1">级别</div>
        <div class="col-span-2">服务来源</div>
        <div class="col-span-5">日志内容</div>
        <div class="col-span-2 text-right">耗时 / TraceId</div>
      </div>

      <div v-if="loading" class="p-10 text-center text-xs" style="color: var(--text-muted)">正在检索日志流…</div>
      <div v-else-if="events.length === 0" class="p-12 text-center text-xs" style="color: var(--text-muted)">
        暂无符合条件的日志记录
      </div>

      <div v-else class="max-h-[66vh] divide-y overflow-y-auto" style="border-color: var(--border-subtle)">
        <div v-for="ev in events" :key="ev.id" style="border-color: var(--border-subtle)">
          <button
            type="button"
            class="grid w-full grid-cols-1 items-center gap-2 border-l-[3px] px-4 py-2.5 text-left text-xs transition md:grid-cols-12"
            :style="{ borderLeftColor: levelStyle(ev.level).stripe }"
            @mouseenter="($event.currentTarget as HTMLElement).style.background = 'var(--bg-surface-hover)'"
            @mouseleave="($event.currentTarget as HTMLElement).style.background = 'transparent'"
            @click="expandedId = expandedId === ev.id ? '' : ev.id"
          >
            <div class="flex items-center gap-1.5 font-mono text-[11px] tabular-nums md:col-span-2" style="color: var(--text-muted)">
              <ChevronDown v-if="expandedId === ev.id" class="h-3.5 w-3.5 shrink-0" style="color: var(--brand-primary)" aria-hidden="true" />
              <ChevronRight v-else class="h-3.5 w-3.5 shrink-0" style="color: var(--text-subtle)" aria-hidden="true" />
              <span class="truncate">{{ formatTimestamp(ev.timestamp) }}</span>
            </div>

            <div class="md:col-span-1">
              <span
                class="sun-badge font-mono uppercase"
                :style="{
                  background: levelStyle(ev.level).bg,
                  color: levelStyle(ev.level).color,
                  borderColor: levelStyle(ev.level).border
                }"
              >
                {{ ev.level }}
              </span>
            </div>

            <div class="truncate font-mono text-[11px] font-medium md:col-span-2" style="color: var(--text-secondary)">
              {{ ev.serviceName }}
            </div>

            <div class="truncate font-medium md:col-span-5" style="color: var(--text-primary)" :title="ev.message">
              {{ ev.message }}
            </div>

            <div class="flex items-center justify-end gap-2 font-mono text-[11px] md:col-span-2">
              <span v-if="ev.durationMs > 0" class="tabular-nums" style="color: var(--text-muted)">
                {{ Math.round(ev.durationMs) }}ms
              </span>
              <span
                v-if="ev.traceId"
                class="sun-badge max-w-[104px] truncate"
                style="background: var(--status-regressed-soft); color: var(--status-regressed); border-color: var(--status-regressed-border)"
                @click.stop="traceIdFilter = ev.traceId!; loadEvents(true)"
              >
                {{ ev.traceId.slice(0, 10) }}
              </span>
            </div>
          </button>

          <!-- Expanded Structured JSON Inspector -->
          <div
            v-if="expandedId === ev.id"
            class="border-t px-5 py-4 space-y-3 text-xs"
            style="background: var(--bg-inset); border-color: var(--border-subtle)"
          >
            <div class="flex flex-wrap items-center justify-between gap-2">
              <div class="flex flex-wrap gap-1.5 font-mono text-[11px]">
                <span class="sun-badge" style="background: var(--bg-surface); color: var(--text-secondary); border-color: var(--border-subtle)">
                  ID: {{ ev.id }}
                </span>
                <span class="sun-badge" style="background: var(--bg-surface); color: var(--text-secondary); border-color: var(--border-subtle)">
                  {{ ev.environment }} · v{{ ev.release }}
                </span>
                <span
                  v-if="ev.userId"
                  class="sun-badge"
                  style="background: var(--status-info-soft); color: var(--status-info); border-color: var(--status-info-border)"
                >
                  用户: {{ ev.userId }}
                </span>
                <span
                  v-if="ev.traceId"
                  class="sun-badge"
                  style="background: var(--status-regressed-soft); color: var(--status-regressed); border-color: var(--status-regressed-border)"
                >
                  TraceId: {{ ev.traceId }}
                </span>
              </div>

              <button
                type="button"
                class="sun-btn-secondary inline-flex items-center gap-1 px-2.5 py-1 text-[11px]"
                @click="copyEventJson(ev)"
              >
                <Check v-if="copiedEventId === ev.id" class="h-3 w-3" style="color: var(--status-live)" aria-hidden="true" />
                <Copy v-else class="h-3 w-3" aria-hidden="true" />
                {{ copiedEventId === ev.id ? '已复制 JSON' : '复制完整 JSON' }}
              </button>
            </div>

            <div v-if="ev.stackTrace" class="space-y-1">
              <div class="text-[11px] font-semibold" style="color: var(--status-error)">异常堆栈</div>
              <pre
                class="overflow-x-auto rounded-lg border p-3 font-mono text-[11px] leading-relaxed"
                style="background: var(--status-error-soft); border-color: var(--status-error-border); color: var(--text-primary)"
              >{{ ev.stackTrace }}</pre>
            </div>

            <div class="space-y-1">
              <div class="text-[11px] font-semibold" style="color: var(--text-muted)">结构化载荷（入库前已自动 PII 脱敏）</div>
              <pre
                class="max-h-64 overflow-auto rounded-lg border p-3 font-mono text-[11px] leading-relaxed"
                style="background: var(--bg-surface); border-color: var(--border-subtle); color: var(--text-secondary)"
              >{{ JSON.stringify({ tags: ev.tags, properties: ev.properties, http: ev.http, breadcrumbs: ev.breadcrumbs }, null, 2) }}</pre>
            </div>
          </div>
        </div>
      </div>

      <!-- Pagination Footer -->
      <div
        v-if="!liveTailActive && totalCount > 0"
        class="flex flex-wrap items-center justify-between gap-2 border-t px-4 py-2.5 text-xs"
        style="border-color: var(--border-subtle); background: var(--bg-inset); color: var(--text-muted)"
      >
        <span class="font-mono tabular-nums">第 {{ page }} / {{ totalPages }} 页 · 共 {{ totalCount.toLocaleString() }} 条</span>
        <div class="flex items-center gap-1.5">
          <button
            type="button"
            class="sun-btn-secondary inline-flex items-center gap-1 px-2.5 py-1 text-xs disabled:opacity-40"
            :disabled="page <= 1"
            @click="page--"
          >
            <ChevronLeft class="h-3.5 w-3.5" aria-hidden="true" />
            上一页
          </button>
          <button
            type="button"
            class="sun-btn-secondary inline-flex items-center gap-1 px-2.5 py-1 text-xs disabled:opacity-40"
            :disabled="page >= totalPages"
            @click="page++"
          >
            下一页
            <ChevronRight class="h-3.5 w-3.5" aria-hidden="true" />
          </button>
        </div>
      </div>
    </div>
  </div>
</template>
