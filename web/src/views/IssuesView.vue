<script setup lang="ts">
import { computed, onBeforeUnmount, onMounted, ref, shallowRef, watch } from 'vue';
import {
  CheckCircle2,
  EyeOff,
  RotateCcw,
  Search,
  GitBranch,
  Globe,
  Footprints,
  Layers,
  ShieldCheck,
  Loader2,
  Check,
  Clock,
  Users,
  Link2,
  ChevronLeft,
  ChevronRight
} from 'lucide-vue-next';
import {
  api,
  formatRelativeTime,
  formatTimestamp,
  type IssueDetailResponse,
  type IssueStack,
  type IssueStatus
} from '@/api';
import { useToast } from '@/composables/useToast';

const props = defineProps<{
  projectId: string;
  initialIssueId?: string;
  refreshTrigger: number;
}>();

const emit = defineEmits<{
  (e: 'jump-trace', traceId: string): void;
  (e: 'issue-selected', issueId: string): void;
}>();

const toast = useToast();
const statusFilter = ref<string>('');
const sortBy = ref<string>('last_seen');
const search = ref('');
const page = ref(1);
const pageSize = 25;
const totalIssues = ref(0);
const loadingList = ref(false);
const loadingDetail = ref(false);
const bulkWorking = ref(false);
const detailTab = ref<'stack' | 'trace' | 'samples'>('stack');
const copiedShare = ref(false);

const issues = shallowRef<IssueStack[]>([]);
const checkedIds = ref<string[]>([]);
const selectedId = ref<string>('');
const detail = ref<IssueDetailResponse | null>(null);

const totalPages = computed(() => Math.max(1, Math.ceil(totalIssues.value / pageSize)));
const allChecked = computed(
  () => issues.value.length > 0 && checkedIds.value.length === issues.value.length
);

const statusTabs = [
  { label: '全部', value: '' },
  { label: '待处理', value: 'open' },
  { label: '已回归', value: 'regressed' },
  { label: '已修复', value: 'fixed' },
  { label: '已忽略', value: 'ignored' }
];

const traceMaxDuration = computed(() => {
  const list = detail.value?.traceEvents ?? [];
  return Math.max(...list.map((e) => e.durationMs || 1), 10);
});

async function loadIssues(resetPage = false) {
  if (resetPage) page.value = 1;
  loadingList.value = true;
  checkedIds.value = [];
  try {
    const res = await api.getIssues({
      projectId: props.projectId || undefined,
      status: statusFilter.value || undefined,
      search: search.value.trim() || undefined,
      sortBy: sortBy.value,
      page: page.value,
      pageSize
    });
    issues.value = res.items;
    totalIssues.value = res.totalCount;

    if (props.initialIssueId && res.items.some((x) => x.id === props.initialIssueId)) {
      await selectIssue(props.initialIssueId);
    } else if (selectedId.value && res.items.some((x) => x.id === selectedId.value)) {
      await selectIssue(selectedId.value);
    } else if (res.items.length > 0) {
      await selectIssue(res.items[0].id);
    } else {
      selectedId.value = '';
      detail.value = null;
    }
  } catch (err) {
    toast.error(`加载异常列表失败: ${err instanceof Error ? err.message : String(err)}`);
  } finally {
    loadingList.value = false;
  }
}

async function selectIssue(id: string) {
  selectedId.value = id;
  emit('issue-selected', id);
  loadingDetail.value = true;
  try {
    detail.value = await api.getIssueDetail(id, props.projectId || undefined);
  } catch (err) {
    toast.error(`加载异常详情失败: ${err instanceof Error ? err.message : String(err)}`);
  } finally {
    loadingDetail.value = false;
  }
}

function toggleCheck(id: string) {
  if (checkedIds.value.includes(id)) {
    checkedIds.value = checkedIds.value.filter((x) => x !== id);
  } else {
    checkedIds.value = [...checkedIds.value, id];
  }
}

function toggleAllChecks() {
  if (allChecked.value) checkedIds.value = [];
  else checkedIds.value = issues.value.map((x) => x.id);
}

