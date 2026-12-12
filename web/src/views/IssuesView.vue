<script setup lang="ts">
import { computed, onMounted, ref, shallowRef, watch } from 'vue';
import { TabsContent, TabsList, TabsRoot, TabsTrigger } from 'reka-ui';
import { toast } from 'vue-sonner';
import {
  CheckCircle2,
  ChevronLeft,
  ChevronRight,
  EyeOff,
  GitBranch,
  Link2,
  Loader2,
  RotateCcw,
  Search
} from 'lucide-vue-next';
import {
  api,
  formatDateTime,
  formatRelativeTime,
  formatTimestamp,
  isUnauthorizedError,
  type IssueDetailResponse,
  type IssueStack,
  type IssueStatus,
  type LogEvent
} from '@/api';
import { copyTextToClipboard } from '@/lib/utils';
import UiCard from '@/components/ui/UiCard.vue';
import UiButton from '@/components/ui/UiButton.vue';
import UiBadge from '@/components/ui/UiBadge.vue';
import UiInput from '@/components/ui/UiInput.vue';
import UiSelect from '@/components/ui/UiSelect.vue';
import UiSegmented from '@/components/ui/UiSegmented.vue';
import UiCheckbox from '@/components/ui/UiCheckbox.vue';
import LogEventDetailSheet from '@/components/LogEventDetailSheet.vue';

const props = defineProps<{
  projectId: string;
  initialIssueId?: string;
  refreshTrigger: number;
  canWrite: boolean;
}>();

const emit = defineEmits<{
  (e: 'jump-trace', traceId: string): void;
  (e: 'issue-selected', issueId: string): void;
}>();

const statusFilter = ref<string>('');
const sortBy = ref<string>('last_seen');
const search = ref('');
const page = ref(1);
const pageSize = 25;
const totalIssues = ref(0);
const loadingList = ref(false);
const loadingDetail = ref(false);
const statusUpdating = ref(false);
const bulkWorking = ref(false);
const detailTab = ref<'stack' | 'trace' | 'samples'>('stack');
const sampleDrawerOpen = ref(false);
const activeSampleEvent = shallowRef<LogEvent | null>(null);

const issues = shallowRef<IssueStack[]>([]);
const checkedIds = ref<string[]>([]);
const selectedId = ref<string>('');
const detail = ref<IssueDetailResponse | null>(null);
let listSeq = 0;
let detailSeq = 0;
let initialIssueApplied = false;

const statusOptions = [
  { label: '全部', value: '' },
  { label: '待处理', value: 'open' },
  { label: '已回归', value: 'regressed' },
  { label: '已修复', value: 'fixed' },
  { label: '已忽略', value: 'ignored' }
];

const sortOptions = [
  { label: '最近发生优先', value: 'last_seen' },
  { label: '累计频次优先', value: 'occurrences' },
  { label: '首次发现优先', value: 'first_seen' }
];

const totalPages = computed(() => Math.max(1, Math.ceil(totalIssues.value / pageSize)));
const allChecked = computed(
  () => issues.value.length > 0 && checkedIds.value.length === issues.value.length
);

const traceMaxDuration = computed(() => {
  const list = detail.value?.traceEvents ?? [];
  return Math.max(...list.map((e) => e.durationMs || 1), 10);
});

async function loadIssues(resetPage = false) {
  if (resetPage) page.value = 1;
  const seq = ++listSeq;
  loadingList.value = true;
  checkedIds.value = [];
  try {
    let res = await api.getIssues({
      projectId: props.projectId || undefined,
      status: statusFilter.value || undefined,
      search: search.value.trim() || undefined,
      sortBy: sortBy.value,
      page: page.value,
      pageSize
    });
    if (seq !== listSeq) return;

    // Clamp stale page after bulk updates or deletions shrink total pages
    if (res.items.length === 0 && res.totalCount > 0 && page.value > 1) {
      page.value = Math.max(1, Math.ceil(res.totalCount / pageSize));
      res = await api.getIssues({
        projectId: props.projectId || undefined,
        status: statusFilter.value || undefined,
        search: search.value.trim() || undefined,
        sortBy: sortBy.value,
        page: page.value,
        pageSize
      });
      if (seq !== listSeq) return;
    }

    issues.value = res.items;
    totalIssues.value = res.totalCount;

    if (props.initialIssueId && !initialIssueApplied) {
      initialIssueApplied = true;
      const ok = await selectIssue(props.initialIssueId, true);
      if (!ok && seq === listSeq) {
        if (res.items.length > 0) await selectIssue(res.items[0].id);
        else {
          selectedId.value = '';
          detail.value = null;
        }
      }
    } else if (selectedId.value && res.items.some((x) => x.id === selectedId.value)) {
      await selectIssue(selectedId.value);
    } else if (res.items.length > 0) {
      await selectIssue(res.items[0].id);
    } else {
      selectedId.value = '';
      detail.value = null;
    }
  } catch (err) {
    if (seq !== listSeq) return;
    if (!isUnauthorizedError(err)) {
      toast.error(`加载异常列表失败: ${err instanceof Error ? err.message : String(err)}`);
    }
  } finally {
    if (seq === listSeq) loadingList.value = false;
  }
}

