<script setup lang="ts">
import { computed, nextTick, onBeforeUnmount, onMounted, ref, shallowRef, watch } from 'vue';
import { toast } from 'vue-sonner';
import {
  Bookmark,
  BookmarkPlus,
  Copy,
  Download,
  PauseCircle,
  PlayCircle,
  Search,
  SlidersHorizontal,
  Table2,
  Terminal,
  X
} from 'lucide-vue-next';
import { api, formatTimestamp, triggerUnauthorized, type LogEvent, type SavedLogView } from '@/api';
import { pad2 } from '@/lib/format';
import { copyWithToast, levelBadgeVariant, toastError } from '@/lib/meta';
import { useEnvironments } from '@/composables/useEnvironments';
import UiCard from '@/components/ui/UiCard.vue';
import UiButton from '@/components/ui/UiButton.vue';
import UiBadge from '@/components/ui/UiBadge.vue';
import UiInput from '@/components/ui/UiInput.vue';
import UiSelect from '@/components/ui/UiSelect.vue';
import UiSwitch from '@/components/ui/UiSwitch.vue';
import UiDialog from '@/components/ui/UiDialog.vue';
import UiTabs from '@/components/ui/UiTabs.vue';
import UiLoadingOverlay from '@/components/ui/UiLoadingOverlay.vue';
import UiPagination from '@/components/ui/UiPagination.vue';
import LogEventDetailSheet from '@/components/LogEventDetailSheet.vue';

const props = defineProps<{
  projectId: string;
  initialTraceId?: string;
  initialMinLevel?: string;
  initialServiceName?: string;
  initialEnvironment?: string;
  currentUserId?: string;
  isAdmin?: boolean;
  canWrite?: boolean;
}>();

const emit = defineEmits<{
  (e: 'clear-url-filters'): void;
}>();

const viewTab = ref<'raw' | 'table'>('raw');
const viewTabOptions = [
  { value: 'raw', label: '原始日志' },
  { value: 'table', label: '结构化表格' }
];
const events = shallowRef<LogEvent[]>([]);
const totalCount = ref(0);
const page = ref(1);
const pageSize = ref(50);
const loading = ref(false);
const exporting = ref<'csv' | 'json' | null>(null);
let loadSeq = 0;
let savedViewsSeq = 0;
let suppressFilterWatch = false;
let suppressBatchToken = 0;

const initSp = typeof window !== 'undefined' ? new URLSearchParams(window.location.search) : new URLSearchParams();
const search = ref(initSp.get('q') ?? '');
const appliedSearch = ref(search.value.trim());
const levelFilter = ref<string>(props.initialMinLevel ?? initSp.get('minLevel') ?? '');
const eventTypeFilter = ref<string>(initSp.get('type') ?? '');
const environmentFilter = ref<string>(props.initialEnvironment ?? initSp.get('env') ?? '');
const serviceFilter = ref<string>(props.initialServiceName ?? initSp.get('service') ?? '');
const timeRange = ref<string>(initSp.get('range') ?? (initSp.get('fromUtc') || initSp.get('toUtc') ? 'custom' : ''));
const customFromLocal = ref<string>(isoToLocalInput(initSp.get('fromUtc')));
const customToLocal = ref<string>(isoToLocalInput(initSp.get('toUtc')));
const traceIdFilter = ref(props.initialTraceId ?? initSp.get('traceId') ?? '');
const userIdFilter = ref(initSp.get('userId') ?? '');
const releaseFilter = ref(initSp.get('release') ?? '');
const minDurationFilter = ref(initSp.get('minMs') ?? '');
const showAdvancedFilters = ref(Boolean(userIdFilter.value || releaseFilter.value || minDurationFilter.value));
const { environments, environmentOptions, loadEnvironments } = useEnvironments(
  () => props.projectId,
  environmentFilter
);

function batchFilters(mutate: () => void, runApply = true) {
  const token = ++suppressBatchToken;
  suppressFilterWatch = true;
  mutate();
  nextTick(() => {
    if (token === suppressBatchToken) suppressFilterWatch = false;
  });
  if (runApply) applyFilters();
}

// Saved log views
const savedViews = ref<SavedLogView[]>([]);
const saveViewOpen = ref(false);
const saveViewName = ref('');
const saveViewShared = ref(false);
const saveViewSubmitting = ref(false);
const activeSavedViewId = ref<string>('');

async function loadSavedViews() {
  const seq = ++savedViewsSeq;
  try {
    const list = await api.getSavedViews(props.projectId || undefined);
    if (seq !== savedViewsSeq) return;
    savedViews.value = list;
  } catch {
    if (seq === savedViewsSeq) savedViews.value = [];
  }
}

function openSaveViewDialog() {
  saveViewName.value = '';
  saveViewShared.value = false;
  saveViewOpen.value = true;
}