async function applyBulkStatus(status: IssueStatus) {
  if (checkedIds.value.length === 0 || bulkWorking.value) return;
  bulkWorking.value = true;
  try {
    const res = await api.bulkUpdateIssues(checkedIds.value, status, undefined, props.projectId || undefined);
    toast.success(`已批量更新 ${res.updated} 项异常状态`);
    await loadIssues(false);
  } catch (err) {
    toast.error(`批量操作失败: ${err instanceof Error ? err.message : String(err)}`);
  } finally {
    bulkWorking.value = false;
  }
}

async function copyShareLink() {
  if (typeof window === 'undefined') return;
  try {
    await navigator.clipboard.writeText(window.location.href);
    copiedShare.value = true;
    toast.success('当前异常深链已复制，可直接分享给同事');
    setTimeout(() => (copiedShare.value = false), 1800);
  } catch {
    toast.error('复制链接失败');
  }
}

async function changeStatus(status: IssueStatus) {
  if (!detail.value) return;
  try {
    const fixedVer = status === 'fixed' ? detail.value.issue.lastRelease : undefined;
    const updated = await api.updateIssueStatus(detail.value.issue.id, status, fixedVer, props.projectId || undefined);
    detail.value = { ...detail.value, issue: updated };
    issues.value = issues.value.map((i) => (i.id === updated.id ? updated : i));
    toast.success(status === 'fixed' ? '已标记为已修复（若后续版本再次出现将自动标为已回归）' : '异常状态已更新');
  } catch (err) {
    toast.error(`更新状态失败: ${err instanceof Error ? err.message : String(err)}`);
  }
}

function statusMeta(s: string) {
  switch (s) {
    case 'regressed':
      return { text: '已回归', bg: 'var(--status-regressed-soft)', color: 'var(--status-regressed)', border: 'var(--status-regressed-border)' };
    case 'fixed':
      return { text: '已修复', bg: 'var(--status-live-soft)', color: 'var(--status-live)', border: 'var(--status-live-border)' };
    case 'ignored':
      return { text: '已忽略', bg: 'var(--bg-inset)', color: 'var(--text-muted)', border: 'var(--border-subtle)' };
    default:
      return { text: '待处理', bg: 'var(--status-error-soft)', color: 'var(--status-error)', border: 'var(--status-error-border)' };
  }
}

function onKeyboardNav(e: KeyboardEvent) {
  const tag = (e.target as HTMLElement | null)?.tagName;
  if (tag === 'INPUT' || tag === 'TEXTAREA' || tag === 'SELECT') return;
  if (issues.value.length === 0) return;

  const idx = issues.value.findIndex((x) => x.id === selectedId.value);
  if (e.key === 'j' && idx < issues.value.length - 1) {
    selectIssue(issues.value[idx + 1].id);
  } else if (e.key === 'k' && idx > 0) {
    selectIssue(issues.value[idx - 1].id);
  }
}

watch(() => [props.projectId, props.refreshTrigger, statusFilter.value, sortBy.value], () => loadIssues(true));
watch(page, () => loadIssues(false));
watch(
  () => props.initialIssueId,
  (id) => {
    if (id && id !== selectedId.value) selectIssue(id);
  }
);

onMounted(() => {
  loadIssues(false);
  window.addEventListener('keydown', onKeyboardNav);
});
onBeforeUnmount(() => window.removeEventListener('keydown', onKeyboardNav));
</script>

