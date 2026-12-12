<script setup lang="ts">
import { computed, onBeforeUnmount, onMounted, ref, shallowRef, watch } from 'vue';
import { TabsContent, TabsList, TabsRoot, TabsTrigger } from 'reka-ui';
import { toast } from 'vue-sonner';
import {
  ChevronLeft,
  ChevronRight,
  Copy,
  Download,
  Loader2,
  PauseCircle,
  PlayCircle,
  Search,
  Table2,
  Terminal,
  X
} from 'lucide-vue-next';
import { api, formatTimestamp, isUnauthorizedError, triggerUnauthorized, type LogEvent } from '@/api';
import UiCard from '@/components/ui/UiCard.vue';
import UiButton from '@/components/ui/UiButton.vue';
import UiBadge from '@/components/ui/UiBadge.vue';
import UiInput from '@/components/ui/UiInput.vue';
import UiSelect from '@/components/ui/UiSelect.vue';
import UiSwitch from '@/components/ui/UiSwitch.vue';
import LogEventDetailSheet from '@/components/LogEventDetailSheet.vue';

const props = defineProps<{
  projectId: string;
  initialTraceId?: string;
  initialMinLevel?: string;
  refreshTrigger: number;
}>();

const emit = defineEmits<{
  (e: 'clear-url-filters'): void;
}>();

const viewTab = ref<'raw' | 'table'>('raw');
const events = shallowRef<LogEvent[]>([]);
const totalCount = ref(0);
const page = ref(1);
const pageSize = ref(50);
const loading = ref(false);
let loadSeq = 0;

const search = ref('');
const levelFilter = ref<string>(props.initialMinLevel ?? '');
const eventTypeFilter = ref<string>('');
const traceIdFilter = ref(props.initialTraceId ?? '');

// Raw log viewer UX options
const wrapLines = ref(true);
const showRawMeta = ref(true);
const showInlineStack = ref(false);

// Right detail sheet (shallowRef avoids deep proxying nested JSON event payloads)
const drawerOpen = ref(false);
const activeEvent = shallowRef<LogEvent | null>(null);

// Live Tail SSE
const liveTailActive = ref(false);
const liveReceived = ref(0);
let eventSource: EventSource | null = null;

const levelOptions = [
  { label: '全部级别', value: '' },
  { label: '≥ Info', value: 'info' },
  { label: '≥ Warning', value: 'warning' },
  { label: '≥ Error', value: 'error' },
  { label: '仅 Fatal', value: 'fatal' }
];

const typeOptions = [
  { label: '全部来源', value: '' },
  { label: '后端日志', value: 'log' },
  { label: '后端异常', value: 'error' },
  { label: '前端浏览器', value: 'frontend' },
  { label: '链路追踪', value: 'trace' }
];

const pageSizeOptions = [
  { label: '30 条/页', value: 30 },
  { label: '50 条/页', value: 50 },
  { label: '100 条/页', value: 100 },
  { label: '200 条/页', value: 200 }
];

const quickPresets = [
  { label: '仅看错误', minLevel: 'error', search: '', eventType: '' },
  { label: '前端报错', minLevel: 'error', search: '', eventType: 'frontend' },
  { label: '支付超时', minLevel: 'error', search: '超时', eventType: '' },
  { label: 'skuPrice', minLevel: '', search: 'skuPrice', eventType: '' },
  { label: 'deadlock', minLevel: '', search: 'deadlock', eventType: '' }
];

const totalPages = computed(() => Math.max(1, Math.ceil(totalCount.value / pageSize.value)));

const levelBreakdown = computed(() => {
  let err = 0;
  let warn = 0;
  let info = 0;
  for (const ev of events.value) {
    if (ev.level === 'error' || ev.level === 'fatal') err++;
    else if (ev.level === 'warning') warn++;
    else info++;
  }
  return { err, warn, info };
});

async function loadEvents(resetPage = false) {
  if (resetPage) page.value = 1;
  const seq = ++loadSeq;
  loading.value = true;
  try {
    const res = await api.getEvents({
      projectId: props.projectId || undefined,
      minLevel: levelFilter.value || undefined,
      eventType: eventTypeFilter.value || undefined,
      traceId: traceIdFilter.value.trim() || undefined,
      search: search.value.trim() || undefined,
      page: page.value,
      pageSize: pageSize.value
    });
    if (seq !== loadSeq) return;
    events.value = res.items;
    totalCount.value = res.totalCount;
  } catch (err) {
    if (seq !== loadSeq || isUnauthorizedError(err)) return;
    toast.error(`检索日志失败: ${err instanceof Error ? err.message : String(err)}`);
  } finally {
    if (seq === loadSeq) loading.value = false;
  }
}