async function submitSaveView() {
  if (saveViewSubmitting.value) return;
  const name = saveViewName.value.trim();
  if (!name) {
    toast.warning('请填写视图名称');
    return;
  }
  saveViewSubmitting.value = true;
  try {
    const queryObj: Record<string, string> = {};
    if (search.value.trim()) queryObj.q = search.value.trim();
    if (levelFilter.value) queryObj.minLevel = levelFilter.value;
    if (eventTypeFilter.value) queryObj.type = eventTypeFilter.value;
    if (environmentFilter.value) queryObj.env = environmentFilter.value;
    if (serviceFilter.value.trim()) queryObj.service = serviceFilter.value.trim();
    if (traceIdFilter.value.trim()) queryObj.traceId = traceIdFilter.value.trim();
    if (userIdFilter.value.trim()) queryObj.userId = userIdFilter.value.trim();
    if (releaseFilter.value.trim()) queryObj.release = releaseFilter.value.trim();
    if (minDurationFilter.value.trim()) queryObj.minMs = minDurationFilter.value.trim();
    if (timeRange.value && timeRange.value !== 'custom') queryObj.range = timeRange.value;

    const saved = await api.saveSavedView({
      projectId: props.projectId || null,
      name,
      queryJson: JSON.stringify(queryObj),
      isShared: Boolean(props.canWrite && saveViewShared.value)
    });
    activeSavedViewId.value = saved.id;
    saveViewOpen.value = false;
    toast.success(
      timeRange.value === 'custom'
        ? `已保存常用查询「${saved.name}」（自定义绝对时段未计入视图）`
        : `已保存常用查询「${saved.name}」`
    );
    await loadSavedViews();
  } catch (err) {
    toastError(err, '保存查询视图失败');
  } finally {
    saveViewSubmitting.value = false;
  }
}

function applySavedView(view: SavedLogView) {
  try {
    const q = JSON.parse(view.queryJson || '{}') as Record<string, string>;
    batchFilters(() => {
      search.value = q.q ?? '';
      levelFilter.value = q.minLevel ?? '';
      eventTypeFilter.value = q.type ?? '';
      environmentFilter.value = q.env ?? '';
      serviceFilter.value = q.service ?? '';
      traceIdFilter.value = q.traceId ?? '';
      userIdFilter.value = q.userId ?? '';
      releaseFilter.value = q.release ?? '';
      minDurationFilter.value = q.minMs ?? '';
      timeRange.value = q.range ?? '';
      customFromLocal.value = '';
      customToLocal.value = '';
      showAdvancedFilters.value = Boolean(userIdFilter.value || releaseFilter.value || minDurationFilter.value);
      activeSavedViewId.value = view.id;
    });
  } catch {
    toast.error('该视图的查询配置无效');
  }
}

function canDeleteSavedView(view: SavedLogView): boolean {
  return Boolean(props.isAdmin || (props.currentUserId && view.userId === props.currentUserId));
}

async function deleteSavedView(view: SavedLogView) {
  try {
    await api.deleteSavedView(view.id);
    if (activeSavedViewId.value === view.id) activeSavedViewId.value = '';
    savedViews.value = savedViews.value.filter((v) => v.id !== view.id);
    toast.success(`已删除常用查询「${view.name}」`);
  } catch (err) {
    toastError(err, '删除视图失败');
  }
}

function isoToLocalInput(iso: string | null): string {
  if (!iso) return '';
  const d = new Date(iso);
  if (Number.isNaN(d.getTime())) return '';
  return `${d.getFullYear()}-${pad2(d.getMonth() + 1)}-${pad2(d.getDate())}T${pad2(d.getHours())}:${pad2(d.getMinutes())}`;
}

function localInputToIso(val: string): string | undefined {
  if (!val || !val.trim()) return undefined;
  const d = new Date(val);
  return Number.isNaN(d.getTime()) ? undefined : d.toISOString();
}

// Raw log viewer UX options
const wrapLines = ref(true);
const showRawMeta = ref(true);
const showInlineStack = ref(false);

// Right detail sheet (shallowRef avoids deep proxying nested JSON event payloads)
const drawerOpen = ref(false);
const activeEvent = shallowRef<LogEvent | null>(null);

// Live Tail SSE
const liveTailActive = ref(false);
const liveTailReconnecting = ref(false);
const liveReceived = ref(0);
let eventSource: EventSource | null = null;
let liveTailConsecutiveErrors = 0;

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

const timeRangeOptions = [
  { label: '全部时间', value: '' },
  { label: '近 15 分钟', value: '15m' },
  { label: '近 1 小时', value: '1h' },
  { label: '近 6 小时', value: '6h' },
  { label: '近 24 小时', value: '24h' },
  { label: '近 7 天', value: '7d' },
  { label: '自定义时段', value: 'custom' }
];

const pageSizeOptions = [
  { label: '30 条/页', value: 30 },
  { label: '50 条/页', value: 50 },
  { label: '100 条/页', value: 100 },
  { label: '200 条/页', value: 200 }
];

