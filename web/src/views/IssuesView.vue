<script setup lang="ts">
import { computed, nextTick, onMounted, ref, shallowRef, watch } from 'vue';
import { toast } from 'vue-sonner';
import {
  BarChart3,
  Bot,
  CheckCircle2,
  Clock,
  EyeOff,
  GitBranch,
  Link2,
  MessageSquare,
  RotateCcw,
  Search,
  Send,
  Sparkles,
  Trash2
} from 'lucide-vue-next';
import {
  api,
  formatDateTime,
  formatRelativeTime,
  formatTimestamp,
  type HistogramBucket,
  type IssueActivity,
  type IssueDetailResponse,
  type IssueStack,
  type IssueStatus,
  type LogEvent
} from '@/api';
import { pad2 } from '@/lib/format';
import { copyWithToast, statusMeta, toastError, type BadgeVariant } from '@/lib/meta';
import { useEnvironments } from '@/composables/useEnvironments';
import UiCard from '@/components/ui/UiCard.vue';
import UiButton from '@/components/ui/UiButton.vue';
import UiBadge from '@/components/ui/UiBadge.vue';
import UiInput from '@/components/ui/UiInput.vue';
import UiSelect from '@/components/ui/UiSelect.vue';
import UiSegmented from '@/components/ui/UiSegmented.vue';
import UiCheckbox from '@/components/ui/UiCheckbox.vue';
import UiDialog from '@/components/ui/UiDialog.vue';
import UiTabs from '@/components/ui/UiTabs.vue';
import UiLoadingOverlay from '@/components/ui/UiLoadingOverlay.vue';
import UiPagination from '@/components/ui/UiPagination.vue';
import LogEventDetailSheet from '@/components/LogEventDetailSheet.vue';
import StackFramesList from '@/components/StackFramesList.vue';

const props = defineProps<{
  projectId: string;
  initialIssueId?: string;
  currentUserId?: string;
  isAdmin?: boolean;
  canWrite: boolean;
}>();

const emit = defineEmits<{
  (e: 'jump-trace', traceId: string): void;
  (e: 'jump-log-field', field: 'service' | 'env' | 'release' | 'userId', value: string): void;
  (e: 'issue-selected', issueId: string): void;
}>();

const statusFilter = ref<string>('');
const environmentFilter = ref<string>('');
const serviceFilter = ref<string>('');
const { environments, environmentOptions, loadEnvironments } = useEnvironments(
  () => props.projectId,
  environmentFilter
);
const sortBy = ref<string>('last_seen');
const search = ref('');
const page = ref(1);
const pageSize = 25;
const totalIssues = ref(0);
const loadingList = ref(false);
const loadingDetail = ref(false);
const statusUpdating = ref(false);
const bulkWorking = ref(false);
const detailTab = ref<'stack' | 'trace' | 'samples' | 'activity'>('stack');
const sampleDrawerOpen = ref(false);
const activeSampleEvent = shallowRef<LogEvent | null>(null);

// Per-issue frequency bar chart (24h / 7d)
const issueHistHours = ref<24 | 168>(24);
const histRangeOptions = [
  { label: '24h', value: 24 },
  { label: '7d', value: 168 }
];
const issueHistLoading = ref(false);
const issueHistBuckets = shallowRef<HistogramBucket[]>([]);
let histSeq = 0;

// Conditional Ignore (Snooze) dialog (single or bulk)
type IgnoreMode = '24h' | 'forever';
const ignoreModalOpen = ref(false);
const ignoreModalMode = ref<'single' | 'bulk'>('single');
const ignoreStrategy = ref<IgnoreMode>('24h');

// Issue comments composer
const commentDraft = ref('');
const commentSubmitting = ref(false);
const deletingActivityIds = ref(new Set<string>());

const issues = shallowRef<IssueStack[]>([]);
const checkedIds = ref<string[]>([]);
const selectedId = ref<string>('');
const detail = ref<IssueDetailResponse | null>(null);
let listSeq = 0;
let detailSeq = 0;
let pinnedIssueId = props.initialIssueId || '';
let suppressFilterWatch = false;
let suppressToken = 0;

const statusOptions = [
  { label: '全部', value: '' },
  { label: '待处理', value: 'open' },
  { label: '已修复', value: 'fixed' },
  { label: '已忽略', value: 'ignored' }
];

const sortOptions = [
  { label: '最近发生优先', value: 'last_seen' },
  { label: '累计频次优先', value: 'occurrences' },
  { label: '影响用户优先', value: 'affected_users' },
  { label: '首次发现优先', value: 'first_seen' }
];

const detailTabOptions = computed(() => {
  const traceCount = (detail.value?.sampleEvent?.breadcrumbs?.length ?? 0) + (detail.value?.traceEvents?.length ?? 0);
  return [
    { value: 'stack', label: '调用堆栈与 HTTP 上下文' },
    { value: 'trace', label: `行为轨迹 & Trace 瀑布 (${traceCount})` },
    { value: 'samples', label: `近期样本 (${detail.value?.recentEvents.length ?? 0})` },
    { value: 'activity', label: `协作与时间线 (${detail.value?.activities?.length ?? 0})` }
  ];
});

function formatSnoozeHint(issue: IssueStack): string {
  if (issue.status !== 'ignored') return '';
  if (issue.snoozeUntil) return `定时忽略至 ${formatDateTime(issue.snoozeUntil)}`;
  return '';
}

const allChecked = computed(
  () => issues.value.length > 0 && checkedIds.value.length === issues.value.length
);

const traceMaxDuration = computed(() => {
  const list = detail.value?.traceEvents ?? [];
  return Math.max(...list.map((e) => e.durationMs || 1), 10);
});