async function selectIssue(id: string, silentIfMissing = false): Promise<boolean> {
  const seq = ++detailSeq;
  selectedId.value = id;
  emit('issue-selected', id);
  loadingDetail.value = true;
  try {
    const res = await api.getIssueDetail(id, props.projectId || undefined);
    if (seq !== detailSeq) return false;
    detail.value = res;
    return true;
  } catch (err) {
    if (seq !== detailSeq) return false;
    if (!isUnauthorizedError(err) && !silentIfMissing) {
      toast.error(`加载异常详情失败: ${err instanceof Error ? err.message : String(err)}`);
    }
    return false;
  } finally {
    if (seq === detailSeq) loadingDetail.value = false;
  }
}

const sampleTagEntries = computed(() => Object.entries(detail.value?.sampleEvent?.tags ?? {}));
const samplePropJson = computed(() => {
  const propsObj = detail.value?.sampleEvent?.properties;
  if (!propsObj || Object.keys(propsObj).length === 0) return '';
  return JSON.stringify(propsObj, null, 2);
});

function httpStatusVariant(code?: number): 'rose' | 'amber' | 'emerald' {
  if (!code || code >= 500) return 'rose';
  if (code >= 400) return 'amber';
  return 'emerald';
}

function openSampleSheet(ev: LogEvent) {
  activeSampleEvent.value = ev;
  sampleDrawerOpen.value = true;
}

async function changeStatus(status: IssueStatus) {
  if (!detail.value || statusUpdating.value) return;
  statusUpdating.value = true;
  try {
    const fixedVer = status === 'fixed' ? detail.value.issue.lastRelease : undefined;
    const updated = await api.updateIssueStatus(detail.value.issue.id, status, fixedVer, props.projectId || undefined);
    detail.value = { ...detail.value, issue: updated };
    toast.success(status === 'fixed' ? '已标为已修复（若新版本复现将自动标为已回归）' : '状态已更新');
    if (statusFilter.value && updated.status !== statusFilter.value) {
      await loadIssues(false);
    } else {
      issues.value = issues.value.map((i) => (i.id === updated.id ? updated : i));
    }
  } catch (err) {
    if (!isUnauthorizedError(err)) {
      toast.error(err instanceof Error ? err.message : '更新状态失败');
    }
  } finally {
    statusUpdating.value = false;
  }
}

function toggleCheck(id: string) {
  if (checkedIds.value.includes(id)) checkedIds.value = checkedIds.value.filter((x) => x !== id);
  else checkedIds.value = [...checkedIds.value, id];
}

function toggleAllChecks() {
  checkedIds.value = allChecked.value ? [] : issues.value.map((x) => x.id);
}

async function applyBulkStatus(status: IssueStatus) {
  if (checkedIds.value.length === 0 || bulkWorking.value) return;
  bulkWorking.value = true;
  try {
    const res = await api.bulkUpdateIssues(checkedIds.value, status, undefined, props.projectId || undefined);
    toast.success(`已批量更新 ${res.updated} 项异常状态`);
    await loadIssues(false);
  } catch (err) {
    if (!isUnauthorizedError(err)) {
      toast.error(err instanceof Error ? err.message : '批量操作失败');
    }
  } finally {
    bulkWorking.value = false;
  }
}

async function copyShareLink() {
  const ok = await copyTextToClipboard(window.location.href);
  if (ok) toast.success('当前异常深链已复制');
  else toast.error('当前浏览器环境不支持自动复制');
}