const quickPresets = [
  { label: '仅看错误', minLevel: 'error', eventType: '', minDurationMs: '' },
  { label: '警告及以上', minLevel: 'warning', eventType: '', minDurationMs: '' },
  { label: '前端报错', minLevel: 'error', eventType: 'frontend', minDurationMs: '' },
  { label: '仅 Fatal', minLevel: 'fatal', eventType: '', minDurationMs: '' },
  { label: '慢请求 ≥1s', minLevel: '', eventType: '', minDurationMs: '1000' },
  { label: '链路追踪', minLevel: '', eventType: 'trace', minDurationMs: '' }
];

function computeFromUtc(): string | undefined {
  if (timeRange.value === 'custom') return localInputToIso(customFromLocal.value);
  const now = Date.now();
  const minutesByRange: Record<string, number> = {
    '15m': 15,
    '1h': 60,
    '6h': 360,
    '24h': 1440,
    '7d': 10080
  };
  const mins = minutesByRange[timeRange.value];
  return mins ? new Date(now - mins * 60_000).toISOString() : undefined;
}

function computeToUtc(): string | undefined {
  if (timeRange.value === 'custom') return localInputToIso(customToLocal.value);
  return undefined;
}

function parsedMinDuration(): number | undefined {
  const raw = minDurationFilter.value.trim();
  if (!raw) return undefined;
  const n = Number(raw);
  return Number.isFinite(n) && n > 0 ? n : undefined;
}

function syncLogsUrl() {
  if (typeof window === 'undefined') return;
  const sp = new URLSearchParams();
  sp.set('tab', 'logs');
  if (props.projectId) sp.set('projectId', props.projectId);
  if (search.value.trim()) sp.set('q', search.value.trim());
  if (levelFilter.value) sp.set('minLevel', levelFilter.value);
  if (eventTypeFilter.value) sp.set('type', eventTypeFilter.value);
  if (environmentFilter.value) sp.set('env', environmentFilter.value);
  if (serviceFilter.value.trim()) sp.set('service', serviceFilter.value.trim());
  if (traceIdFilter.value.trim()) sp.set('traceId', traceIdFilter.value.trim());
  if (userIdFilter.value.trim()) sp.set('userId', userIdFilter.value.trim());
  if (releaseFilter.value.trim()) sp.set('release', releaseFilter.value.trim());
  if (parsedMinDuration() !== undefined) sp.set('minMs', String(parsedMinDuration()));
  if (timeRange.value === 'custom') {
    const f = localInputToIso(customFromLocal.value);
    const t = localInputToIso(customToLocal.value);
    if (f) sp.set('fromUtc', f);
    if (t) sp.set('toUtc', t);
  } else if (timeRange.value) {
    sp.set('range', timeRange.value);
  }
  const next = `${window.location.pathname}?${sp.toString()}`;
  if (next !== `${window.location.pathname}${window.location.search}`) {
    window.history.replaceState(null, '', next);
  }
}

const hasActiveFilters = computed(() =>
  Boolean(
    search.value ||
    levelFilter.value ||
    eventTypeFilter.value ||
    environmentFilter.value ||
    serviceFilter.value ||
    timeRange.value ||
    traceIdFilter.value ||
    userIdFilter.value ||
    releaseFilter.value ||
    minDurationFilter.value
  )
);

function buildFilterParams() {
  return {
    projectId: props.projectId || undefined,
    minLevel: levelFilter.value || undefined,
    eventType: eventTypeFilter.value || undefined,
    environment: environmentFilter.value || undefined,
    serviceName: serviceFilter.value.trim() || undefined,
    userId: userIdFilter.value.trim() || undefined,
    release: releaseFilter.value.trim() || undefined,
    minDurationMs: parsedMinDuration(),
    traceId: traceIdFilter.value.trim() || undefined,
    search: search.value.trim() || undefined,
    fromUtc: computeFromUtc(),
    toUtc: computeToUtc()
  };
}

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
  appliedSearch.value = search.value.trim();
  syncLogsUrl();
  const seq = ++loadSeq;
  loading.value = true;
  try {
    const res = await api.getEvents({
      ...buildFilterParams(),
      page: page.value,
      pageSize: pageSize.value
    });
    if (seq !== loadSeq) return;
    events.value = res.items;
    totalCount.value = res.totalCount;
  } catch (err) {
    if (seq !== loadSeq) return;
    toastError(err, String(err), '检索日志失败');
  } finally {
    if (seq === loadSeq) loading.value = false;
  }
}

function applyFilters() {
  if (liveTailActive.value) {
    startLiveTail(false);
  } else {
    events.value = [];
    totalCount.value = 0;
    loadEvents(true);
  }
}

function applyPreset(p: { minLevel: string; eventType: string; minDurationMs: string }) {
  batchFilters(() => {
    levelFilter.value = p.minLevel;
    eventTypeFilter.value = p.eventType;
    minDurationFilter.value = p.minDurationMs;
    if (p.minDurationMs) showAdvancedFilters.value = true;
  });
}