const issueHistBars = computed(() => {
  const hours = issueHistHours.value;
  const bucketMs = (hours <= 24 ? 60 : 360) * 60_000;
  const count = hours <= 24 ? 24 : 28;
  const nowSlot = Math.floor(Date.now() / bucketMs) * bucketMs;
  const bySlot = new Map<number, number>();
  for (const b of issueHistBuckets.value) {
    const ms = Date.parse(b.bucketStartUtc);
    if (!Number.isNaN(ms)) {
      const slot = Math.floor(ms / bucketMs) * bucketMs;
      bySlot.set(slot, (bySlot.get(slot) ?? 0) + (b.totalCount || 0));
    }
  }
  const bars: Array<{ startMs: number; count: number; label: string }> = [];
  for (let i = count - 1; i >= 0; i--) {
    const startMs = nowSlot - i * bucketMs;
    const d = new Date(startMs);
    const label = `${pad2(d.getMonth() + 1)}-${pad2(d.getDate())} ${pad2(d.getHours())}:00`;
    bars.push({ startMs, count: bySlot.get(startMs) ?? 0, label });
  }
  const maxVal = Math.max(...bars.map((b) => b.count), 1);
  const sum = bars.reduce((acc, b) => acc + b.count, 0);
  return {
    sum,
    bars: bars.map((b) => ({
      ...b,
      pct: b.count > 0 ? Math.max(12, Math.round((b.count / maxVal) * 100)) : 4
    }))
  };
});

function buildIssueQuery() {
  return {
    projectId: props.projectId || undefined,
    status: statusFilter.value || undefined,
    environment: environmentFilter.value || undefined,
    serviceName: serviceFilter.value.trim() || undefined,
    search: search.value.trim() || undefined,
    sortBy: sortBy.value,
    page: page.value,
    pageSize
  };
}

async function loadIssueHistogram(issueId: string, projectId?: string) {
  const seq = ++histSeq;
  issueHistLoading.value = true;
  try {
    const data = await api.getIssueHistogram(issueId, issueHistHours.value, projectId);
    if (seq !== histSeq) return;
    issueHistBuckets.value = data;
  } catch {
    if (seq === histSeq) issueHistBuckets.value = [];
  } finally {
    if (seq === histSeq) issueHistLoading.value = false;
  }
}

async function loadIssues(resetPage = false) {
  if (resetPage) page.value = 1;
  const seq = ++listSeq;
  loadingList.value = true;
  checkedIds.value = [];
  try {
    let res = await api.getIssues(buildIssueQuery());
    if (seq !== listSeq) return;

    if (res.items.length === 0 && res.totalCount > 0 && page.value > 1) {
      page.value = Math.max(1, Math.ceil(res.totalCount / pageSize));
      res = await api.getIssues(buildIssueQuery());
      if (seq !== listSeq) return;
    }

    issues.value = res.items;
    totalIssues.value = res.totalCount;
    loadingList.value = false;

    if (pinnedIssueId) {
      const targetId = pinnedIssueId;
      pinnedIssueId = '';
      // If watch(initialIssueId) already started loading targetId, keep it; otherwise load with fallback
      if (selectedId.value !== targetId || (!loadingDetail.value && detail.value?.issue.id !== targetId)) {
        const ok = await selectIssue(targetId, true);
        if (!ok && seq === listSeq) {
          if (res.items.length > 0) void selectIssue(res.items[0].id);
          else clearSelection();
        }
      }
    } else if (selectedId.value && res.items.some((x) => x.id === selectedId.value)) {
      void selectIssue(selectedId.value);
    } else if (res.items.length > 0) {
      void selectIssue(res.items[0].id);
    } else {
      clearSelection();
    }
  } catch (err) {
    if (seq !== listSeq) return;
    toastError(err, String(err), '加载异常列表失败');
  } finally {
    if (seq === listSeq) loadingList.value = false;
  }
}

function clearSelection() {
  detailSeq++;
  histSeq++;
  selectedId.value = '';
  detail.value = null;
  issueHistBuckets.value = [];
  loadingDetail.value = false;
  commentDraft.value = '';
  emit('issue-selected', '');
}

async function selectIssue(id: string, silentIfMissing = false): Promise<boolean> {
  if (detail.value?.issue.id !== id) {
    commentDraft.value = '';
  }
  const seq = ++detailSeq;
  selectedId.value = id;
  emit('issue-selected', id);
  loadingDetail.value = true;
  try {
    const res = await api.getIssueDetail(id, props.projectId || undefined);
    if (seq !== detailSeq) return false;
    detail.value = res;
    loadIssueHistogram(res.issue.id, res.issue.projectId);
    return true;
  } catch (err) {
    if (seq !== detailSeq) return false;
    if (!silentIfMissing) toastError(err, String(err), '加载异常详情失败');
    return false;
  } finally {
    if (seq === detailSeq) loadingDetail.value = false;
  }
}

async function refreshActivities() {
  if (!detail.value) return;
  const targetId = detail.value.issue.id;
  try {
    const acts = await api.getIssueActivities(targetId, detail.value.issue.projectId);
    if (detail.value?.issue.id === targetId) {
      detail.value = { ...detail.value, activities: acts };
    }
  } catch {
    // ignore
  }
}

const sampleTagEntries = computed(() => Object.entries(detail.value?.sampleEvent?.tags ?? {}));
const samplePropJson = computed(() => {
  const propsObj = detail.value?.sampleEvent?.properties;
  if (!propsObj || Object.keys(propsObj).length === 0) return '';
  return JSON.stringify(propsObj, null, 2);
});

function httpStatusVariant(code?: number): BadgeVariant {
  if (!code || code >= 500) return 'rose';
  if (code >= 400) return 'amber';
  return 'emerald';
}

function openSampleSheet(ev: LogEvent) {
  activeSampleEvent.value = ev;
  sampleDrawerOpen.value = true;
}

function handleSampleFieldFilter(payload: { field: 'service' | 'env' | 'user' | 'release'; value: string }) {
  const mapped = payload.field === 'user' ? 'userId' : payload.field;
  emit('jump-log-field', mapped, payload.value);
}

function openIgnoreModal(mode: 'single' | 'bulk') {
  ignoreModalMode.value = mode;
  ignoreStrategy.value = '24h';
  ignoreModalOpen.value = true;
}

async function confirmIgnore() {
  const opts = ignoreStrategy.value === '24h' ? { snoozeHours: 24 } : undefined;
  const ok =
    ignoreModalMode.value === 'single'
      ? await changeStatus('ignored', opts)
      : await applyBulkStatus('ignored', opts);
  if (ok) ignoreModalOpen.value = false;
}