function applyPreset(p: { minLevel: string; search: string; eventType: string }) {
  const watchedChanged = levelFilter.value !== p.minLevel || eventTypeFilter.value !== p.eventType;
  levelFilter.value = p.minLevel;
  search.value = p.search;
  eventTypeFilter.value = p.eventType;
  traceIdFilter.value = '';
  if (!watchedChanged && !liveTailActive.value) {
    loadEvents(true);
  }
}

function resetFilters() {
  const watchedChanged = levelFilter.value !== '' || eventTypeFilter.value !== '';
  search.value = '';
  levelFilter.value = '';
  eventTypeFilter.value = '';
  traceIdFilter.value = '';
  emit('clear-url-filters');
  if (!watchedChanged && !liveTailActive.value) {
    loadEvents(true);
  }
}

function openDrawer(ev: LogEvent) {
  activeEvent.value = ev;
  drawerOpen.value = true;
}

function formatRawLineText(ev: LogEvent): string {
  const lvl = ev.level.slice(0, 3).toUpperCase().padEnd(3, ' ');
  const metaParts: string[] = [];
  if (ev.durationMs > 0) metaParts.push(`${Math.round(ev.durationMs)}ms`);
  if (ev.traceId) metaParts.push(`trace=${ev.traceId}`);
  const metaSuffix = metaParts.length > 0 ? ` (${metaParts.join(' ')})` : '';
  return `[${formatTimestamp(ev.timestamp)}] [${lvl}] [${ev.serviceName}] ${ev.message}${metaSuffix}`;
}

function splitHighlight(text: string): { text: string; hit: boolean }[] {
  const kw = search.value.trim();
  if (!kw) return [{ text, hit: false }];
  const lower = text.toLowerCase();
  const target = kw.toLowerCase();
  const parts: { text: string; hit: boolean }[] = [];
  let cursor = 0;
  while (cursor < text.length) {
    const idx = lower.indexOf(target, cursor);
    if (idx < 0) {
      parts.push({ text: text.slice(cursor), hit: false });
      break;
    }
    if (idx > cursor) parts.push({ text: text.slice(cursor, idx), hit: false });
    parts.push({ text: text.slice(idx, idx + kw.length), hit: true });
    cursor = idx + kw.length;
  }
  return parts;
}

async function copyAllRawLogs() {
  if (events.value.length === 0) return;
  const text = events.value.map((ev) => formatRawLineText(ev) + (ev.stackTrace ? `\n${ev.stackTrace}` : '')).join('\n');
  try {
    await navigator.clipboard.writeText(text);
    toast.success(`已复制当前 ${events.value.length} 条原始日志`);
  } catch {
    toast.error('复制失败');
  }
}

async function exportFiltered(format: 'csv' | 'json') {
  const url = api.getExportEventsUrl(format, {
    projectId: props.projectId || undefined,
    minLevel: levelFilter.value || undefined,
    eventType: eventTypeFilter.value || undefined,
    traceId: traceIdFilter.value.trim() || undefined,
    search: search.value.trim() || undefined
  });
  try {
    const resp = await fetch(url, { credentials: 'same-origin' });
    if (resp.status === 401) {
      triggerUnauthorized();
      return;
    }
    if (!resp.ok) {
      throw new Error(`HTTP ${resp.status}`);
    }
    const blob = await resp.blob();
    const objUrl = URL.createObjectURL(blob);
    const a = document.createElement('a');
    a.href = objUrl;
    a.download = `sunlog-events-${new Date().toISOString().slice(0, 19).replace(/[:T]/g, '-')}.${format}`;
    document.body.appendChild(a);
    a.click();
    a.remove();
    URL.revokeObjectURL(objUrl);
    toast.success(`已导出 ${format.toUpperCase()} 日志文件`);
  } catch (err) {
    toast.error(`导出失败: ${err instanceof Error ? err.message : String(err)}`);
  }
}

function toggleLiveTail() {
  if (liveTailActive.value) stopLiveTail();
  else startLiveTail(true);
}