<template>
  <div class="sun-enter space-y-4">
    <!-- Filter & Triage Toolbar -->
    <div class="sun-panel flex flex-wrap items-center justify-between gap-3 p-3">
      <div class="sun-segmented inline-flex flex-wrap items-center" role="group" aria-label="异常状态筛选">
        <button
          v-for="tab in statusTabs"
          :key="tab.value"
          type="button"
          class="rounded-md px-3 py-1.5 text-xs font-medium transition"
          :style="statusFilter === tab.value ? { background: 'var(--brand-soft)', color: 'var(--brand-primary)' } : { color: 'var(--text-muted)' }"
          :aria-pressed="statusFilter === tab.value"
          @click="statusFilter = tab.value"
        >
          {{ tab.label }}
        </button>
      </div>

      <div class="flex flex-1 flex-wrap items-center justify-end gap-2">
        <div class="relative min-w-[200px] flex-1 max-w-xs">
          <Search class="pointer-events-none absolute left-3 top-1/2 h-3.5 w-3.5 -translate-y-1/2" style="color: var(--text-subtle)" aria-hidden="true" />
          <input
            v-model="search"
            type="text"
            placeholder="搜索异常标题、类型或函数名…"
            class="sun-input w-full py-1.5 pl-8 pr-3 text-xs"
            aria-label="搜索异常"
            @keydown.enter="loadIssues(true)"
          />
        </div>
        <select v-model="sortBy" class="sun-input px-2.5 py-1.5 text-xs" aria-label="排序方式">
          <option value="last_seen">最近发生优先</option>
          <option value="occurrences">累计频次优先</option>
          <option value="first_seen">首次发现优先</option>
        </select>
      </div>
    </div>

    <!-- Split Master-Detail Triage Workbench -->
    <div class="grid grid-cols-1 gap-4 lg:grid-cols-12">
      <!-- Left Triage Queue -->
      <div class="sun-panel flex flex-col overflow-hidden lg:col-span-5 xl:col-span-4">
        <div
          class="flex flex-wrap items-center justify-between gap-2 border-b px-3.5 py-2.5 text-xs"
          style="border-color: var(--border-subtle); background: var(--bg-inset)"
        >
          <label class="inline-flex cursor-pointer items-center gap-2 font-semibold" style="color: var(--text-secondary)">
            <input
              type="checkbox"
              :checked="allChecked"
              class="h-3.5 w-3.5 accent-amber-500"
              aria-label="全选当前页异常"
              @change="toggleAllChecks"
            />
            <span>分诊队列（{{ totalIssues }}）</span>
          </label>

          <div v-if="checkedIds.length > 0" class="flex items-center gap-1.5">
            <button
              type="button"
              class="rounded px-2 py-0.5 text-[11px] font-semibold"
              style="background: var(--status-live-soft); color: var(--status-live)"
              :disabled="bulkWorking"
              @click="applyBulkStatus('fixed')"
            >
              批量修复 ({{ checkedIds.length }})
            </button>
            <button
              type="button"
              class="rounded px-2 py-0.5 text-[11px] font-medium"
              style="background: var(--bg-surface); color: var(--text-muted)"
              :disabled="bulkWorking"
              @click="applyBulkStatus('ignored')"
            >
              忽略
            </button>
          </div>
          <span v-else class="hidden font-mono text-[10px] sm:inline" style="color: var(--text-subtle)">快捷键 J / K</span>
        </div>

        <div class="max-h-[68vh] divide-y overflow-y-auto" style="border-color: var(--border-subtle)">
          <div v-if="loadingList" class="p-8 text-center text-xs" style="color: var(--text-muted)">
            正在加载异常聚合队列…
          </div>
          <div v-else-if="issues.length === 0" class="p-10 text-center text-xs" style="color: var(--text-muted)">
            当前筛选条件下暂无异常记录
          </div>

          <div
            v-for="item in issues"
            :key="item.id"
            role="button"
            tabindex="0"
            class="flex w-full items-start gap-2.5 border-l-[3px] px-3.5 py-3 text-left transition"
            :style="
              selectedId === item.id
                ? { background: 'var(--brand-soft)', borderLeftColor: 'var(--brand-primary)', borderBottomColor: 'var(--border-subtle)' }
                : {
                    background: 'transparent',
                    borderLeftColor: item.level === 'fatal' ? 'var(--status-error-solid)' : 'transparent',
                    borderBottomColor: 'var(--border-subtle)'
                  }
            "
            @click="selectIssue(item.id)"
            @keydown.enter="selectIssue(item.id)"
          >
            <input
              type="checkbox"
              :checked="checkedIds.includes(item.id)"
              class="mt-1 h-3.5 w-3.5 shrink-0 accent-amber-500"
              :aria-label="`勾选异常 ${item.title}`"
              @click.stop
              @change="toggleCheck(item.id)"
            />
            <div class="min-w-0 flex-1">
              <div class="flex items-center justify-between gap-2">
                <div class="flex min-w-0 items-center gap-1.5">
                  <span
                    class="sun-badge"
                    :style="{
                      background: statusMeta(item.status).bg,
                      color: statusMeta(item.status).color,
                      borderColor: statusMeta(item.status).border
                    }"
                  >
                    {{ statusMeta(item.status).text }}
                  </span>
                  <span
                    class="sun-badge max-w-[120px] truncate font-mono"
                    style="background: var(--bg-inset); color: var(--text-secondary); border-color: var(--border-subtle)"
                  >
                    {{ item.serviceName }}
                  </span>
                </div>
                <span class="shrink-0 font-mono text-xs font-bold tabular-nums" style="color: var(--brand-primary)">
                  {{ item.totalOccurrences }} 次
                </span>
              </div>

              <p class="mt-1.5 line-clamp-2 text-xs font-semibold leading-relaxed" style="color: var(--text-primary)">
                {{ item.title }}
              </p>

              <div class="mt-1.5 flex items-center justify-between gap-2 text-[11px]" style="color: var(--text-muted)">
                <span class="truncate font-mono">{{ item.culprit }}</span>
                <span class="shrink-0">{{ formatRelativeTime(item.lastSeenAt) }}</span>
              </div>
            </div>
          </div>
        </div>

        <!-- Pagination Footer -->
        <div
          v-if="totalPages > 1"
          class="flex items-center justify-between border-t px-3.5 py-2 text-[11px]"
          style="border-color: var(--border-subtle); background: var(--bg-inset); color: var(--text-muted)"
        >
          <span class="font-mono">第 {{ page }} / {{ totalPages }} 页</span>
          <div class="flex items-center gap-1">
            <button
              type="button"
              class="sun-btn-secondary inline-flex h-7 w-7 items-center justify-center disabled:opacity-40"
              :disabled="page <= 1"
              aria-label="上一页"
              @click="page--"
            >
              <ChevronLeft class="h-3.5 w-3.5" aria-hidden="true" />
            </button>
            <button
              type="button"
              class="sun-btn-secondary inline-flex h-7 w-7 items-center justify-center disabled:opacity-40"
              :disabled="page >= totalPages"
              aria-label="下一页"
              @click="page++"
            >
              <ChevronRight class="h-3.5 w-3.5" aria-hidden="true" />
            </button>
          </div>
        </div>
      </div>

      <!-- Right Detail Inspector -->
      <div class="sun-panel overflow-hidden lg:col-span-7 xl:col-span-8">
        <div v-if="loadingDetail" class="flex h-96 items-center justify-center text-xs" style="color: var(--text-muted)">
          <Loader2 class="mr-2 h-4 w-4 animate-spin" style="color: var(--brand-primary)" aria-hidden="true" />
          正在载入堆栈与链路数据…
        </div>
        <div v-else-if="!detail" class="flex h-96 items-center justify-center p-6 text-center text-xs" style="color: var(--text-muted)">
          从左侧队列选择一项异常，查看结构化堆栈、SourceMap 还原源码与 Trace 耗时瀑布图
        </div>

        <div v-else class="max-h-[76vh] space-y-5 overflow-y-auto p-5">
          <!-- Issue Title & Lifecycle Actions -->
          <div class="space-y-3.5 border-b pb-4" style="border-color: var(--border-subtle)">
            <div class="flex flex-wrap items-center gap-2">
              <span
                class="sun-badge"
                :style="{
                  background: statusMeta(detail.issue.status).bg,
                  color: statusMeta(detail.issue.status).color,
                  borderColor: statusMeta(detail.issue.status).border
                }"
              >
                {{ statusMeta(detail.issue.status).text }}
              </span>
              <span
                class="sun-badge font-mono"
                style="background: var(--bg-inset); color: var(--text-secondary); border-color: var(--border-subtle)"
              >
                #{{ detail.issue.stackHash.slice(0, 10) }}
              </span>
              <span
                class="sun-badge font-mono"
                style="background: var(--bg-inset); color: var(--text-secondary); border-color: var(--border-subtle)"
              >
                {{ detail.issue.serviceName }} · {{ detail.issue.environment }} · v{{ detail.issue.lastRelease }}
              </span>
            </div>

            <div>
              <h2 class="text-base font-bold leading-snug" style="color: var(--text-primary)">
                {{ detail.issue.title }}
              </h2>
              <p class="mt-1 font-mono text-xs" style="color: var(--text-muted)">
                归因定位：{{ detail.issue.culprit }}
              </p>
            </div>

            <!-- Compact Telemetry Strip -->
            <div class="grid grid-cols-3 gap-2.5">
              <div class="sun-inset flex items-center gap-2 px-3 py-2 text-xs">
                <Clock class="h-3.5 w-3.5 shrink-0" style="color: var(--text-subtle)" aria-hidden="true" />
                <div class="min-w-0">
                  <div class="text-[10px]" style="color: var(--text-subtle)">最近 / 首次</div>
                  <div class="truncate font-mono text-[11px] font-medium" style="color: var(--text-primary)">
                    {{ formatRelativeTime(detail.issue.lastSeenAt) }}
                  </div>
                </div>
              </div>
              <div class="sun-inset flex items-center gap-2 px-3 py-2 text-xs">
                <Layers class="h-3.5 w-3.5 shrink-0" style="color: var(--brand-primary)" aria-hidden="true" />
                <div>
                  <div class="text-[10px]" style="color: var(--text-subtle)">累计触发</div>
                  <div class="font-mono text-[11px] font-bold tabular-nums" style="color: var(--text-primary)">
                    {{ detail.issue.totalOccurrences }} 次
                  </div>
                </div>
              </div>
              <div class="sun-inset flex items-center gap-2 px-3 py-2 text-xs">
                <Users class="h-3.5 w-3.5 shrink-0" style="color: var(--status-info)" aria-hidden="true" />
                <div>
                  <div class="text-[10px]" style="color: var(--text-subtle)">受影响用户</div>
                  <div class="font-mono text-[11px] font-bold tabular-nums" style="color: var(--text-primary)">
                    {{ detail.issue.affectedUsers }} 人
                  </div>
                </div>
              </div>
            </div>

            <!-- Lifecycle CTA Row -->
            <div class="flex flex-wrap items-center gap-2">
              <button
                v-if="detail.issue.status !== 'fixed'"
                type="button"
                class="inline-flex items-center gap-1.5 rounded-lg border px-3 py-1.5 text-xs font-semibold transition"
                style="background: var(--status-live-soft); border-color: var(--status-live-border); color: var(--status-live)"
                @click="changeStatus('fixed')"
              >
                <CheckCircle2 class="h-3.5 w-3.5" aria-hidden="true" />
                标记已修复
              </button>

              <button
                v-if="detail.issue.status !== 'ignored'"
                type="button"
                class="sun-btn-secondary inline-flex items-center gap-1.5 px-3 py-1.5 text-xs"
                @click="changeStatus('ignored')"
              >
                <EyeOff class="h-3.5 w-3.5" aria-hidden="true" />
                忽略
              </button>

              <button
                v-if="detail.issue.status === 'fixed' || detail.issue.status === 'ignored'"
                type="button"
                class="sun-btn-secondary inline-flex items-center gap-1.5 px-3 py-1.5 text-xs"
                @click="changeStatus('open')"
              >
                <RotateCcw class="h-3.5 w-3.5" aria-hidden="true" />
                重新打开
              </button>

              <button
                type="button"
                class="sun-btn-secondary ml-auto inline-flex items-center gap-1.5 px-3 py-1.5 text-xs"
                @click="copyShareLink"
              >
                <Check v-if="copiedShare" class="h-3.5 w-3.5" style="color: var(--status-live)" aria-hidden="true" />
                <Link2 v-else class="h-3.5 w-3.5" aria-hidden="true" />
                <span>{{ copiedShare ? '已复制链接' : '分享深链' }}</span>
              </button>
            </div>
          </div>

          <!-- Progressive Disclosure Sub-Tabs -->
          <div class="sun-segmented inline-flex items-center" role="tablist" aria-label="异常详情分区">
            <button
              type="button"
              role="tab"
              :aria-selected="detailTab === 'stack'"
              class="rounded-md px-3 py-1.5 text-xs font-medium transition"
              :style="detailTab === 'stack' ? { background: 'var(--bg-surface)', color: 'var(--text-primary)' } : { color: 'var(--text-muted)' }"
              @click="detailTab = 'stack'"
            >
              堆栈与 HTTP 上下文
            </button>
            <button
              type="button"
              role="tab"
              :aria-selected="detailTab === 'trace'"
              class="rounded-md px-3 py-1.5 text-xs font-medium transition"
              :style="detailTab === 'trace' ? { background: 'var(--bg-surface)', color: 'var(--text-primary)' } : { color: 'var(--text-muted)' }"
              @click="detailTab = 'trace'"
            >
              行为轨迹 & Trace 瀑布 ({{ (detail.sampleEvent?.breadcrumbs?.length ?? 0) + (detail.traceEvents?.length ?? 0) }})
            </button>
            <button
              type="button"
              role="tab"
              :aria-selected="detailTab === 'samples'"
              class="rounded-md px-3 py-1.5 text-xs font-medium transition"
              :style="detailTab === 'samples' ? { background: 'var(--bg-surface)', color: 'var(--text-primary)' } : { color: 'var(--text-muted)' }"
              @click="detailTab = 'samples'"
            >
              近期触发样本 ({{ detail.recentEvents.length }})
            </button>
          </div>

          <!-- Tab 1: Stack & HTTP -->
          <div v-if="detailTab === 'stack' && detail.sampleEvent" class="space-y-4">
            <div class="space-y-2">
              <div class="flex flex-wrap items-center justify-between gap-2 text-xs font-semibold">
                <span class="inline-flex items-center gap-1.5" style="color: var(--text-primary)">
                  <Layers class="h-3.5 w-3.5" style="color: var(--brand-primary)" aria-hidden="true" />
                  结构化调用堆栈
                </span>
                <span class="inline-flex items-center gap-1 text-[11px] font-medium" style="color: var(--status-live)">
                  <ShieldCheck class="h-3.5 w-3.5" aria-hidden="true" />
                  已通过入库前 PII 敏感脱敏
                </span>
              </div>

              <div
                v-if="detail.sampleEvent.stackFrames?.length"
                class="sun-inset divide-y overflow-hidden"
                style="border-color: var(--border-subtle)"
              >
                <div
                  v-for="(frame, idx) in detail.sampleEvent.stackFrames"
                  :key="idx"
                  class="px-3.5 py-2.5 font-mono text-[11px] space-y-2"
                  :style="{
                    background: frame.inApp ? 'var(--brand-soft)' : 'transparent',
                    color: frame.inApp ? 'var(--text-primary)' : 'var(--text-subtle)',
                    borderColor: 'var(--border-subtle)'
                  }"
                >
                  <div class="flex flex-wrap items-center justify-between gap-2">
                    <div class="flex min-w-0 items-center gap-2">
                      <span
                        v-if="frame.inApp"
                        class="sun-badge"
                        style="background: var(--bg-surface); color: var(--brand-primary); border-color: var(--brand-border)"
                      >
                        业务代码
                      </span>
                      <span
                        v-if="frame.originalFileName"
                        class="sun-badge"
                        style="background: var(--status-live-soft); color: var(--status-live); border-color: var(--status-live-border)"
                      >
                        SourceMap 已还原
                      </span>
                      <span class="truncate font-medium">{{ frame.function }}</span>
                    </div>
                    <span v-if="frame.originalFileName || frame.fileName" class="shrink-0" style="color: var(--text-muted)">
                      {{ frame.originalFileName || frame.fileName }}<template v-if="frame.originalLineNumber || frame.lineNumber">:{{ frame.originalLineNumber || frame.lineNumber }}</template>
                    </span>
                  </div>
                  <pre
                    v-if="frame.sourceContext"
                    class="overflow-x-auto rounded-lg border p-2.5 text-[11px] leading-relaxed"
                    style="background: var(--bg-surface); border-color: var(--border-subtle); color: var(--text-primary)"
                  >{{ frame.sourceContext }}</pre>
                </div>
              </div>
              <pre
                v-else-if="detail.sampleEvent.stackTrace"
                class="sun-inset overflow-x-auto p-3.5 font-mono text-[11px] leading-relaxed"
                style="color: var(--text-secondary)"
              >{{ detail.sampleEvent.stackTrace }}</pre>
            </div>

            <!-- HTTP Context -->
            <div v-if="detail.sampleEvent.http" class="space-y-2">
              <div class="inline-flex items-center gap-1.5 text-xs font-semibold" style="color: var(--text-primary)">
                <Globe class="h-3.5 w-3.5" style="color: var(--status-info)" aria-hidden="true" />
                HTTP 请求上下文
              </div>
              <div class="sun-inset space-y-2.5 p-3.5 text-xs">
                <div class="flex flex-wrap items-center gap-2 font-mono">
                  <span
                    class="sun-badge"
                    style="background: var(--status-info-soft); color: var(--status-info); border-color: var(--status-info-border)"
                  >
                    {{ detail.sampleEvent.http.method || 'GET' }}
                  </span>
                  <span class="break-all font-medium" style="color: var(--text-primary)">
                    {{ detail.sampleEvent.http.url }}
                  </span>
                  <span
                    v-if="detail.sampleEvent.http.statusCode"
                    class="sun-badge"
                    style="background: var(--status-error-soft); color: var(--status-error); border-color: var(--status-error-border)"
                  >
                    HTTP {{ detail.sampleEvent.http.statusCode }}
                  </span>
                </div>
                <div
                  v-if="detail.sampleEvent.http.headers && Object.keys(detail.sampleEvent.http.headers).length"
                  class="grid grid-cols-1 gap-1 border-t pt-2 font-mono text-[11px]"
                  style="border-color: var(--border-subtle)"
                >
                  <div v-for="(val, key) in detail.sampleEvent.http.headers" :key="key" class="flex gap-2">
                    <span class="shrink-0 font-semibold" style="color: var(--text-muted)">{{ key }}:</span>
                    <span class="break-all" style="color: var(--text-primary)">{{ val }}</span>
                  </div>
                </div>
              </div>
            </div>
          </div>

          <!-- Tab 2: Breadcrumbs & Trace Waterfall -->
          <div v-else-if="detailTab === 'trace'" class="space-y-4">
            <div v-if="detail.sampleEvent?.breadcrumbs?.length" class="space-y-2">
              <div class="inline-flex items-center gap-1.5 text-xs font-semibold" style="color: var(--text-primary)">
                <Footprints class="h-3.5 w-3.5" style="color: var(--status-live)" aria-hidden="true" />
                异常前行为面包屑（Breadcrumbs）
              </div>
              <div class="sun-inset space-y-2 p-3.5">
                <div
                  v-for="(crumb, idx) in detail.sampleEvent.breadcrumbs"
                  :key="idx"
                  class="flex flex-wrap items-center gap-2 text-xs"
                >
                  <span class="shrink-0 font-mono text-[11px] tabular-nums" style="color: var(--text-subtle)">
                    {{ formatTimestamp(crumb.timestamp) }}
                  </span>
                  <span
                    class="sun-badge font-mono"
                    style="background: var(--brand-soft); color: var(--brand-primary); border-color: var(--brand-border)"
                  >
                    {{ crumb.category }}
                  </span>
                  <span style="color: var(--text-primary)">{{ crumb.message }}</span>
                </div>
              </div>
            </div>

            <div v-if="detail.traceEvents?.length" class="space-y-2">
              <div class="flex flex-wrap items-center justify-between gap-2">
                <span class="inline-flex items-center gap-1.5 text-xs font-semibold" style="color: var(--text-primary)">
                  <GitBranch class="h-3.5 w-3.5" style="color: var(--status-regressed)" aria-hidden="true" />
                  分布式 Trace 耗时瀑布（{{ detail.sampleEvent?.traceId }}）
                </span>
                <button
                  v-if="detail.sampleEvent?.traceId"
                  type="button"
                  class="text-xs font-semibold hover:underline"
                  style="color: var(--brand-primary)"
                  @click="emit('jump-trace', detail.sampleEvent.traceId!)"
                >
                  在日志流中查看完整链路 →
                </button>
              </div>
              <div class="sun-inset space-y-2 p-3.5">
                <div
                  v-for="ev in detail.traceEvents"
                  :key="ev.id"
                  class="rounded-lg border p-2.5 space-y-1.5 text-xs"
                  :style="
                    ev.level === 'error' || ev.level === 'fatal'
                      ? { background: 'var(--status-error-soft)', borderColor: 'var(--status-error-border)' }
                      : { background: 'var(--bg-surface)', borderColor: 'var(--border-subtle)' }
                  "
                >
                  <div class="flex flex-wrap items-center justify-between gap-2">
                    <div class="flex min-w-0 items-center gap-2">
                      <span class="font-mono text-[10px]" style="color: var(--text-muted)">{{ formatTimestamp(ev.timestamp) }}</span>
                      <span
                        class="sun-badge font-mono"
                        style="background: var(--bg-inset); color: var(--text-primary); border-color: var(--border-subtle)"
                      >
                        {{ ev.serviceName }}
                      </span>
                      <span class="truncate font-medium" style="color: var(--text-primary)">{{ ev.message }}</span>
                    </div>
                    <span class="shrink-0 font-mono text-[11px] font-semibold tabular-nums" style="color: var(--text-secondary)">
                      {{ Math.round(ev.durationMs || 0) }}ms
                    </span>
                  </div>
                  <div class="h-1.5 w-full overflow-hidden rounded-full" style="background: var(--bg-inset)">
                    <div
                      class="h-full rounded-full"
                      :style="{
                        width: `${Math.max(4, Math.round(((ev.durationMs || 5) / traceMaxDuration) * 100))}%`,
                        background: ev.level === 'error' || ev.level === 'fatal' ? 'var(--status-error-solid)' : 'var(--status-info)'
                      }"
                    />
                  </div>
                </div>
              </div>
            </div>

            <div
              v-if="!detail.sampleEvent?.breadcrumbs?.length && !detail.traceEvents?.length"
              class="sun-inset p-8 text-center text-xs"
              style="color: var(--text-muted)"
            >
              当前样本未上报面包屑或关联 TraceId
            </div>
          </div>

          <!-- Tab 3: Recent Occurrences -->
          <div v-else class="space-y-2">
            <div
              v-for="ev in detail.recentEvents"
              :key="ev.id"
              class="sun-inset flex flex-wrap items-center justify-between gap-2 px-3.5 py-2.5 text-xs"
            >
              <div class="min-w-0 flex-1">
                <div class="flex items-center gap-2">
                  <span class="font-mono text-[11px] tabular-nums" style="color: var(--text-muted)">
                    {{ formatTimestamp(ev.timestamp) }}
                  </span>
                  <span v-if="ev.userId" class="font-mono text-[11px]" style="color: var(--status-info)">
                    {{ ev.userId }}
                  </span>
                  <span class="font-mono text-[11px]" style="color: var(--text-subtle)">v{{ ev.release }}</span>
                </div>
                <p class="mt-1 truncate" style="color: var(--text-primary)">{{ ev.message }}</p>
              </div>
              <button
                v-if="ev.traceId"
                type="button"
                class="sun-badge font-mono"
                style="background: var(--status-regressed-soft); color: var(--status-regressed); border-color: var(--status-regressed-border)"
                @click="emit('jump-trace', ev.traceId!)"
              >
                {{ ev.traceId.slice(0, 12) }}
              </button>
            </div>
          </div>
        </div>
      </div>
    </div>
  </div>
</template>