async function changeStatus(
  status: IssueStatus,
  options?: { snoozeHours?: number }
): Promise<boolean> {
  if (!detail.value || statusUpdating.value) return false;
  const targetId = detail.value.issue.id;
  const targetProjectId = detail.value.issue.projectId || props.projectId || undefined;
  statusUpdating.value = true;
  try {
    const updated = await api.updateIssueStatus(targetId, status, options, targetProjectId);
    if (detail.value?.issue.id === targetId) {
      detail.value = { ...detail.value, issue: updated };
      await refreshActivities();
    }
    if (status === 'fixed') {
      toast.success('已标记为已修复');
    } else if (status === 'ignored' && updated.snoozeUntil) {
      toast.success('已定时忽略 24 小时，到期后收到新异常将自动重新开启');
    } else {
      toast.success('状态已更新');
    }
    if (statusFilter.value && updated.status !== statusFilter.value) {
      await loadIssues(false);
    } else {
      issues.value = issues.value.map((i) => (i.id === updated.id ? updated : i));
    }
    return true;
  } catch (err) {
    toastError(err, '更新状态失败');
    return false;
  } finally {
    statusUpdating.value = false;
  }
}

async function submitComment() {
  if (!detail.value || !props.canWrite || commentSubmitting.value) return;
  const content = commentDraft.value.trim();
  if (!content) return;
  const targetId = detail.value.issue.id;
  commentSubmitting.value = true;
  try {
    const created = await api.addIssueComment(targetId, content, detail.value.issue.projectId);
    if (detail.value?.issue.id === targetId) {
      commentDraft.value = '';
      const prev = detail.value.activities ?? [];
      detail.value = { ...detail.value, activities: [...prev, created] };
    }
    toast.success('排查笔记已保存');
  } catch (err) {
    toastError(err, '发表笔记失败');
  } finally {
    commentSubmitting.value = false;
  }
}

function canDeleteActivity(act: IssueActivity): boolean {
  if (!props.canWrite) return false;
  if (act.activityType !== 'comment' && act.activityType !== 'ai_note') return false;
  return Boolean(props.isAdmin || (props.currentUserId && act.actorUserId === props.currentUserId));
}

async function deleteActivity(act: IssueActivity) {
  if (!detail.value || deletingActivityIds.value.has(act.id)) return;
  const targetId = detail.value.issue.id;
  const next = new Set(deletingActivityIds.value);
  next.add(act.id);
  deletingActivityIds.value = next;
  try {
    await api.deleteIssueComment(targetId, act.id);
    if (detail.value?.issue.id === targetId) {
      detail.value = {
        ...detail.value,
        activities: (detail.value.activities ?? []).filter((x) => x.id !== act.id)
      };
    }
    toast.success('笔记已删除');
  } catch (err) {
    toastError(err, '删除笔记失败');
  } finally {
    const after = new Set(deletingActivityIds.value);
    after.delete(act.id);
    deletingActivityIds.value = after;
  }
}

function toggleCheck(id: string) {
  if (checkedIds.value.includes(id)) checkedIds.value = checkedIds.value.filter((x) => x !== id);
  else checkedIds.value = [...checkedIds.value, id];
}

function toggleAllChecks() {
  checkedIds.value = allChecked.value ? [] : issues.value.map((x) => x.id);
}

async function applyBulkStatus(
  status: IssueStatus,
  options?: { snoozeHours?: number }
): Promise<boolean> {
  if (checkedIds.value.length === 0 || bulkWorking.value) return false;
  bulkWorking.value = true;
  try {
    const res = await api.bulkUpdateIssues(checkedIds.value, status, options, props.projectId || undefined);
    toast.success(`已批量更新 ${res.updated} 项异常状态`);
    await loadIssues(false);
    return true;
  } catch (err) {
    toastError(err, '批量操作失败');
    return false;
  } finally {
    bulkWorking.value = false;
  }
}

const copyShareLink = () => copyWithToast(window.location.href, '当前异常深链');

async function copyAiDiagnosticPrompt() {
  if (!detail.value) return;
  const { issue, sampleEvent } = detail.value;
  const lines: string[] = [
    `请帮我排查以下 SunLog 线上异常并定位根因与修复方案：`,
    ``,
    `## 异常摘要`,
    `- **Issue ID**: \`${issue.id}\` | **Project ID**: \`${issue.projectId}\``,
    `- **标题**: ${issue.title}`,
    `- **定位函数**: \`${issue.culprit}\``,
    `- **服务 / 环境**: \`${issue.serviceName}\` / \`${issue.environment}\``,
    `- **状态**: ${issue.status} | **累计触发**: ${issue.totalOccurrences} 次 | **影响用户**: ${issue.affectedUsers} 人`
  ];

  if (sampleEvent) {
    if (sampleEvent.traceId) {
      lines.push(`- **样本事件 ID**: \`${sampleEvent.id}\` | **TraceId**: \`${sampleEvent.traceId}\``);
    } else {
      lines.push(`- **样本事件 ID**: \`${sampleEvent.id}\``);
    }
    if (sampleEvent.http) {
      lines.push(
        `- **HTTP 请求**: \`${sampleEvent.http.method || 'GET'} ${sampleEvent.http.url || ''}\`${sampleEvent.http.statusCode ? ` (HTTP ${sampleEvent.http.statusCode})` : ''}`
      );
    }

    const frames = (sampleEvent.stackFrames ?? []).filter((f) => f.inApp).slice(0, 6);
    const displayFrames = frames.length > 0 ? frames : (sampleEvent.stackFrames ?? []).slice(0, 6);
    if (displayFrames.length > 0) {
      lines.push('', '## 核心调用堆栈');
      for (const f of displayFrames) {
        const loc = f.fileName ? `${f.fileName}:${f.lineNumber ?? ''}` : '';
        lines.push(`- \`${f.function}\`${loc ? ` (${loc})` : ''}`);
      }
    } else if (sampleEvent.stackTrace) {
      lines.push('', '## 原始异常堆栈', '```', sampleEvent.stackTrace.slice(0, 2000), '```');
    }

    if (sampleEvent.breadcrumbs?.length) {
      lines.push('', '## 最近行为轨迹（Breadcrumbs）');
      for (const b of sampleEvent.breadcrumbs.slice(-6)) {
        lines.push(`- [${b.category}] ${b.message}`);
      }
    }
  }

  lines.push(
    '',
    '## MCP 深入排障与结论回写提示',
    `如已连接 SunLog MCP Server，可调用：`,
    `- \`get_issue_detail(issueId="${issue.id}", projectId="${issue.projectId}")\``,
    ...(sampleEvent?.traceId
      ? [`- \`get_trace_timeline(traceId="${sampleEvent.traceId}", projectId="${issue.projectId}")\``]
      : []),
    ...(sampleEvent?.id
      ? [`- \`get_surrounding_logs(eventId="${sampleEvent.id}", projectId="${issue.projectId}")\``]
      : []),
    `- 定位修复后可调用 \`add_issue_comment(issueId="${issue.id}", content="根因与修复说明", commitRef="...")\` 将结论回写到 SunLog 团队时间线。`
  );

  await copyWithToast(lines.join('\n'), 'AI 诊断上下文（可直接粘贴到 Cursor / Claude Code / Antigravity）');
}