function matchesClientLiveFilter(ev: LogEvent): boolean {
  if (eventTypeFilter.value && ev.eventType !== eventTypeFilter.value) return false;
  const tid = traceIdFilter.value.trim().toLowerCase();
  if (tid && (ev.traceId ?? '').toLowerCase() !== tid) return false;
  const kw = search.value.trim().toLowerCase();
  if (kw) {
    const hay = `${ev.message} ${ev.serviceName} ${ev.exceptionType ?? ''} ${ev.traceId ?? ''}`.toLowerCase();
    if (!hay.includes(kw)) return false;
  }
  return true;
}

function startLiveTail(notify = false) {
  stopLiveTail();
  page.value = 1;
  liveReceived.value = 0;
  const params = new URLSearchParams();
  if (props.projectId) params.set('projectId', props.projectId);
  if (levelFilter.value) params.set('minLevel', levelFilter.value);
  if (eventTypeFilter.value) params.set('eventType', eventTypeFilter.value);
  if (traceIdFilter.value.trim()) params.set('traceId', traceIdFilter.value.trim());
  const url = `/api/live-tail${params.toString() ? `?${params.toString()}` : ''}`;

  eventSource = new EventSource(url);
  liveTailActive.value = true;
  if (notify) toast.info('已建立 SSE Live Tail 实时日志流');

  eventSource.onmessage = (msg) => {
    try {
      const ev = JSON.parse(msg.data) as LogEvent;
      if (!matchesClientLiveFilter(ev)) return;
      events.value = [ev, ...events.value].slice(0, 300);
      totalCount.value += 1;
      liveReceived.value += 1;
    } catch {
      // ignore
    }
  };
  eventSource.onerror = async () => {
    if (!liveTailActive.value) return;
    stopLiveTail();
    try {
      const st = await api.getAuthStatus();
      if (!st.authenticated) {
        triggerUnauthorized();
        return;
      }
    } catch {
      // ignore
    }
    toast.warning('Live Tail 连接已断开');
  };
}

function stopLiveTail() {
  if (eventSource) {
    eventSource.close();
    eventSource = null;
  }
  liveTailActive.value = false;
}

function levelBadgeVariant(level: string): 'violet' | 'rose' | 'amber' | 'blue' | 'muted' {
  switch (level) {
    case 'fatal': return 'violet';
    case 'error': return 'rose';
    case 'warning': return 'amber';
    case 'info': return 'blue';
    default: return 'muted';
  }
}

function rawLevelColor(level: string) {
  switch (level) {
    case 'fatal': return '#d8b4fe';
    case 'error': return '#fb7185';
    case 'warning': return '#fbbf24';
    case 'info': return '#38bdf8';
    default: return '#94a3b8';
  }
}

// Precompute formatted timestamp, colors, and search highlights so opening the detail sheet never re-parses rows
const displayRows = computed(() => {
  const kw = search.value.trim();
  const baseIndex = liveTailActive.value ? 0 : (page.value - 1) * pageSize.value;
  return events.value.map((ev, idx) => ({
    ev,
    lineNum: baseIndex + idx + 1,
    formattedTime: formatTimestamp(ev.timestamp),
    levelColor: rawLevelColor(ev.level),
    badgeVariant: levelBadgeVariant(ev.level),
    segments: splitHighlight(ev.message),
    highlightKey: kw
  }));
});

function goPage(next: number) {
  const clamped = Math.max(1, Math.min(totalPages.value, next));
  if (clamped === page.value) return;
  page.value = clamped;
  loadEvents(false);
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
    if (lv !== undefined && lv !== levelFilter.value) {
      levelFilter.value = lv;
    }
  }
);

watch(
  () => [props.projectId, props.refreshTrigger, levelFilter.value, eventTypeFilter.value, pageSize.value],
  () => {
    if (liveTailActive.value) {
      startLiveTail(false);
    } else {
      loadEvents(true);
    }
  }
);

onMounted(() => loadEvents(false));
onBeforeUnmount(stopLiveTail);
</script>