function resetFilters() {
  batchFilters(() => {
    search.value = '';
    levelFilter.value = '';
    eventTypeFilter.value = '';
    environmentFilter.value = '';
    serviceFilter.value = '';
    timeRange.value = '';
    customFromLocal.value = '';
    customToLocal.value = '';
    traceIdFilter.value = '';
    userIdFilter.value = '';
    releaseFilter.value = '';
    minDurationFilter.value = '';
    emit('clear-url-filters');
  });
}

function filterByTrace(traceId: string) {
  traceIdFilter.value = traceId;
  applyFilters();
}

function handleDetailFieldFilter(payload: { field: 'service' | 'env' | 'user' | 'release'; value: string }) {
  if (payload.field === 'service') {
    serviceFilter.value = payload.value;
    applyFilters();
  } else if (payload.field === 'env') {
    if (environmentFilter.value !== payload.value) environmentFilter.value = payload.value;
    else applyFilters();
  } else if (payload.field === 'user') {
    userIdFilter.value = payload.value;
    showAdvancedFilters.value = true;
    applyFilters();
  } else if (payload.field === 'release') {
    releaseFilter.value = payload.value;
    showAdvancedFilters.value = true;
    applyFilters();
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

function splitHighlight(text: string, kw: string): { text: string; hit: boolean }[] {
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
  await copyWithToast(text, `当前 ${events.value.length} 条原始日志`);
}

async function exportFiltered(format: 'csv' | 'json') {
  if (exporting.value) return;
  exporting.value = format;
  const url = api.getExportEventsUrl(format, buildFilterParams());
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
    window.setTimeout(() => URL.revokeObjectURL(objUrl), 10_000);
    const totalHeader = Number(resp.headers.get('X-SunLog-Total-Count') || '0');
    const exportedHeader = Number(resp.headers.get('X-SunLog-Exported-Count') || '0');
    if (totalHeader > 0 && exportedHeader > 0 && totalHeader > exportedHeader) {
      toast.success(`已导出最新 ${exportedHeader} 条 ${format.toUpperCase()} 日志（共命中 ${totalHeader} 条，单次最多导出 5000 条）`);
    } else if (exportedHeader > 0) {
      toast.success(`已导出 ${exportedHeader} 条 ${format.toUpperCase()} 日志文件`);
    } else {
      toast.success(`已导出 ${format.toUpperCase()} 日志文件`);
    }
  } catch (err) {
    toastError(err, String(err), '导出失败');
  } finally {
    exporting.value = null;
  }
}

function toggleLiveTail() {
  if (liveTailActive.value) {
    stopLiveTail();
    loadEvents(true);
  } else {
    startLiveTail(true);
  }
}

const levelRankMap: Record<string, number> = {
  trace: 0,
  debug: 1,
  info: 2,
  warning: 3,
  error: 4,
  fatal: 5
};

function matchesClientLiveFilter(ev: LogEvent): boolean {
  if (props.projectId && ev.projectId !== props.projectId) return false;
  if (levelFilter.value) {
    const minRank = levelRankMap[levelFilter.value] ?? 0;
    const evRank = levelRankMap[ev.level] ?? 0;
    if (evRank < minRank) return false;
  }
  if (eventTypeFilter.value && ev.eventType !== eventTypeFilter.value) return false;
  if (environmentFilter.value && ev.environment.toLowerCase() !== environmentFilter.value.toLowerCase()) return false;
  const fromIso = computeFromUtc();
  if (fromIso) {
    const evMs = Date.parse(ev.timestamp);
    const fromMs = Date.parse(fromIso);
    if (!Number.isNaN(evMs) && !Number.isNaN(fromMs) && evMs < fromMs) return false;
  }
  const toIso = computeToUtc();
  if (toIso) {
    const evMs = Date.parse(ev.timestamp);
    const toMs = Date.parse(toIso);
    if (!Number.isNaN(evMs) && !Number.isNaN(toMs) && evMs > toMs) return false;
  }
  const svc = serviceFilter.value.trim().toLowerCase();
  if (svc && ev.serviceName.toLowerCase() !== svc) return false;
  const uid = userIdFilter.value.trim().toLowerCase();
  if (uid && (ev.userId ?? '').toLowerCase() !== uid) return false;
  const rel = releaseFilter.value.trim().toLowerCase();
  if (rel && ev.release.toLowerCase() !== rel) return false;
  const minDur = parsedMinDuration();
  if (minDur !== undefined && (ev.durationMs || 0) < minDur) return false;
  const tid = traceIdFilter.value.trim().toLowerCase();
  if (tid && (ev.traceId ?? '').toLowerCase() !== tid) return false;
  const kw = search.value.trim().toLowerCase();
  if (kw) {
    const tagsText = ev.tags ? Object.entries(ev.tags).map(([k, v]) => `${k}:${v}`).join(' ') : '';
    const hay = `${ev.message} ${ev.serviceName} ${ev.exceptionType ?? ''} ${ev.traceId ?? ''} ${tagsText}`.toLowerCase();
    if (!hay.includes(kw)) return false;
  }
  return true;
}

function startLiveTail(notify = false) {
  stopLiveTail();
  // Cancel any in-flight paged query and immediately clear loading state so switching to Live Tail never hangs on spinner
  loadSeq++;
  loading.value = false;
  appliedSearch.value = search.value.trim();
  page.value = 1;
  events.value = [];
  totalCount.value = 0;
  liveReceived.value = 0;
  const f = buildFilterParams();
  const params = new URLSearchParams();
  if (f.projectId) params.set('projectId', f.projectId);
  if (f.minLevel) params.set('minLevel', f.minLevel);
  if (f.eventType) params.set('eventType', f.eventType);
  if (f.environment) params.set('environment', f.environment);
  if (f.serviceName) params.set('serviceName', f.serviceName);
  if (f.userId) params.set('userId', f.userId);
  if (f.release) params.set('release', f.release);
  if (f.minDurationMs !== undefined) params.set('minDurationMs', String(f.minDurationMs));
  if (f.traceId) params.set('traceId', f.traceId);
  if (f.fromUtc) params.set('fromUtc', f.fromUtc);
  if (f.toUtc) params.set('toUtc', f.toUtc);
  const url = `/api/live-tail${params.toString() ? `?${params.toString()}` : ''}`;

  const currentEs = new EventSource(url);
  eventSource = currentEs;
  liveTailActive.value = true;
  liveTailReconnecting.value = false;
  liveTailConsecutiveErrors = 0;
  if (notify) toast.info('已建立 SSE Live Tail 实时日志流');

  currentEs.onopen = () => {
    if (eventSource !== currentEs) return;
    liveTailConsecutiveErrors = 0;
    liveTailReconnecting.value = false;
  };
  currentEs.onmessage = (msg) => {
    if (eventSource !== currentEs) return;
    liveTailConsecutiveErrors = 0;
    liveTailReconnecting.value = false;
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
  currentEs.onerror = async () => {
    if (eventSource !== currentEs || !liveTailActive.value) return;
    liveTailConsecutiveErrors += 1;
    liveTailReconnecting.value = true;
    try {
      const st = await api.getAuthStatus();
      if (eventSource !== currentEs || !liveTailActive.value) return;
      if (!st.authenticated) {
        stopLiveTail();
        triggerUnauthorized();
        return;
      }
    } catch {
      if (eventSource !== currentEs || !liveTailActive.value) return;
    }
    if (currentEs.readyState === EventSource.CLOSED || liveTailConsecutiveErrors >= 3) {
      stopLiveTail();
      toast.warning('Live Tail 连接已断开');
    }
  };
}

function stopLiveTail() {
  if (eventSource) {
    eventSource.close();
    eventSource = null;
  }
  liveTailActive.value = false;
  liveTailReconnecting.value = false;
  liveTailConsecutiveErrors = 0;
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
  const kw = appliedSearch.value;
  const baseIndex = liveTailActive.value ? 0 : (page.value - 1) * pageSize.value;
  return events.value.map((ev, idx) => ({
    ev,
    lineNum: baseIndex + idx + 1,
    formattedTime: formatTimestamp(ev.timestamp),
    levelColor: rawLevelColor(ev.level),
    badgeVariant: levelBadgeVariant(ev.level),
    segments: splitHighlight(ev.message, kw),
    highlightKey: kw
  }));
});

function syncFromUrl() {
  if (typeof window === 'undefined') return;
  const sp = new URLSearchParams(window.location.search);
  if (sp.get('tab') !== 'logs') return;
  batchFilters(() => {
    search.value = sp.get('q') ?? '';
    levelFilter.value = sp.get('minLevel') ?? '';
    eventTypeFilter.value = sp.get('type') ?? '';
    environmentFilter.value = sp.get('env') ?? '';
    serviceFilter.value = sp.get('service') ?? '';
    traceIdFilter.value = sp.get('traceId') ?? '';
    userIdFilter.value = sp.get('userId') ?? '';
    releaseFilter.value = sp.get('release') ?? '';
    minDurationFilter.value = sp.get('minMs') ?? '';
    timeRange.value = sp.get('range') ?? (sp.get('fromUtc') || sp.get('toUtc') ? 'custom' : '');
    customFromLocal.value = isoToLocalInput(sp.get('fromUtc'));
    customToLocal.value = isoToLocalInput(sp.get('toUtc'));
    showAdvancedFilters.value = Boolean(userIdFilter.value || releaseFilter.value || minDurationFilter.value);
  });
}

watch(
  () => [props.initialTraceId, props.initialServiceName, props.initialMinLevel, props.initialEnvironment] as const,
  ([tid, svc, lv, env]) => {
    const nextTid = tid ?? '';
    const nextSvc = svc ?? '';
    const nextLv = lv ?? '';
    const nextEnv = env ?? '';
    if (
      nextTid === traceIdFilter.value &&
      nextSvc === serviceFilter.value &&
      nextLv === levelFilter.value &&
      nextEnv === environmentFilter.value
    ) {
      return;
    }
    batchFilters(() => {
      traceIdFilter.value = nextTid;
      serviceFilter.value = nextSvc;
      levelFilter.value = nextLv;
      environmentFilter.value = nextEnv;
    });
  }
);

watch(
  () => props.projectId,
  async () => {
    loadSavedViews();
    const token = ++suppressBatchToken;
    suppressFilterWatch = true;
    await loadEnvironments();
    nextTick(() => {
      if (token === suppressBatchToken) suppressFilterWatch = false;
    });
    applyFilters();
  }
);

// Filter dropdown changes reload or cleanly reset+reconnect Live Tail
watch([levelFilter, eventTypeFilter, environmentFilter, timeRange], () => {
  if (suppressFilterWatch) return;
  if (timeRange.value === 'custom' && !customFromLocal.value && !customToLocal.value) {
    const now = new Date();
    customToLocal.value = isoToLocalInput(now.toISOString());
    customFromLocal.value = isoToLocalInput(new Date(now.getTime() - 3600_000).toISOString());
  }
  applyFilters();
});

// PageSize changes only affect paged queries (never tear down an active Live Tail SSE stream!)
watch(pageSize, () => {
  if (!liveTailActive.value) {
    loadEvents(true);
  }
});

onMounted(async () => {
  window.addEventListener('popstate', syncFromUrl);
  loadSavedViews();
  const token = ++suppressBatchToken;
  suppressFilterWatch = true;
  await loadEnvironments();
  nextTick(() => {
    if (token === suppressBatchToken) suppressFilterWatch = false;
  });
  loadEvents(false);
});
onBeforeUnmount(() => {
  window.removeEventListener('popstate', syncFromUrl);
  stopLiveTail();
});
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
              placeholder="全文检索：异常消息、方法名、服务名、TraceId 或关键词回车…"
              clearable
              class="flex-1"
              @enter="applyFilters"
              @clear="applyFilters"
            >
              <template #prefix><Search class="h-3.5 w-3.5" /></template>
            </UiInput>
            <UiButton size="sm" @click="applyFilters">检索</UiButton>
          </div>

          <div v-if="environments.length > 0" class="w-[114px]">
            <UiSelect v-model="environmentFilter" :options="environmentOptions" aria-label="环境过滤" />
          </div>

          <div class="w-[116px]">
            <UiSelect v-model="timeRange" :options="timeRangeOptions" aria-label="时间范围过滤" />
          </div>

          <div class="w-[112px]">
            <UiSelect v-model="levelFilter" :options="levelOptions" aria-label="日志级别过滤" />
          </div>

          <div class="w-[112px]">
            <UiSelect v-model="eventTypeFilter" :options="typeOptions" aria-label="日志来源过滤" />
          </div>

          <UiInput
            v-model="serviceFilter"
            placeholder="按服务名"
            clearable
            class="w-[132px]"
            input-class="font-mono text-xs"
            @enter="applyFilters"
            @clear="applyFilters"
          />

          <UiInput
            v-model="traceIdFilter"
            placeholder="按 TraceId"
            clearable
            class="w-[152px]"
            input-class="font-mono text-xs"
            @enter="applyFilters"
            @clear="applyFilters"
          />

          <UiButton
            variant="outline"
            size="sm"
            :class="showAdvancedFilters || userIdFilter || releaseFilter || minDurationFilter ? 'border-primary/50 text-primary' : ''"
            @click="showAdvancedFilters = !showAdvancedFilters"
          >
            <SlidersHorizontal class="h-3.5 w-3.5" /> 高级
          </UiButton>

          <UiButton
            :variant="liveTailActive ? 'destructive' : 'outline'"
            size="sm"
            @click="toggleLiveTail"
          >
            <PauseCircle v-if="liveTailActive" class="h-3.5 w-3.5" />
            <PlayCircle v-else class="h-3.5 w-3.5" />
            {{ liveTailActive ? (liveTailReconnecting ? `重连中… (+${liveReceived})` : `实时流 (+${liveReceived})`) : '开启 Live Tail' }}
          </UiButton>
        </div>

        <!-- Custom Absolute Time Range Bar -->
        <div
          v-if="timeRange === 'custom'"
          class="flex flex-wrap items-center gap-2 rounded-lg border border-border bg-muted/30 px-3 py-2 text-xs"
        >
          <span class="font-medium text-muted-foreground">自定义时间段：</span>
          <input
            v-model="customFromLocal"
            type="datetime-local"
            aria-label="开始时间"
            class="h-8 rounded-md border border-input bg-card px-2 font-mono text-xs text-foreground focus:outline-none focus:ring-2 focus:ring-ring/40"
          />
          <span class="text-muted-foreground">至</span>
          <input
            v-model="customToLocal"
            type="datetime-local"
            aria-label="结束时间"
            class="h-8 rounded-md border border-input bg-card px-2 font-mono text-xs text-foreground focus:outline-none focus:ring-2 focus:ring-ring/40"
          />
          <UiButton size="xs" @click="applyFilters">应用时段</UiButton>
        </div>

        <!-- Advanced Structured Field Filters -->
        <div
          v-if="showAdvancedFilters"
          class="flex flex-wrap items-center gap-2 rounded-lg border border-border bg-muted/25 px-3 py-2"
        >
          <UiInput
            v-model="userIdFilter"
            placeholder="按用户 ID（userId）"
            clearable
            class="w-[165px]"
            input-class="font-mono text-xs"
            @enter="applyFilters"
            @clear="applyFilters"
          />
          <UiInput
            v-model="releaseFilter"
            placeholder="按版本（如 1.0.0）"
            clearable
            class="w-[155px]"
            input-class="font-mono text-xs"
            @enter="applyFilters"
            @clear="applyFilters"
          />
          <UiInput
            v-model="minDurationFilter"
            type="number"
            :min="0"
            placeholder="最小耗时 (ms)"
            clearable
            class="w-[150px]"
            input-class="font-mono text-xs"
            @enter="applyFilters"
            @clear="applyFilters"
          />
          <UiButton variant="outline" size="xs" @click="applyFilters">应用高级筛选</UiButton>
        </div>

        <div class="flex flex-wrap items-center justify-between gap-2">
          <div class="flex flex-wrap items-center gap-1.5">
            <span class="text-xs text-muted-foreground">快捷筛选：</span>
            <button
              v-for="p in quickPresets"
              :key="p.label"
              type="button"
              class="rounded-md border border-border bg-muted/50 px-2 py-0.5 text-[11px] font-medium text-muted-foreground transition-colors hover:border-primary/40 hover:bg-primary/5 hover:text-foreground"
              @click="activeSavedViewId = ''; applyPreset(p)"
            >
              {{ p.label }}
            </button>
            <button
              v-if="hasActiveFilters"
              type="button"
              class="inline-flex items-center gap-1 rounded-md border border-primary/35 bg-primary/[0.06] px-2 py-0.5 text-[11px] font-medium text-primary transition-colors hover:bg-primary/10"
              @click="openSaveViewDialog"
            >
              <BookmarkPlus class="h-3 w-3" /> 保存当前查询
            </button>
            <button
              v-if="hasActiveFilters"
              type="button"
              class="inline-flex items-center gap-1 px-1.5 text-[11px] font-medium text-muted-foreground hover:text-primary hover:underline"
              @click="activeSavedViewId = ''; resetFilters()"
            >
              <X class="h-3 w-3" /> 清空条件
            </button>
          </div>

          <div class="flex items-center gap-2">
            <span class="font-mono text-xs text-muted-foreground tabular-nums">
              本页 常规 {{ levelBreakdown.info }} · 警告 {{ levelBreakdown.warn }} · 错误 {{ levelBreakdown.err }}（共 {{ totalCount.toLocaleString() }} 条）
            </span>
            <UiButton variant="outline" size="xs" :loading="exporting === 'csv'" :disabled="Boolean(exporting)" @click="exportFiltered('csv')">
              <Download v-if="exporting !== 'csv'" class="h-3 w-3" /> CSV
            </UiButton>
            <UiButton variant="outline" size="xs" :loading="exporting === 'json'" :disabled="Boolean(exporting)" @click="exportFiltered('json')">
              <Download v-if="exporting !== 'json'" class="h-3 w-3" /> JSON
            </UiButton>
          </div>
        </div>

        <!-- Saved Views Bar -->
        <div v-if="savedViews.length > 0" class="flex flex-wrap items-center gap-1.5 border-t border-border/70 pt-2.5">
          <span class="inline-flex items-center gap-1 text-xs text-muted-foreground">
            <Bookmark class="h-3 w-3 text-primary" /> 常用视图：
          </span>
          <div
            v-for="v in savedViews"
            :key="v.id"
            class="inline-flex items-center gap-1 rounded-md border px-2 py-0.5 text-[11px] transition-colors"
            :class="
              activeSavedViewId === v.id
                ? 'border-primary bg-primary/10 text-primary'
                : 'border-border bg-card text-foreground hover:border-primary/40'
            "
          >
            <button type="button" class="inline-flex items-center gap-1 font-medium" @click="applySavedView(v)">
              <span>{{ v.name }}</span>
              <span v-if="v.isShared" class="rounded bg-primary/10 px-1 text-[10px] text-primary">共享</span>
            </button>
            <button
              v-if="canDeleteSavedView(v)"
              type="button"
              class="ml-0.5 text-muted-foreground hover:text-destructive"
              title="删除常用视图"
              @click.stop="deleteSavedView(v)"
            >
              <X class="h-3 w-3" />
            </button>
          </div>
        </div>
      </div>
    </UiCard>

    <!-- Dual-Tab Log Center: Raw Log Terminal (Default) + Structured Table -->
    <UiCard class="p-4">
      <div class="mb-3.5 flex flex-wrap items-center justify-between gap-3 border-b border-border pb-3">
        <UiTabs
          :model-value="viewTab"
          :options="viewTabOptions"
          @update:model-value="viewTab = $event as 'raw' | 'table'"
        >
          <template #icon="{ value }">
            <Terminal v-if="value === 'raw'" class="h-3.5 w-3.5" />
            <Table2 v-else class="h-3.5 w-3.5" />
          </template>
        </UiTabs>

        <div v-if="!liveTailActive && totalCount > 0" class="flex flex-wrap items-center gap-2 text-xs text-muted-foreground">
          <div class="w-[104px]">
            <UiSelect v-model="pageSize" :options="pageSizeOptions" size="sm" aria-label="每页条数" />
          </div>
          <UiPagination
            :page="page"
            :total="totalCount"
            :page-size="pageSize"
            :loading="loading"
            compact
            @change="page = $event; loadEvents(false)"
          />
        </div>
      </div>

      <!-- Tab 1: Intuitive Raw Logs Terminal -->
      <div v-if="viewTab === 'raw'" class="sun-raw-terminal">
        <!-- Terminal Header Bar -->
        <div
          class="flex flex-wrap items-center justify-between gap-3 border-b border-slate-400/15 bg-terminal-header px-4 py-2.5 text-xs"
        >
          <div class="flex items-center gap-2 font-mono text-slate-300">
            <span
              class="inline-block h-2 w-2 rounded-full"
              :class="liveTailActive ? 'animate-pulse bg-emerald-400' : 'bg-sky-400'"
            />
            <span class="font-semibold tracking-wide">{{ liveTailActive ? 'LIVE TAIL STREAM' : 'RAW LOG STREAM' }}</span>
            <span class="hidden text-slate-400 sm:inline">· 点击任意行查看完整堆栈与结构化 JSON</span>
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
          <UiLoadingOverlay :show="loading" class="bg-slate-950/60" />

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
              <span class="w-7 shrink-0 select-none text-right text-[11px] text-slate-400 tabular-nums">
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
                    @click.stop="filterByTrace(row.ev.traceId!)"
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

      <!-- Tab 2: Structured Data Table -->
      <div v-else class="relative overflow-x-auto rounded-lg border border-border">
        <UiLoadingOverlay :show="loading" />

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
                      @click.stop="filterByTrace(row.ev.traceId!)"
                    >
                      {{ row.ev.traceId.slice(0, 12) }}
                    </button>
                    <span v-else class="text-muted-foreground">-</span>
                  </td>
                </tr>
              </tbody>
            </table>
      </div>
    </UiCard>

    <!-- Isolated Right-side Detail Sheet -->
    <LogEventDetailSheet
      v-model:open="drawerOpen"
      :event="activeEvent"
      @filter-trace="filterByTrace"
      @filter-field="handleDetailFieldFilter"
      @select-event="activeEvent = $event"
    />

    <!-- Save Current Log Query Dialog -->
    <UiDialog
      v-model:open="saveViewOpen"
      title="保存为常用查询视图"
      description="将当前的日志过滤条件保存为一键快捷视图，方便团队高频排障复用。"
      max-width="max-w-md"
    >
      <form id="save-view-form" class="space-y-3.5" @submit.prevent="submitSaveView">
        <div class="space-y-1.5">
          <label class="text-xs font-medium text-foreground">视图名称 <span class="text-destructive">*</span></label>
          <UiInput
            v-model="saveViewName"
            placeholder="例如：生产 5xx 慢请求、支付服务异常"
          />
        </div>
        <div v-if="timeRange === 'custom'" class="rounded-lg border border-amber-500/30 bg-amber-500/[0.06] px-3 py-2 text-[11px] text-amber-800 dark:text-amber-300">
          提示：当前处于「自定义时段」，常用视图仅保存相对时间范围与其他筛选条件，不会固化绝对起止时间。
        </div>
        <div v-if="canWrite" class="flex items-center justify-between rounded-lg border border-border bg-muted/30 px-3 py-2.5 text-xs">
          <div>
            <div class="font-medium text-foreground">团队共享视图</div>
            <div class="text-[11px] text-muted-foreground">开启后同项目成员均可直接使用该视图</div>
          </div>
          <UiSwitch v-model="saveViewShared" />
        </div>
      </form>
      <template #footer>
        <UiButton variant="outline" size="sm" @click="saveViewOpen = false">取消</UiButton>
        <UiButton type="submit" form="save-view-form" size="sm" :loading="saveViewSubmitting">保存视图</UiButton>
      </template>
    </UiDialog>
  </div>
</template>