function statusMeta(s: string): { text: string; variant: 'violet' | 'emerald' | 'muted' | 'rose' } {
  switch (s) {
    case 'regressed': return { text: '已回归', variant: 'violet' };
    case 'fixed': return { text: '已修复', variant: 'emerald' };
    case 'ignored': return { text: '已忽略', variant: 'muted' };
    default: return { text: '待处理', variant: 'rose' };
  }
}

watch(() => [props.projectId, props.refreshTrigger, statusFilter.value, sortBy.value], () => loadIssues(true));
watch(() => props.initialIssueId, (id) => {
  if (id && id !== selectedId.value) {
    initialIssueApplied = true;
    selectIssue(id);
  }
});
onMounted(() => loadIssues(false));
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
          <div class="flex w-full items-center gap-1.5 sm:w-auto">
            <UiInput
              v-model="search"
              placeholder="搜索异常标题、类型或定位函数…"
              clearable
              class="w-full sm:w-[260px]"
              @enter="loadIssues(true)"
              @clear="loadIssues(true)"
            >
              <template #prefix><Search class="h-3.5 w-3.5" /></template>
            </UiInput>
            <UiButton variant="outline" size="sm" :disabled="loadingList" @click="loadIssues(true)">搜索</UiButton>
          </div>
          <div class="w-[150px]">
            <UiSelect v-model="sortBy" :options="sortOptions" aria-label="排序方式" />
          </div>
        </div>
      </div>
    </UiCard>

    <!-- Master-Detail Triage Grid -->
    <div class="grid grid-cols-1 gap-4 lg:grid-cols-12">
      <!-- Left Issue Queue -->
      <UiCard class="flex flex-col overflow-hidden lg:col-span-5 xl:col-span-4">
        <div class="flex items-center justify-between gap-2 border-b border-border px-4 py-3">
          <div class="flex items-center gap-2">
            <UiCheckbox v-if="canWrite" :model-value="allChecked" aria-label="全选异常" @update:model-value="toggleAllChecks" />
            <span class="text-xs font-semibold text-foreground">异常列表（{{ totalIssues }}）</span>
          </div>
          <div v-if="canWrite && checkedIds.length > 0" class="flex items-center gap-1.5">
            <UiButton size="xs" :loading="bulkWorking" @click="applyBulkStatus('fixed')">
              批量修复 ({{ checkedIds.length }})
            </UiButton>
            <UiButton variant="outline" size="xs" :loading="bulkWorking" @click="applyBulkStatus('ignored')">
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

        <div class="relative flex-1">
          <div v-if="loadingList" class="absolute inset-0 z-10 flex items-center justify-center bg-card/60 backdrop-blur-[1px]">
            <Loader2 class="h-5 w-5 animate-spin text-primary" />
          </div>

          <div v-if="issues.length === 0 && !loadingList" class="py-16 text-center text-xs text-muted-foreground">
            暂无异常聚合记录
          </div>
          <div v-else class="max-h-[68vh] divide-y divide-border/70 overflow-y-auto">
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
                  <span class="shrink-0 font-mono text-xs font-bold tabular-nums text-primary">
                    {{ item.totalOccurrences }} 次
                  </span>
                </div>
                <div class="mt-1.5 line-clamp-2 text-xs font-semibold text-foreground">{{ item.title }}</div>
                <div class="mt-1 flex items-center justify-between gap-2 text-[11px] text-muted-foreground">
                  <span class="truncate font-mono">{{ item.culprit }}</span>
                  <span class="shrink-0">{{ formatRelativeTime(item.lastSeenAt) }}</span>
                </div>
              </div>
            </div>
          </div>
        </div>

        <div v-if="totalIssues > pageSize" class="flex items-center justify-center gap-2 border-t border-border px-3 py-2 text-xs text-muted-foreground">
          <UiButton variant="outline" size="icon-sm" aria-label="上一页" :disabled="loadingList || page <= 1" @click="page--; loadIssues(false)">
            <ChevronLeft class="h-3.5 w-3.5" />
          </UiButton>
          <span class="font-mono tabular-nums">{{ page }} / {{ totalPages }}</span>
          <UiButton variant="outline" size="icon-sm" aria-label="下一页" :disabled="loadingList || page >= totalPages" @click="page++; loadIssues(false)">
            <ChevronRight class="h-3.5 w-3.5" />
          </UiButton>
        </div>
      </UiCard>

      <!-- Right Issue Detail Workbench -->
      <UiCard class="relative p-5 lg:col-span-7 xl:col-span-8">
        <div v-if="loadingDetail" class="absolute inset-0 z-10 flex items-center justify-center rounded-xl bg-card/60 backdrop-blur-[1px]">
          <Loader2 class="h-5 w-5 animate-spin text-primary" />
        </div>

        <div v-if="!detail" class="flex min-h-[420px] items-center justify-center text-xs text-muted-foreground">
          从左侧选择一条异常查看堆栈、SourceMap 源码与 Trace 瀑布图
        </div>

        <div v-else class="space-y-4">
          <!-- Issue Summary & Actions -->
          <div class="space-y-3 border-b border-border pb-4">
            <div class="flex flex-wrap items-center gap-1.5">
              <UiBadge :variant="statusMeta(detail.issue.status).variant">{{ statusMeta(detail.issue.status).text }}</UiBadge>
              <UiBadge variant="muted" class="font-mono">#{{ detail.issue.stackHash.slice(0, 10) }}</UiBadge>
              <UiBadge variant="blue" class="font-mono">
                {{ detail.issue.serviceName }} · {{ detail.issue.environment }} · v{{ detail.issue.lastRelease }}
              </UiBadge>
            </div>

            <div>
              <h2 class="text-base font-bold leading-snug text-foreground">{{ detail.issue.title }}</h2>
              <p class="mt-1 font-mono text-xs text-muted-foreground">定位：{{ detail.issue.culprit }}</p>
            </div>

            <div class="grid grid-cols-2 gap-2.5 rounded-lg border border-border bg-muted/30 p-3 text-xs sm:grid-cols-4">
              <div>
                <div class="text-[11px] text-muted-foreground">首次发现</div>
                <div class="mt-0.5 font-medium text-foreground" :title="formatDateTime(detail.issue.firstSeenAt)">
                  {{ formatRelativeTime(detail.issue.firstSeenAt) }}
                </div>
                <div class="font-mono text-[10px] text-muted-foreground">v{{ detail.issue.firstRelease }}</div>
              </div>
              <div>
                <div class="text-[11px] text-muted-foreground">最近出现</div>
                <div class="mt-0.5 font-medium text-foreground" :title="formatDateTime(detail.issue.lastSeenAt)">
                  {{ formatRelativeTime(detail.issue.lastSeenAt) }}
                </div>
                <div v-if="detail.issue.fixedInRelease" class="font-mono text-[10px] text-emerald-600 dark:text-emerald-400">
                  已修于 v{{ detail.issue.fixedInRelease }}
                </div>
              </div>
              <div>
                <div class="text-[11px] text-muted-foreground">累计触发</div>
                <div class="mt-0.5 font-mono font-bold tabular-nums text-foreground">{{ detail.issue.totalOccurrences }} 次</div>
              </div>
              <div>
                <div class="text-[11px] text-muted-foreground">影响用户</div>
                <div class="mt-0.5 font-mono font-bold tabular-nums text-foreground">{{ detail.issue.affectedUsers }} 人</div>
              </div>
            </div>

            <div class="flex flex-wrap items-center justify-between gap-2">
              <div v-if="canWrite" class="flex flex-wrap items-center gap-2">
                <UiButton v-if="detail.issue.status !== 'fixed'" size="sm" :loading="statusUpdating" @click="changeStatus('fixed')">
                  <CheckCircle2 v-if="!statusUpdating" class="h-3.5 w-3.5" /> 标记已修复
                </UiButton>
                <UiButton v-if="detail.issue.status !== 'ignored'" variant="outline" size="sm" :disabled="statusUpdating" @click="changeStatus('ignored')">
                  <EyeOff class="h-3.5 w-3.5" /> 忽略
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
              <UiButton variant="outline" size="sm" @click="copyShareLink">
                <Link2 class="h-3.5 w-3.5" /> 分享深链
              </UiButton>
            </div>
          </div>

          <!-- Detail Tabs -->
          <TabsRoot v-model="detailTab">
            <TabsList class="mb-4 inline-flex items-center rounded-lg border border-border bg-muted/70 p-0.5">
              <TabsTrigger
                value="stack"
                class="rounded-md px-3 py-1.5 text-xs font-medium text-muted-foreground transition-all data-[state=active]:bg-card data-[state=active]:text-foreground data-[state=active]:shadow-2xs"
              >
                调用堆栈与 HTTP 上下文
              </TabsTrigger>
              <TabsTrigger
                value="trace"
                class="rounded-md px-3 py-1.5 text-xs font-medium text-muted-foreground transition-all data-[state=active]:bg-card data-[state=active]:text-foreground data-[state=active]:shadow-2xs"
              >
                行为轨迹 & Trace 瀑布 ({{ (detail.sampleEvent?.breadcrumbs?.length ?? 0) + (detail.traceEvents?.length ?? 0) }})
              </TabsTrigger>
              <TabsTrigger
                value="samples"
                class="rounded-md px-3 py-1.5 text-xs font-medium text-muted-foreground transition-all data-[state=active]:bg-card data-[state=active]:text-foreground data-[state=active]:shadow-2xs"
              >
                近期样本 ({{ detail.recentEvents.length }})
              </TabsTrigger>
            </TabsList>

            <TabsContent value="stack" class="space-y-4 outline-none">
              <div v-if="detail.sampleEvent" class="space-y-4">
                <div>
                  <div class="mb-2 flex items-center justify-between text-xs font-semibold text-foreground">
                    <span>结构化调用堆栈</span>
                    <UiBadge variant="emerald">已自动 PII 脱敏</UiBadge>
                  </div>
                  <div
                    v-if="detail.sampleEvent.stackFrames?.length"
                    class="divide-y divide-border overflow-hidden rounded-lg border border-border font-mono text-xs"
                  >
                    <div
                      v-for="(frame, idx) in detail.sampleEvent.stackFrames"
                      :key="idx"
                      class="space-y-2 px-3.5 py-2.5"
                      :class="frame.inApp ? 'bg-primary/[0.04] dark:bg-primary/10' : ''"
                    >
                      <div class="flex flex-wrap items-center justify-between gap-2">
                        <div class="flex min-w-0 items-center gap-1.5">
                          <UiBadge v-if="frame.inApp" variant="blue">业务代码</UiBadge>
                          <UiBadge v-if="frame.originalFileName" variant="emerald">SourceMap 已还原</UiBadge>
                          <span class="truncate font-semibold text-foreground">{{ frame.function }}</span>
                        </div>
                        <span v-if="frame.originalFileName || frame.fileName" class="text-[11px] text-muted-foreground">
                          {{ frame.originalFileName || frame.fileName }}<template v-if="frame.originalLineNumber || frame.lineNumber">:{{ frame.originalLineNumber || frame.lineNumber }}</template>
                        </span>
                      </div>
                      <pre
                        v-if="frame.sourceContext"
                        class="overflow-x-auto rounded-md p-2.5 text-[11px] text-slate-200"
                        style="background: var(--terminal)"
                      >{{ frame.sourceContext }}</pre>
                    </div>
                  </div>
                  <pre
                    v-else-if="detail.sampleEvent.stackTrace"
                    class="overflow-x-auto rounded-lg p-3 font-mono text-xs text-slate-200"
                    style="background: var(--terminal)"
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
                      <div class="mb-1 font-mono text-[11px] text-muted-foreground">Request Body（已脱敏）</div>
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
                    <div class="mb-1.5 text-xs font-semibold text-foreground">扩展属性（Properties · 已脱敏）</div>
                    <pre class="max-h-56 overflow-auto rounded-lg border border-border bg-muted/35 p-3 font-mono text-[11px] text-foreground">{{ samplePropJson }}</pre>
                  </div>
                </div>
              </div>
              <div v-else class="py-12 text-center text-xs text-muted-foreground">
                暂无关联的样本事件（可能已被日志保留策略自动清理）
              </div>
            </TabsContent>

            <TabsContent value="trace" class="space-y-4 outline-none">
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
                        :style="{ width: `${Math.max(4, Math.round(((ev.durationMs || 5) / traceMaxDuration) * 100))}%` }"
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
            </TabsContent>

            <TabsContent value="samples" class="outline-none">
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
                      <span>v{{ item.release }}</span>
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
            </TabsContent>
          </TabsRoot>
        </div>
      </UiCard>
    </div>

    <LogEventDetailSheet
      v-model:open="sampleDrawerOpen"
      :event="activeSampleEvent"
      @filter-trace="emit('jump-trace', $event)"
    />
  </div>
</template>