<template>
  <div class="space-y-4">
    <!-- Filter Bar Card -->
    <UiCard class="p-4">
      <div class="space-y-3">
        <div class="flex flex-wrap items-center gap-2">
          <div class="flex min-w-0 flex-1 items-center gap-1.5 sm:min-w-[260px]">
            <UiInput
              v-model="search"
              placeholder="FTS5 全文检索：输入异常消息、方法名、服务名或中英文关键词回车检索…"
              clearable
              class="flex-1"
              @enter="loadEvents(true)"
              @clear="loadEvents(true)"
            >
              <template #prefix><Search class="h-3.5 w-3.5" /></template>
            </UiInput>
            <UiButton size="sm" @click="loadEvents(true)">检索</UiButton>
          </div>

          <div class="w-[126px]">
            <UiSelect v-model="levelFilter" :options="levelOptions" aria-label="日志级别过滤" />
          </div>

          <div class="w-[126px]">
            <UiSelect v-model="eventTypeFilter" :options="typeOptions" aria-label="日志来源过滤" />
          </div>

          <UiInput
            v-model="traceIdFilter"
            placeholder="按 TraceId 过滤"
            clearable
            class="w-[170px]"
            input-class="font-mono text-xs"
            @enter="loadEvents(true)"
            @clear="loadEvents(true)"
          />

          <UiButton
            :variant="liveTailActive ? 'destructive' : 'outline'"
            size="sm"
            @click="toggleLiveTail"
          >
            <PauseCircle v-if="liveTailActive" class="h-3.5 w-3.5" />
            <PlayCircle v-else class="h-3.5 w-3.5" />
            {{ liveTailActive ? `实时流 (+${liveReceived})` : '开启 Live Tail' }}
          </UiButton>
        </div>

        <div class="flex flex-wrap items-center justify-between gap-2">
          <div class="flex flex-wrap items-center gap-1.5">
            <span class="text-xs text-muted-foreground">快捷筛选：</span>
            <button
              v-for="p in quickPresets"
              :key="p.label"
              type="button"
              class="rounded-md border border-border bg-muted/50 px-2 py-0.5 text-[11px] font-medium text-muted-foreground transition-colors hover:border-primary/40 hover:bg-primary/5 hover:text-foreground"
              @click="applyPreset(p)"
            >
              {{ p.label }}
            </button>
            <button
              v-if="search || levelFilter || eventTypeFilter || traceIdFilter"
              type="button"
              class="inline-flex items-center gap-1 px-1.5 text-[11px] font-medium text-primary hover:underline"
              @click="resetFilters"
            >
              <X class="h-3 w-3" /> 清空条件
            </button>
          </div>

          <div class="flex items-center gap-2">
            <span class="font-mono text-xs text-muted-foreground tabular-nums">
              常规 {{ levelBreakdown.info }} · 警告 {{ levelBreakdown.warn }} · 错误 {{ levelBreakdown.err }}（共 {{ totalCount.toLocaleString() }} 条）
            </span>
            <UiButton variant="outline" size="xs" @click="exportFiltered('csv')">
              <Download class="h-3 w-3" /> CSV
            </UiButton>
            <UiButton variant="outline" size="xs" @click="exportFiltered('json')">
              <Download class="h-3 w-3" /> JSON
            </UiButton>
          </div>
        </div>
      </div>
    </UiCard>

    <!-- Dual-Tab Log Center: Raw Log Terminal (Default) + Structured Table -->
    <UiCard class="p-4">
      <TabsRoot v-model="viewTab">
        <div class="mb-3.5 flex flex-wrap items-center justify-between gap-3 border-b border-border pb-3">
          <TabsList class="inline-flex items-center rounded-lg border border-border bg-muted/70 p-0.5">
            <TabsTrigger
              value="raw"
              class="inline-flex items-center gap-1.5 rounded-md px-3 py-1.5 text-xs font-medium text-muted-foreground transition-all data-[state=active]:bg-card data-[state=active]:text-foreground data-[state=active]:shadow-2xs data-[state=active]:ring-1 data-[state=active]:ring-border/60"
            >
              <Terminal class="h-3.5 w-3.5" />
              原始日志
            </TabsTrigger>
            <TabsTrigger
              value="table"
              class="inline-flex items-center gap-1.5 rounded-md px-3 py-1.5 text-xs font-medium text-muted-foreground transition-all data-[state=active]:bg-card data-[state=active]:text-foreground data-[state=active]:shadow-2xs data-[state=active]:ring-1 data-[state=active]:ring-border/60"
            >
              <Table2 class="h-3.5 w-3.5" />
              结构化表格
            </TabsTrigger>
          </TabsList>

          <div v-if="!liveTailActive && totalCount > 0" class="flex items-center gap-2 text-xs text-muted-foreground">
            <div class="w-[104px]">
              <UiSelect v-model="pageSize" :options="pageSizeOptions" size="sm" aria-label="每页条数" />
            </div>
            <span class="font-mono tabular-nums">第 {{ page }} / {{ totalPages }} 页</span>
            <UiButton variant="outline" size="icon-sm" :disabled="page <= 1" aria-label="上一页" @click="goPage(page - 1)">
              <ChevronLeft class="h-3.5 w-3.5" />
            </UiButton>
            <UiButton variant="outline" size="icon-sm" :disabled="page >= totalPages" aria-label="下一页" @click="goPage(page + 1)">
              <ChevronRight class="h-3.5 w-3.5" />
            </UiButton>
          </div>
        </div>

        <!-- Tab 1: Intuitive Raw Logs Terminal -->
        <TabsContent value="raw" class="outline-none">
          <div class="sun-raw-terminal">
            <!-- Terminal Header Bar -->
            <div
              class="flex flex-wrap items-center justify-between gap-3 px-4 py-2.5 text-xs"
              style="background: var(--terminal-header); border-bottom: 1px solid rgba(148,163,184,0.14)"
            >
              <div class="flex items-center gap-2 font-mono text-slate-300">
                <span
                  class="inline-block h-2 w-2 rounded-full"
                  :class="liveTailActive ? 'animate-pulse bg-emerald-400' : 'bg-sky-400'"
                />
                <span class="font-semibold tracking-wide">{{ liveTailActive ? 'LIVE TAIL STREAM' : 'RAW LOG STREAM' }}</span>
                <span class="hidden text-slate-500 sm:inline">· 点击任意行查看完整堆栈与脱敏 JSON</span>
              </div>

              <div class="flex flex-wrap items-center gap-4 text-slate-300">
                <label class="inline-flex cursor-pointer items-center gap-2">
                  <span>自动换行</span>
                  <UiSwitch v-model="wrapLines" size="sm" aria-label="自动换行" />
                </label>
                <label class="inline-flex cursor-pointer items-center gap-2">
                  <span>展开堆栈</span>
                  <UiSwitch v-model="showInlineStack" size="sm" aria-label="展开堆栈" />
                </label>
                <label class="inline-flex cursor-pointer items-center gap-2">
                  <span>显示 Trace/耗时</span>
                  <UiSwitch v-model="showRawMeta" size="sm" aria-label="显示 Trace 和耗时" />
                </label>
                <button
                  type="button"
                  class="inline-flex items-center gap-1.5 rounded-md border border-slate-700 bg-slate-800/80 px-2.5 py-1 text-[11px] font-medium text-slate-200 transition-colors hover:bg-slate-700"
                  @click="copyAllRawLogs"
                >
                  <Copy class="h-3 w-3" />
                  复制当前页
                </button>
              </div>
            </div>

            <!-- Raw Monospace Log Stream Body -->
            <div class="relative">
              <div v-if="loading" class="absolute inset-0 z-10 flex items-center justify-center bg-slate-950/50 backdrop-blur-[1px]">
                <Loader2 class="h-5 w-5 animate-spin text-sky-400" />
              </div>

              <div v-if="displayRows.length === 0 && !loading" class="py-16 text-center font-mono text-xs text-slate-400">
                暂无匹配的原始日志记录
              </div>
              <div v-else class="max-h-[65vh] overflow-auto py-1 font-mono text-[12.5px] leading-6">
                <div
                  v-for="row in displayRows"
                  :key="row.ev.id"
                  v-memo="[row.ev.id, row.lineNum, wrapLines, showInlineStack, showRawMeta, row.highlightKey]"
                  class="sun-raw-row flex items-baseline gap-3 px-3.5 py-1.5"
                  @click="openDrawer(row.ev)"
                >
                  <span class="w-7 shrink-0 select-none text-right text-[11px] text-slate-500 tabular-nums">
                    {{ row.lineNum }}
                  </span>
                  <div
                    class="min-w-0 flex-1 text-slate-100"
                    :class="wrapLines ? 'whitespace-normal break-words' : 'whitespace-nowrap'"
                  >
                    <span class="mr-2 whitespace-nowrap text-slate-400 tabular-nums">{{ row.formattedTime }}</span>
                    <span
                      class="mr-2 inline-block whitespace-nowrap font-bold uppercase"
                      :style="{ color: row.levelColor }"
                    >[{{ row.ev.level.slice(0, 3) }}]</span>
                    <span class="mr-2 whitespace-nowrap text-emerald-400">[{{ row.ev.serviceName }}]</span>
                    <span>
                      <template v-for="(seg, si) in row.segments" :key="si">
                        <mark v-if="seg.hit" class="sun-highlight">{{ seg.text }}</mark>
                        <template v-else>{{ seg.text }}</template>
                      </template>
                    </span>
                    <span v-if="showRawMeta && (row.ev.durationMs > 0 || row.ev.traceId)" class="ml-2 whitespace-nowrap text-[11px] text-slate-400">
                      <template v-if="row.ev.durationMs > 0">{{ Math.round(row.ev.durationMs) }}ms </template>
                      <span
                        v-if="row.ev.traceId"
                        class="rounded bg-indigo-500/20 px-1.5 py-0.5 text-indigo-300 transition-colors hover:bg-indigo-500/35"
                        @click.stop="traceIdFilter = row.ev.traceId!; loadEvents(true)"
                      >
                        trace={{ row.ev.traceId }}
                      </span>
                    </span>
                    <pre
                      v-if="showInlineStack && row.ev.stackTrace"
                      class="mt-1.5 mb-1 overflow-x-auto whitespace-pre rounded bg-rose-950/45 p-2.5 text-[11px] leading-5 text-rose-200"
                    >{{ row.ev.stackTrace }}</pre>
                  </div>
                </div>
              </div>
            </div>
          </div>
        </TabsContent>

        <!-- Tab 2: Structured Data Table -->
        <TabsContent value="table" class="outline-none">
          <div class="relative overflow-x-auto rounded-lg border border-border">
            <div v-if="loading" class="absolute inset-0 z-10 flex items-center justify-center bg-card/60 backdrop-blur-[1px]">
              <Loader2 class="h-5 w-5 animate-spin text-primary" />
            </div>

            <table class="w-full min-w-[920px] border-collapse text-left text-xs">
              <thead>
                <tr class="border-b border-border bg-muted/45 text-[11px] font-medium text-muted-foreground">
                  <th class="w-[165px] px-3.5 py-2.5">时间</th>
                  <th class="w-[88px] px-3 py-2.5">级别</th>
                  <th class="w-[150px] px-3 py-2.5">服务</th>
                  <th class="px-3 py-2.5">日志内容</th>
                  <th class="w-[82px] px-3 py-2.5 text-right">耗时</th>
                  <th class="w-[138px] px-3.5 py-2.5">TraceId</th>
                </tr>
              </thead>
              <tbody class="divide-y divide-border/70">
                <tr v-if="displayRows.length === 0 && !loading">
                  <td colspan="6" class="py-14 text-center text-muted-foreground">暂无匹配的日志记录</td>
                </tr>
                <tr
                  v-for="row in displayRows"
                  :key="row.ev.id"
                  v-memo="[row.ev.id]"
                  class="cursor-pointer transition-colors hover:bg-muted/40"
                  @click="openDrawer(row.ev)"
                >
                  <td class="whitespace-nowrap px-3.5 py-2.5 font-mono text-[11px] tabular-nums text-muted-foreground">
                    {{ row.formattedTime }}
                  </td>
                  <td class="whitespace-nowrap px-3 py-2.5">
                    <UiBadge :variant="row.badgeVariant" class="font-mono uppercase">{{ row.ev.level }}</UiBadge>
                  </td>
                  <td class="max-w-[160px] truncate whitespace-nowrap px-3 py-2.5 font-mono text-foreground" :title="row.ev.serviceName">
                    {{ row.ev.serviceName }}
                  </td>
                  <td class="max-w-[400px] truncate px-3 py-2.5 font-mono text-foreground" :title="row.ev.message">
                    {{ row.ev.message }}
                  </td>
                  <td class="px-3 py-2.5 text-right font-mono tabular-nums text-muted-foreground">
                    {{ row.ev.durationMs > 0 ? `${Math.round(row.ev.durationMs)}ms` : '-' }}
                  </td>
                  <td class="px-3.5 py-2.5">
                    <button
                      v-if="row.ev.traceId"
                      type="button"
                      class="rounded border border-violet-500/25 bg-violet-500/10 px-1.5 py-0.5 font-mono text-[11px] text-violet-600 transition-colors hover:bg-violet-500/20 dark:text-violet-400"
                      @click.stop="traceIdFilter = row.ev.traceId!; loadEvents(true)"
                    >
                      {{ row.ev.traceId.slice(0, 12) }}
                    </button>
                    <span v-else class="text-muted-foreground">-</span>
                  </td>
                </tr>
              </tbody>
            </table>
          </div>
        </TabsContent>
      </TabsRoot>
    </UiCard>

    <!-- Isolated Right-side Detail Sheet -->
    <LogEventDetailSheet v-model:open="drawerOpen" :event="activeEvent" />
  </div>
</template>