watch(
  () => props.projectId,
  async () => {
    const tok = ++suppressToken;
    suppressFilterWatch = true;
    await loadEnvironments();
    nextTick(() => {
      if (tok === suppressToken) suppressFilterWatch = false;
    });
    loadIssues(true);
  }
);
watch([statusFilter, environmentFilter, sortBy], () => {
  if (!suppressFilterWatch) loadIssues(true);
});
watch(issueHistHours, () => {
  if (detail.value) loadIssueHistogram(detail.value.issue.id, detail.value.issue.projectId);
});
watch(
  () => props.initialIssueId,
  (id) => {
    if (id && id !== selectedId.value) {
      pinnedIssueId = id;
      selectIssue(id);
    } else if (!id && selectedId.value && issues.value.length > 0 && selectedId.value !== issues.value[0].id) {
      selectIssue(issues.value[0].id);
    }
  }
);
onMounted(async () => {
  const tok = ++suppressToken;
  suppressFilterWatch = true;
  await loadEnvironments();
  nextTick(() => {
    if (tok === suppressToken) suppressFilterWatch = false;
  });
  loadIssues(false);
});
</script>

<template>
  <div class="space-y-4">
    <!-- Filter Bar -->
    <UiCard class="p-3.5">
      <div class="flex flex-wrap items-center justify-between gap-3">
        <UiSegmented
          :model-value="statusFilter"
          :options="statusOptions"
          @update:model-value="statusFilter = String($event)"
        />
        <div class="flex w-full flex-wrap items-center gap-2 sm:w-auto">
          <div class="flex w-full flex-wrap items-center gap-1.5 sm:w-auto">
            <UiInput
              v-model="search"
              placeholder="搜索标题、类型或函数…"
              clearable
              class="min-w-[200px] flex-1 sm:w-[235px] sm:flex-none"
              @enter="loadIssues(true)"
              @clear="loadIssues(true)"
            >
              <template #prefix><Search class="h-3.5 w-3.5" /></template>
            </UiInput>
            <UiInput
              v-model="serviceFilter"
              placeholder="按服务名"
              clearable
              class="w-[126px]"
              input-class="font-mono text-xs"
              @enter="loadIssues(true)"
              @clear="loadIssues(true)"
            />
            <UiButton variant="outline" size="sm" :disabled="loadingList" @click="loadIssues(true)">搜索</UiButton>
          </div>
          <div v-if="environments.length > 0" class="w-[112px]">
            <UiSelect v-model="environmentFilter" :options="environmentOptions" aria-label="环境筛选" />
          </div>
          <div class="w-[138px]">
            <UiSelect v-model="sortBy" :options="sortOptions" aria-label="排序方式" />
          </div>
        </div>
      </div>
    </UiCard>

    <!-- Master-Detail Triage Grid -->
    <div class="grid grid-cols-1 gap-4 lg:grid-cols-12 lg:items-start">
      <!-- Left Issue Queue -->
      <UiCard class="flex flex-col overflow-hidden lg:sticky lg:top-[72px] lg:col-span-5 lg:max-h-[calc(100vh-88px)] xl:col-span-4">
        <div class="flex shrink-0 items-center justify-between gap-2 border-b border-border px-4 py-3">
          <div class="flex items-center gap-2">
            <UiCheckbox v-if="canWrite" :model-value="allChecked" aria-label="全选异常" @update:model-value="toggleAllChecks" />
            <span class="text-xs font-semibold text-foreground">异常列表（{{ totalIssues }}）</span>
          </div>
          <div v-if="canWrite && checkedIds.length > 0" class="flex items-center gap-1.5">
            <UiButton size="xs" :loading="bulkWorking" @click="applyBulkStatus('fixed')">
              批量修复 ({{ checkedIds.length }})
            </UiButton>
            <UiButton variant="outline" size="xs" :loading="bulkWorking" @click="openIgnoreModal('bulk')">
              忽略
            </UiButton>
            <UiButton
              v-if="statusFilter === 'fixed' || statusFilter === 'ignored' || statusFilter === ''"
              variant="outline"
              size="xs"
              :loading="bulkWorking"
              @click="applyBulkStatus('open')"
            >
              重开
            </UiButton>
          </div>
        </div>

        <div class="relative flex min-h-0 flex-1 flex-col">
          <UiLoadingOverlay :show="loadingList" />

          <div v-if="issues.length === 0 && !loadingList" class="py-16 text-center text-xs text-muted-foreground">
            暂无异常聚合记录
          </div>
          <div v-else class="max-h-[60vh] min-h-0 flex-1 divide-y divide-border/70 overflow-y-auto overscroll-contain lg:max-h-none">
            <div
              v-for="item in issues"
              :key="item.id"
              class="flex cursor-pointer items-start gap-2.5 border-l-[3px] px-4 py-3 transition-colors hover:bg-muted/40"
              :class="selectedId === item.id ? 'border-l-primary bg-primary/[0.06] dark:bg-primary/10' : 'border-l-transparent'"
              @click="selectIssue(item.id)"
            >
              <UiCheckbox
                v-if="canWrite"
                :model-value="checkedIds.includes(item.id)"
                class="mt-0.5"
                @click.stop
                @update:model-value="toggleCheck(item.id)"
              />
              <div class="min-w-0 flex-1">
                <div class="flex items-center justify-between gap-2">
                  <div class="flex min-w-0 items-center gap-1.5">
                    <UiBadge :variant="statusMeta(item.status).variant">{{ statusMeta(item.status).text }}</UiBadge>
                    <UiBadge variant="muted" class="max-w-[120px] truncate font-mono">{{ item.serviceName }}</UiBadge>
                  </div>
                  <span class="shrink-0 text-xs font-bold tabular-nums text-primary">
                    {{ item.totalOccurrences }} 次
                  </span>
                </div>
                <div class="mt-1.5 line-clamp-2 text-xs font-semibold text-foreground">{{ item.title }}</div>
                <div class="mt-1 flex items-center justify-between gap-2 text-[11px] text-muted-foreground">
                  <span class="truncate font-mono">{{ item.culprit }}</span>
                  <span class="shrink-0">{{ formatRelativeTime(item.lastSeenAt) }}</span>
                </div>
                <div v-if="formatSnoozeHint(item)" class="mt-1 inline-flex items-center gap-1 text-[10px] text-amber-600 dark:text-amber-400">
                  <Clock class="h-3 w-3" />
                  <span>{{ formatSnoozeHint(item) }}</span>
                </div>
              </div>
            </div>
          </div>
        </div>

        <UiPagination
          v-if="totalIssues > pageSize"
          :page="page"
          :total="totalIssues"
          :page-size="pageSize"
          :loading="loadingList"
          compact
          class="shrink-0 border-t border-border px-3 py-2"
          @change="page = $event; loadIssues(false)"
        />
      </UiCard>

      <!-- Right Issue Detail Workbench -->
      <UiCard class="relative p-5 lg:col-span-7 xl:col-span-8">
        <UiLoadingOverlay :show="loadingDetail" class="rounded-xl" />

        <div v-if="!detail" class="flex min-h-[420px] items-center justify-center text-xs text-muted-foreground">
          从左侧选择一条异常查看堆栈、频次趋势与团队排查时间线
        </div>

        <div v-else class="space-y-4">
          <!-- Issue Summary & Actions -->
          <div class="space-y-3 border-b border-border pb-4">
            <div class="flex flex-wrap items-center gap-1.5">
              <UiBadge :variant="statusMeta(detail.issue.status).variant">{{ statusMeta(detail.issue.status).text }}</UiBadge>
              <UiBadge variant="muted" class="font-mono">#{{ detail.issue.stackHash.slice(0, 10) }}</UiBadge>
              <UiBadge variant="blue" class="font-mono">
                {{ detail.issue.serviceName }} · {{ detail.issue.environment }}
              </UiBadge>
            </div>

            <div>
              <h2 class="text-base font-bold leading-snug text-foreground">{{ detail.issue.title }}</h2>
              <p class="mt-1 font-mono text-xs text-muted-foreground">定位：{{ detail.issue.culprit }}</p>
            </div>

            <!-- Active Snooze Callout -->
            <div
              v-if="formatSnoozeHint(detail.issue)"
              class="flex items-center gap-2 rounded-lg border border-amber-500/30 bg-amber-500/[0.07] px-3 py-2 text-xs text-amber-800 dark:text-amber-300"
            >
              <Clock class="h-3.5 w-3.5 shrink-0" />
              <span>当前处于定时忽略状态：<strong>{{ formatSnoozeHint(detail.issue) }}</strong>，到期后若再次出现将自动重新开启。</span>
            </div>

            <div class="grid grid-cols-2 gap-2.5 rounded-lg border border-border bg-muted/30 p-3 text-xs sm:grid-cols-4">
              <div>
                <div class="text-[11px] text-muted-foreground">首次发现</div>
                <div class="mt-0.5 font-medium text-foreground" :title="formatDateTime(detail.issue.firstSeenAt)">
                  {{ formatRelativeTime(detail.issue.firstSeenAt) }}
                </div>
              </div>
              <div>
                <div class="text-[11px] text-muted-foreground">最近出现</div>
                <div class="mt-0.5 font-medium text-foreground" :title="formatDateTime(detail.issue.lastSeenAt)">
                  {{ formatRelativeTime(detail.issue.lastSeenAt) }}
                </div>
              </div>
              <div>
                <div class="text-[11px] text-muted-foreground">累计触发</div>
                <div class="mt-0.5 font-bold tabular-nums text-foreground">{{ detail.issue.totalOccurrences }} 次</div>
              </div>
              <div>
                <div class="text-[11px] text-muted-foreground">影响用户</div>
                <div class="mt-0.5 font-bold tabular-nums text-foreground">{{ detail.issue.affectedUsers }} 人</div>
              </div>
            </div>

            <!-- Per-Issue Frequency Mini Bar Chart -->
            <div class="rounded-lg border border-border bg-muted/20 px-3 py-2.5">
              <div class="mb-2 flex flex-wrap items-center justify-between gap-2 text-[11px]">
                <span class="inline-flex items-center gap-1.5 font-medium text-muted-foreground">
                  <BarChart3 class="h-3.5 w-3.5 text-primary" />
                  单异常触发频次分布
                  <span class="font-mono text-foreground">（近 {{ issueHistHours === 24 ? '24h' : '7d' }} 共 {{ issueHistBars.sum }} 次）</span>
                </span>
                <UiSegmented
                  :model-value="issueHistHours"
                  :options="histRangeOptions"
                  size="xs"
                  class="shrink-0"
                  @update:model-value="issueHistHours = Number($event) as 24 | 168"
                />
              </div>
              <div class="relative flex h-12 items-end gap-[3px]">
                <UiLoadingOverlay :show="issueHistLoading" class="bg-card/55" />
                <div
                  v-for="bar in issueHistBars.bars"
                  :key="bar.startMs"
                  class="group relative flex h-full flex-1 items-end"
                  :title="`${bar.label}：${bar.count} 次`"
                >
                  <div
                    class="w-full rounded-t-[2px] transition-all"
                    :class="bar.count > 0 ? 'bg-rose-500/80 group-hover:bg-rose-500' : 'bg-border/80 dark:bg-zinc-700'"
                    :style="{ height: `${bar.pct}%` }"
                  />
                </div>
              </div>
            </div>

            <div class="flex flex-wrap items-center justify-between gap-2">
              <div v-if="canWrite" class="flex flex-wrap items-center gap-2">
                <UiButton v-if="detail.issue.status !== 'fixed'" size="sm" :loading="statusUpdating" @click="changeStatus('fixed')">
                  <CheckCircle2 v-if="!statusUpdating" class="h-3.5 w-3.5" /> 标记已修复
                </UiButton>
                <UiButton v-if="detail.issue.status !== 'ignored'" variant="outline" size="sm" :disabled="statusUpdating" @click="openIgnoreModal('single')">
                  <EyeOff class="h-3.5 w-3.5" /> 忽略 / 暂缓
                </UiButton>
                <UiButton
                  v-if="detail.issue.status === 'fixed' || detail.issue.status === 'ignored'"
                  variant="outline"
                  size="sm"
                  :disabled="statusUpdating"
                  @click="changeStatus('open')"
                >
                  <RotateCcw class="h-3.5 w-3.5" /> 重新打开
                </UiButton>
              </div>
              <div class="flex flex-wrap items-center gap-1.5">
                <UiButton variant="outline" size="sm" @click="copyAiDiagnosticPrompt">
                  <Sparkles class="h-3.5 w-3.5 text-primary" /> 复制给 AI 排查
                </UiButton>
                <UiButton variant="outline" size="sm" @click="copyShareLink">
                  <Link2 class="h-3.5 w-3.5" /> 分享深链
                </UiButton>
              </div>
            </div>
          </div>

          <!-- Detail Tabs -->
          <div class="space-y-4">
            <UiTabs
              :model-value="detailTab"
              :options="detailTabOptions"
              class="flex-wrap"
              @update:model-value="detailTab = $event as 'stack' | 'trace' | 'samples' | 'activity'"
            >
              <template #icon="{ value }">
                <MessageSquare v-if="value === 'activity'" class="h-3.5 w-3.5" />
              </template>
            </UiTabs>

            <div v-if="detailTab === 'stack'" class="space-y-4">
              <div v-if="detail.sampleEvent" class="space-y-4">
                <div>
                  <div class="mb-2 flex items-center justify-between text-xs font-semibold text-foreground">
                    <span>结构化调用堆栈</span>
                  </div>
                  <StackFramesList v-if="detail.sampleEvent.stackFrames?.length" :frames="detail.sampleEvent.stackFrames" />
                  <pre
                    v-else-if="detail.sampleEvent.stackTrace"
                    class="overflow-x-auto rounded-lg bg-terminal p-3 font-mono text-xs text-slate-200"
                  >{{ detail.sampleEvent.stackTrace }}</pre>
                  <div v-else class="rounded-lg border border-dashed border-border py-8 text-center text-xs text-muted-foreground">
                    当前样本未包含调用堆栈信息
                  </div>
                </div>

                <div v-if="detail.sampleEvent.http">
                  <div class="mb-2 text-xs font-semibold text-foreground">HTTP 请求上下文</div>
                  <div class="divide-y divide-border overflow-hidden rounded-lg border border-border text-xs">
                    <div class="flex flex-wrap items-center gap-2 bg-muted/30 px-3.5 py-2.5">
                      <UiBadge variant="blue" class="font-mono">{{ detail.sampleEvent.http.method || 'GET' }}</UiBadge>
                      <span class="break-all font-mono text-foreground">{{ detail.sampleEvent.http.url }}</span>
                      <UiBadge v-if="detail.sampleEvent.http.statusCode" :variant="httpStatusVariant(detail.sampleEvent.http.statusCode)" class="font-mono">
                        HTTP {{ detail.sampleEvent.http.statusCode }}
                      </UiBadge>
                    </div>
                    <div v-if="detail.sampleEvent.http.clientIp" class="grid grid-cols-12 gap-2 px-3.5 py-2">
                      <span class="col-span-4 font-mono text-muted-foreground sm:col-span-3">Client IP</span>
                      <span class="col-span-8 break-all font-mono text-foreground sm:col-span-9">{{ detail.sampleEvent.http.clientIp }}</span>
                    </div>
                    <div v-if="detail.sampleEvent.http.userAgent" class="grid grid-cols-12 gap-2 px-3.5 py-2">
                      <span class="col-span-4 font-mono text-muted-foreground sm:col-span-3">User-Agent</span>
                      <span class="col-span-8 break-all font-mono text-foreground sm:col-span-9">{{ detail.sampleEvent.http.userAgent }}</span>
                    </div>
                    <div
                      v-for="(val, key) in (detail.sampleEvent.http.headers || {})"
                      :key="key"
                      class="grid grid-cols-12 gap-2 px-3.5 py-2"
                    >
                      <span class="col-span-4 font-mono text-muted-foreground sm:col-span-3">{{ key }}</span>
                      <span class="col-span-8 break-all font-mono text-foreground sm:col-span-9">{{ val }}</span>
                    </div>
                    <div v-if="detail.sampleEvent.http.requestBody" class="px-3.5 py-2.5">
                      <div class="mb-1 font-mono text-[11px] text-muted-foreground">Request Body</div>
                      <pre class="max-h-40 overflow-auto rounded bg-muted/40 p-2 font-mono text-[11px] text-foreground">{{ detail.sampleEvent.http.requestBody }}</pre>
                    </div>
                  </div>
                </div>

                <!-- Tags, User & Extended Properties -->
                <div v-if="sampleTagEntries.length > 0 || detail.sampleEvent.userId || detail.sampleEvent.userEmail || samplePropJson" class="space-y-3">
                  <div v-if="detail.sampleEvent.userId || detail.sampleEvent.userEmail || sampleTagEntries.length > 0">
                    <div class="mb-2 text-xs font-semibold text-foreground">用户与标签上下文</div>
                    <div class="flex flex-wrap gap-1.5">
                      <UiBadge v-if="detail.sampleEvent.userId" variant="cyan" class="font-mono">
                        user={{ detail.sampleEvent.userId }}
                      </UiBadge>
                      <UiBadge v-if="detail.sampleEvent.userEmail" variant="muted" class="font-mono">
                        email={{ detail.sampleEvent.userEmail }}
                      </UiBadge>
                      <UiBadge v-for="[k, v] in sampleTagEntries" :key="k" variant="muted" class="font-mono">
                        {{ k }}={{ v }}
                      </UiBadge>
                    </div>
                  </div>
                  <div v-if="samplePropJson">
                    <div class="mb-1.5 text-xs font-semibold text-foreground">扩展属性（Properties）</div>
                    <pre class="max-h-56 overflow-auto rounded-lg border border-border bg-muted/35 p-3 font-mono text-[11px] text-foreground">{{ samplePropJson }}</pre>
                  </div>
                </div>
              </div>
              <div v-else class="py-12 text-center text-xs text-muted-foreground">
                暂无关联的样本事件（可能已被日志保留策略自动清理）
              </div>
            </div>

            <div v-else-if="detailTab === 'trace'" class="space-y-4">
              <div v-if="detail.sampleEvent?.breadcrumbs?.length">
                <div class="mb-2.5 text-xs font-semibold text-foreground">用户与系统行为轨迹（Breadcrumbs）</div>
                <div class="space-y-2 border-l-2 border-border pl-4">
                  <div v-for="(crumb, idx) in detail.sampleEvent.breadcrumbs" :key="idx" class="relative text-xs">
                    <span
                      class="absolute -left-[21px] top-1.5 h-2.5 w-2.5 rounded-full ring-2 ring-card"
                      :class="crumb.level === 'error' ? 'bg-rose-500' : crumb.level === 'warning' ? 'bg-amber-500' : 'bg-primary'"
                    />
                    <div class="flex flex-wrap items-center gap-1.5">
                      <span class="font-mono text-[11px] text-muted-foreground">{{ formatTimestamp(crumb.timestamp) }}</span>
                      <UiBadge variant="muted" class="font-mono">{{ crumb.category }}</UiBadge>
                      <span class="text-foreground">{{ crumb.message }}</span>
                    </div>
                    <div v-if="crumb.data && Object.keys(crumb.data).length > 0" class="mt-1 flex flex-wrap gap-1">
                      <span
                        v-for="(dv, dk) in crumb.data"
                        :key="dk"
                        class="rounded bg-muted px-1.5 py-0.5 font-mono text-[10px] text-muted-foreground"
                      >
                        {{ dk }}={{ dv }}
                      </span>
                    </div>
                  </div>
                </div>
              </div>

              <div v-if="detail.traceEvents?.length">
                <div class="mb-2.5 flex items-center justify-between gap-2">
                  <span class="inline-flex items-center gap-1.5 text-xs font-semibold text-foreground">
                    <GitBranch class="h-3.5 w-3.5 text-primary" />
                    分布式 Trace 耗时瀑布（{{ detail.sampleEvent?.traceId }}）
                  </span>
                  <button
                    v-if="detail.sampleEvent?.traceId"
                    type="button"
                    class="text-xs font-medium text-primary hover:underline"
                    @click="emit('jump-trace', detail.sampleEvent.traceId!)"
                  >
                    在原始日志中查看完整链路 →
                  </button>
                </div>
                <div class="space-y-2">
                  <div v-for="ev in detail.traceEvents" :key="ev.id" class="rounded-lg border border-border p-3">
                    <div class="mb-1.5 flex items-center justify-between gap-2 text-xs">
                      <div class="flex min-w-0 items-center gap-2">
                        <span class="font-mono text-[11px] text-muted-foreground">{{ formatTimestamp(ev.timestamp) }}</span>
                        <UiBadge variant="muted" class="font-mono">{{ ev.serviceName }}</UiBadge>
                        <span class="truncate text-foreground">{{ ev.message }}</span>
                      </div>
                      <span class="shrink-0 font-mono font-semibold tabular-nums text-foreground">
                        {{ Math.round(ev.durationMs || 0) }}ms
                      </span>
                    </div>
                    <div class="h-1.5 w-full overflow-hidden rounded-full bg-muted">
                      <div
                        class="h-full rounded-full"
                        :class="ev.level === 'error' || ev.level === 'fatal' ? 'bg-rose-500' : 'bg-primary'"
                        :style="{ width: ev.durationMs > 0 ? `${Math.max(4, Math.round((ev.durationMs / traceMaxDuration) * 100))}%` : '0%' }"
                      />
                    </div>
                  </div>
                </div>
              </div>

              <div
                v-if="!detail.sampleEvent?.breadcrumbs?.length && !detail.traceEvents?.length"
                class="py-12 text-center text-xs text-muted-foreground"
              >
                当前样本未上报面包屑或 TraceId
              </div>
            </div>

            <div v-else-if="detailTab === 'samples'">
              <div v-if="detail.recentEvents.length === 0" class="py-12 text-center text-xs text-muted-foreground">
                暂无近期触发样本
              </div>
              <div v-else class="divide-y divide-border rounded-lg border border-border">
                <div
                  v-for="item in detail.recentEvents"
                  :key="item.id"
                  class="flex cursor-pointer items-center justify-between gap-3 px-3.5 py-2.5 transition-colors hover:bg-muted/40"
                  @click="openSampleSheet(item)"
                >
                  <div class="min-w-0 flex-1">
                    <div class="flex flex-wrap items-center gap-2 font-mono text-[11px] text-muted-foreground">
                      <span>{{ formatTimestamp(item.timestamp) }}</span>
                      <span v-if="item.userId">用户: {{ item.userId }}</span>
                    </div>
                    <div class="mt-0.5 truncate text-xs text-foreground">{{ item.message }}</div>
                  </div>
                  <button
                    v-if="item.traceId"
                    type="button"
                    class="shrink-0 rounded border border-violet-500/25 bg-violet-500/10 px-2 py-0.5 font-mono text-[11px] text-violet-600 hover:bg-violet-500/20 dark:text-violet-400"
                    @click.stop="emit('jump-trace', item.traceId)"
                  >
                    {{ item.traceId.slice(0, 12) }}
                  </button>
                </div>
              </div>
            </div>

            <!-- Team Collaboration Comments & Activity Timeline -->
            <div v-else class="space-y-4">
              <div v-if="!detail.activities || detail.activities.length === 0" class="rounded-lg border border-dashed border-border py-10 text-center text-xs text-muted-foreground">
                暂无排查笔记或操作记录。团队成员可在此记录根因、关联 PR 链接，或由 IDE AI 通过 MCP <code class="rounded bg-muted px-1 font-mono">add_issue_comment</code> 自动回写结论。
              </div>
              <div v-else class="space-y-2.5">
                <div
                  v-for="act in detail.activities"
                  :key="act.id"
                  class="rounded-lg border p-3 text-xs"
                  :class="
                    act.activityType === 'ai_note'
                      ? 'border-violet-500/30 bg-violet-500/[0.06]'
                      : act.activityType === 'comment'
                        ? 'border-border bg-card'
                        : 'border-border/70 bg-muted/30'
                  "
                >
                  <div class="mb-1.5 flex items-center justify-between gap-2">
                    <div class="flex flex-wrap items-center gap-1.5">
                      <Bot v-if="act.activityType === 'ai_note'" class="h-3.5 w-3.5 text-violet-600 dark:text-violet-400" />
                      <span class="font-semibold text-foreground">{{ act.actorName }}</span>
                      <UiBadge v-if="act.activityType === 'ai_note'" variant="violet">AI / MCP 诊断</UiBadge>
                      <UiBadge v-else-if="act.activityType === 'comment'" variant="blue">排查笔记</UiBadge>
                      <UiBadge v-else-if="act.activityType === 'snooze_expired'" variant="amber">忽略到期</UiBadge>
                      <UiBadge v-else variant="muted">状态流转</UiBadge>
                      <span class="font-mono text-[11px] text-muted-foreground" :title="formatDateTime(act.createdAt)">
                        {{ formatRelativeTime(act.createdAt) }}
                      </span>
                    </div>
                    <UiButton
                      v-if="canDeleteActivity(act)"
                      variant="ghost"
                      size="icon-sm"
                      title="删除笔记"
                      :loading="deletingActivityIds.has(act.id)"
                      @click="deleteActivity(act)"
                    >
                      <Trash2 v-if="!deletingActivityIds.has(act.id)" class="h-3.5 w-3.5 text-muted-foreground hover:text-destructive" />
                    </UiButton>
                  </div>
                  <div class="whitespace-pre-wrap break-words leading-relaxed text-foreground">{{ act.content }}</div>
                </div>
              </div>

              <!-- Comment Composer -->
              <div v-if="canWrite" class="space-y-2 rounded-lg border border-border bg-muted/20 p-3">
                <textarea
                  v-model="commentDraft"
                  rows="3"
                  placeholder="记录根因分析、排查结论、临时止损方案或修复 PR / Commit 链接…（Ctrl + Enter 提交）"
                  class="w-full resize-y rounded-md border border-input bg-card px-3 py-2 text-xs text-foreground placeholder:text-muted-foreground focus:outline-none focus:ring-2 focus:ring-ring/40"
                  @keydown.ctrl.enter.prevent="submitComment"
                  @keydown.meta.enter.prevent="submitComment"
                />
                <div class="flex items-center justify-between gap-2">
                  <span class="text-[11px] text-muted-foreground">
                    提示：IDE 中的 AI Agent 也可调用 MCP <code class="rounded bg-muted px-1 font-mono">add_issue_comment</code> 自动写入此处
                  </span>
                  <UiButton size="xs" :loading="commentSubmitting" :disabled="!commentDraft.trim()" @click="submitComment">
                    <Send v-if="!commentSubmitting" class="h-3 w-3" />
                    添加排查笔记
                  </UiButton>
                </div>
              </div>
            </div>
          </div>
        </div>
      </UiCard>
    </div>

    <LogEventDetailSheet
      v-model:open="sampleDrawerOpen"
      :event="activeSampleEvent"
      @filter-trace="emit('jump-trace', $event)"
      @filter-field="handleSampleFieldFilter"
      @select-event="activeSampleEvent = $event"
    />

    <!-- Conditional Ignore (Snooze) Dialog -->
    <UiDialog
      v-model:open="ignoreModalOpen"
      :title="ignoreModalMode === 'single' ? '忽略 / 暂缓异常' : `批量忽略 ${checkedIds.length} 项异常`"
      description="选择忽略方式，避免临时外部抖动持续刷屏。"
      max-width="max-w-md"
    >
      <div class="space-y-2">
        <button
          type="button"
          class="flex w-full items-start gap-2.5 rounded-lg border p-3 text-left text-xs transition-colors"
          :class="ignoreStrategy === '24h' ? 'border-primary bg-primary/[0.06]' : 'border-border hover:bg-muted/40'"
          @click="ignoreStrategy = '24h'"
        >
          <Clock class="mt-0.5 h-4 w-4 shrink-0 text-primary" />
          <div>
            <div class="font-semibold text-foreground">忽略 24 小时（推荐 · 定时恢复）</div>
            <div class="mt-0.5 text-[11px] text-muted-foreground">24 小时内静默，到期后若仍收到新异常将自动重新开启并记录时间线。</div>
          </div>
        </button>

        <button
          type="button"
          class="flex w-full items-start gap-2.5 rounded-lg border p-3 text-left text-xs transition-colors"
          :class="ignoreStrategy === 'forever' ? 'border-primary bg-primary/[0.06]' : 'border-border hover:bg-muted/40'"
          @click="ignoreStrategy = 'forever'"
        >
          <EyeOff class="mt-0.5 h-4 w-4 shrink-0 text-muted-foreground" />
          <div>
            <div class="font-semibold text-foreground">永久忽略</div>
            <div class="mt-0.5 text-[11px] text-muted-foreground">保持忽略状态直到团队成员手动重新打开。</div>
          </div>
        </button>
      </div>
      <template #footer>
        <UiButton variant="outline" size="sm" :disabled="statusUpdating || bulkWorking" @click="ignoreModalOpen = false">取消</UiButton>
        <UiButton size="sm" :loading="statusUpdating || bulkWorking" @click="confirmIgnore">确认忽略</UiButton>
      </template>
    </UiDialog>
  </div>
</template>
