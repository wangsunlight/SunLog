<script setup lang="ts">
import { computed, onBeforeUnmount, onMounted, ref, shallowRef, watch } from 'vue';
import {
  Activity,
  AlertTriangle,
  Flame,
  RefreshCw,
  Sparkles,
  Users,
  ArrowUpRight,
  Database,
  BarChart3,
  TrendingUp,
  Server
} from 'lucide-vue-next';
import { api, formatRelativeTime, type DashboardStats, type HistogramBucket, type IssueStack } from '@/api';
import TrafficChart from '@/components/TrafficChart.vue';
import SparklineSvg from '@/components/SparklineSvg.vue';
import { useToast } from '@/composables/useToast';

const props = defineProps<{
  projectId: string;
  refreshTrigger: number;
}>();

const emit = defineEmits<{
  (e: 'open-issue', issueId: string): void;
  (e: 'jump-logs', minLevel?: string): void;
  (e: 'simulate'): void;
}>();

const toast = useToast();
const hours = ref(24);
const chartMode = ref<'bar' | 'area'>('bar');
const autoRefreshSec = ref<number>(0);
const loading = ref(false);
const lastUpdated = ref('');
let pollTimer: ReturnType<typeof setInterval> | null = null;

const stats = ref<DashboardStats | null>(null);
const buckets = shallowRef<HistogramBucket[]>([]);
const topIssues = shallowRef<IssueStack[]>([]);

const timeOptions = [
  { label: '近 6h', value: 6, bucket: 15 },
  { label: '近 24h', value: 24, bucket: 60 },
  { label: '近 7d', value: 168, bucket: 360 }
];

const totalSpark = computed(() => buckets.value.slice(-14).map((b) => b.totalCount));
const errorSpark = computed(() => buckets.value.slice(-14).map((b) => b.errorCount));
const warnSpark = computed(() => buckets.value.slice(-14).map((b) => b.warningCount + b.errorCount));

const serviceBreakdown = computed(() => {
  const map = new Map<string, { service: string; occurrences: number; issues: number; hasFatal: boolean }>();
  for (const item of topIssues.value) {
    const cur = map.get(item.serviceName) ?? { service: item.serviceName, occurrences: 0, issues: 0, hasFatal: false };
    cur.occurrences += item.totalOccurrences;
    cur.issues += 1;
    if (item.level === 'fatal' || item.status === 'regressed') cur.hasFatal = true;
    map.set(item.serviceName, cur);
  }
  const list = Array.from(map.values()).sort((a, b) => b.occurrences - a.occurrences);
  const maxOcc = Math.max(...list.map((x) => x.occurrences), 1);
  return list.map((x) => ({ ...x, pct: Math.max(10, Math.round((x.occurrences / maxOcc) * 100)) }));
});

const maxIssueOccurrences = computed(() =>
  Math.max(...topIssues.value.map((i) => i.totalOccurrences), 1)
);

async function loadData() {
  loading.value = true;
  try {
    const pid = props.projectId || undefined;
    const activeOpt = timeOptions.find((o) => o.value === hours.value) ?? timeOptions[1];
    const [d, h, issues] = await Promise.all([
      api.getDashboard(pid, hours.value),
      api.getHistogram(pid, hours.value, activeOpt.bucket),
      api.getIssues({ projectId: pid, sortBy: 'occurrences', pageSize: 10 })
    ]);
    stats.value = d;
    buckets.value = h;
    topIssues.value = issues.items;
    const now = new Date();
    lastUpdated.value = `${String(now.getHours()).padStart(2, '0')}:${String(now.getMinutes()).padStart(2, '0')}:${String(now.getSeconds()).padStart(2, '0')}`;
  } catch (err) {
    toast.error(`加载总览数据失败: ${err instanceof Error ? err.message : String(err)}`);
  } finally {
    loading.value = false;
  }
}

function syncAutoRefresh() {
  if (pollTimer !== null) {
    clearInterval(pollTimer);
    pollTimer = null;
  }
  if (autoRefreshSec.value > 0) {
    pollTimer = setInterval(() => {
      if (typeof document !== 'undefined' && document.hidden) return;
      if (!loading.value) loadData();
    }, autoRefreshSec.value * 1000);
  }
}

watch(autoRefreshSec, syncAutoRefresh);
watch(() => [props.projectId, props.refreshTrigger, hours.value], loadData);
onMounted(() => {
  loadData();
  syncAutoRefresh();
});
onBeforeUnmount(() => {
  if (pollTimer !== null) clearInterval(pollTimer);
});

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
</script>

<template>
  <div class="sun-enter space-y-5">
    <!-- Row 1: 4 Bento KPI Cards with Embedded Sparklines -->
    <div class="grid grid-cols-1 gap-3.5 sm:grid-cols-2 xl:grid-cols-4">
      <!-- KPI 1 -->
      <button
        type="button"
        class="sun-panel sun-panel-interactive group flex flex-col justify-between p-4 text-left"
        @click="emit('jump-logs')"
      >
        <div class="flex items-center justify-between gap-2">
          <span class="text-xs font-medium" style="color: var(--text-muted)">周期事件吞吐</span>
          <span
            class="flex h-7 w-7 items-center justify-center rounded-lg"
            style="background: var(--status-info-soft); color: var(--status-info)"
          >
            <Activity class="h-3.5 w-3.5" aria-hidden="true" />
          </span>
        </div>
        <div class="mt-2.5 flex items-end justify-between gap-3">
          <div>
            <div class="font-mono text-2xl font-bold tracking-tight tabular-nums" style="color: var(--text-primary)">
              {{ (stats?.totalEvents24h ?? 0).toLocaleString() }}
            </div>
            <div class="mt-1 text-[11px]" style="color: var(--text-subtle)">
              启动累计 {{ (stats?.totalIngestedSinceBoot ?? 0).toLocaleString() }} 条
            </div>
          </div>
          <div class="w-24 shrink-0">
            <SparklineSvg
              :values="totalSpark"
              stroke-color="var(--status-info)"
              fill-color="var(--status-info-soft)"
            />
          </div>
        </div>
      </button>

      <!-- KPI 2 -->
      <button
        type="button"
        class="sun-panel sun-panel-interactive group flex flex-col justify-between p-4 text-left"
        @click="emit('jump-logs', 'error')"
      >
        <div class="flex items-center justify-between gap-2">
          <span class="text-xs font-medium" style="color: var(--text-muted)">错误总量与错误率</span>
          <span
            class="flex h-7 w-7 items-center justify-center rounded-lg"
            style="background: var(--status-error-soft); color: var(--status-error)"
          >
            <Flame class="h-3.5 w-3.5" aria-hidden="true" />
          </span>
        </div>
        <div class="mt-2.5 flex items-end justify-between gap-3">
          <div>
            <div class="flex items-baseline gap-2">
              <span class="font-mono text-2xl font-bold tracking-tight tabular-nums" style="color: var(--status-error)">
                {{ (stats?.errorEvents24h ?? 0).toLocaleString() }}
              </span>
              <span
                class="sun-badge font-mono tabular-nums"
                style="background: var(--status-error-soft); color: var(--status-error); border-color: var(--status-error-border)"
              >
                {{ stats?.errorRatePercent ?? 0 }}%
              </span>
            </div>
            <div class="mt-1 text-[11px]" style="color: var(--text-subtle)">点击直达错误日志流 →</div>
          </div>
          <div class="w-24 shrink-0">
            <SparklineSvg
              :values="errorSpark"
              stroke-color="var(--status-error-solid)"
              fill-color="var(--status-error-soft)"
            />
          </div>
        </div>
      </button>

      <!-- KPI 3 -->
      <div class="sun-panel flex flex-col justify-between p-4">
        <div class="flex items-center justify-between gap-2">
          <span class="text-xs font-medium" style="color: var(--text-muted)">活跃聚合异常</span>
          <span
            class="flex h-7 w-7 items-center justify-center rounded-lg"
            style="background: var(--status-warn-soft); color: var(--status-warn)"
          >
            <AlertTriangle class="h-3.5 w-3.5" aria-hidden="true" />
          </span>
        </div>
        <div class="mt-2.5 flex items-end justify-between gap-3">
          <div>
            <div class="flex items-baseline gap-2">
              <span class="font-mono text-2xl font-bold tracking-tight tabular-nums" style="color: var(--status-warn)">
                {{ stats?.openIssuesCount ?? 0 }}
              </span>
              <span
                v-if="(stats?.regressedIssuesCount ?? 0) > 0"
                class="sun-badge"
                style="background: var(--status-regressed-soft); color: var(--status-regressed); border-color: var(--status-regressed-border)"
              >
                {{ stats?.regressedIssuesCount }} 回归
              </span>
              <span
                v-else
                class="sun-badge"
                style="background: var(--status-live-soft); color: var(--status-live); border-color: var(--status-live-border)"
              >
                无回归
              </span>
            </div>
            <div class="mt-1 text-[11px]" style="color: var(--text-subtle)">堆栈指纹自动去重归并</div>
          </div>
          <div class="w-24 shrink-0">
            <SparklineSvg
              :values="warnSpark"
              stroke-color="var(--brand-primary)"
              fill-color="var(--brand-soft)"
            />
          </div>
        </div>
      </div>

      <!-- KPI 4 -->
      <div class="sun-panel flex flex-col justify-between p-4">
        <div class="flex items-center justify-between gap-2">
          <span class="text-xs font-medium" style="color: var(--text-muted)">受影响用户与引擎</span>
          <span
            class="flex h-7 w-7 items-center justify-center rounded-lg"
            style="background: var(--status-live-soft); color: var(--status-live)"
          >
            <Users class="h-3.5 w-3.5" aria-hidden="true" />
          </span>
        </div>
        <div class="mt-2.5 flex items-end justify-between gap-2">
          <div>
            <div class="font-mono text-2xl font-bold tracking-tight tabular-nums" style="color: var(--text-primary)">
              {{ (stats?.affectedUsers24h ?? 0).toLocaleString() }}
            </div>
            <div class="mt-1 text-[11px]" style="color: var(--text-subtle)">
              管理项目 {{ stats?.totalProjects ?? 1 }} 个
            </div>
          </div>
          <span
            class="sun-badge font-mono"
            style="background: var(--bg-inset); color: var(--text-secondary); border-color: var(--border-default)"
          >
            <Database class="h-3 w-3" style="color: var(--brand-primary)" aria-hidden="true" />
            {{ stats?.eventProvider ?? 'sqlite' }}
          </span>
        </div>
      </div>
    </div>

    <!-- Row 2: 12-Col Asymmetric Bento Analytics (8 cols Telemetry Chart + 4 cols Service Hotspots) -->
    <div class="grid grid-cols-1 gap-4 xl:grid-cols-12">
      <!-- Telemetry Chart -->
      <div class="sun-panel p-4 sm:p-5 xl:col-span-8">
        <div class="mb-3.5 flex flex-wrap items-center justify-between gap-3">
          <div>
            <div class="flex items-center gap-2">
              <h2 class="text-sm font-semibold" style="color: var(--text-primary)">全栈遥测时序分布</h2>
              <span v-if="lastUpdated" class="font-mono text-[11px]" style="color: var(--text-subtle)">
                更新于 {{ lastUpdated }}
              </span>
            </div>
            <p class="mt-0.5 text-xs" style="color: var(--text-muted)">
              区分常规日志、告警与致命错误，实时定位发版引发的异常尖峰
            </p>
          </div>

          <div class="flex flex-wrap items-center gap-2">
            <!-- Chart Type Switch -->
            <div class="sun-segmented inline-flex items-center" role="group" aria-label="图表模式切换">
              <button
                type="button"
                class="inline-flex items-center gap-1 rounded-md px-2 py-1 text-[11px] font-medium transition"
                :style="chartMode === 'bar' ? { background: 'var(--brand-soft)', color: 'var(--brand-primary)' } : { color: 'var(--text-muted)' }"
                :aria-pressed="chartMode === 'bar'"
                @click="chartMode = 'bar'"
              >
                <BarChart3 class="h-3.5 w-3.5" aria-hidden="true" />
                柱状
              </button>
              <button
                type="button"
                class="inline-flex items-center gap-1 rounded-md px-2 py-1 text-[11px] font-medium transition"
                :style="chartMode === 'area' ? { background: 'var(--brand-soft)', color: 'var(--brand-primary)' } : { color: 'var(--text-muted)' }"
                :aria-pressed="chartMode === 'area'"
                @click="chartMode = 'area'"
              >
                <TrendingUp class="h-3.5 w-3.5" aria-hidden="true" />
                趋势
              </button>
            </div>

            <!-- Range Segmented -->
            <div class="sun-segmented inline-flex items-center" role="group" aria-label="时间范围">
              <button
                v-for="opt in timeOptions"
                :key="opt.value"
                type="button"
                class="rounded-md px-2.5 py-1 font-mono text-[11px] font-medium transition"
                :style="hours === opt.value ? { background: 'var(--brand-soft)', color: 'var(--brand-primary)' } : { color: 'var(--text-muted)' }"
                :aria-pressed="hours === opt.value"
                @click="hours = opt.value"
              >
                {{ opt.label }}
              </button>
            </div>

            <select
              v-model.number="autoRefreshSec"
              class="sun-input h-8 px-2 font-mono text-[11px]"
              aria-label="自动刷新间隔"
              title="后台标签页自动暂停省资源"
            >
              <option :value="0">手动刷新</option>
              <option :value="10">自动 10s</option>
              <option :value="30">自动 30s</option>
            </select>

            <button
              type="button"
              class="sun-btn-secondary inline-flex h-8 w-8 items-center justify-center"
              aria-label="刷新总览数据"
              @click="loadData"
            >
              <RefreshCw class="h-3.5 w-3.5" :class="{ 'animate-spin': loading }" aria-hidden="true" />
            </button>
          </div>
        </div>

        <TrafficChart :buckets="buckets" :mode="chartMode" :loading="loading" />
      </div>

      <!-- Service Error Hotspot Breakdown -->
      <div class="sun-panel flex flex-col p-4 sm:p-5 xl:col-span-4">
        <div class="mb-3.5 flex items-center justify-between gap-2">
          <div>
            <h2 class="text-sm font-semibold" style="color: var(--text-primary)">服务异常热点分布</h2>
            <p class="mt-0.5 text-xs" style="color: var(--text-muted)">按微服务 / 前端应用归集错误占比</p>
          </div>
          <Server class="h-4 w-4 shrink-0" style="color: var(--brand-primary)" aria-hidden="true" />
        </div>

        <div
          v-if="serviceBreakdown.length === 0"
          class="sun-inset flex flex-1 flex-col items-center justify-center p-6 text-center"
        >
          <p class="text-xs font-medium" style="color: var(--text-secondary)">暂无服务报错热点</p>
          <p class="mt-1 text-[11px]" style="color: var(--text-subtle)">点击右上角「模拟生产流量」生成多服务遥测</p>
        </div>

        <div v-else class="flex-1 space-y-3">
          <div
            v-for="svc in serviceBreakdown"
            :key="svc.service"
            class="sun-inset p-3 space-y-2"
          >
            <div class="flex items-center justify-between gap-2">
              <div class="flex min-w-0 items-center gap-2">
                <span
                  class="h-2 w-2 shrink-0 rounded-full"
                  :style="{ background: svc.hasFatal ? 'var(--status-error-solid)' : 'var(--brand-primary)' }"
                />
                <span class="truncate font-mono text-xs font-semibold" style="color: var(--text-primary)">
                  {{ svc.service }}
                </span>
              </div>
              <div class="flex shrink-0 items-center gap-2 font-mono text-[11px] tabular-nums">
                <span style="color: var(--text-muted)">{{ svc.issues }} 类</span>
                <span class="font-semibold" style="color: var(--status-error)">{{ svc.occurrences }} 次</span>
              </div>
            </div>
            <div class="h-1.5 w-full overflow-hidden rounded-full" style="background: var(--bg-surface-elevated)">
              <div
                class="h-full rounded-full transition-all duration-300"
                :style="{
                  width: `${svc.pct}%`,
                  background: svc.hasFatal ? 'var(--status-error-solid)' : 'var(--brand-primary)'
                }"
              />
            </div>
          </div>
        </div>
      </div>
    </div>

    <!-- Row 3: Top Issues Bento Table -->
    <div class="sun-panel overflow-hidden">
      <div
        class="flex flex-wrap items-center justify-between gap-2 border-b px-5 py-3.5"
        style="border-color: var(--border-subtle)"
      >
        <div>
          <h2 class="text-sm font-semibold" style="color: var(--text-primary)">高频聚合异常（Top Issues）</h2>
          <p class="mt-0.5 text-xs" style="color: var(--text-muted)">
            自动折叠相同调用栈的重复报错，点击任一异常进入堆栈与 Trace 排查工作台
          </p>
        </div>
        <span class="font-mono text-xs tabular-nums" style="color: var(--text-muted)">
          共 {{ topIssues.length }} 项
        </span>
      </div>

      <div v-if="topIssues.length === 0" class="flex flex-col items-center justify-center px-6 py-14 text-center">
        <div
          class="flex h-12 w-12 items-center justify-center rounded-2xl border"
          style="background: var(--brand-soft); border-color: var(--brand-border); color: var(--brand-primary)"
        >
          <Sparkles class="h-5 w-5" aria-hidden="true" />
        </div>
        <h3 class="mt-4 text-sm font-semibold" style="color: var(--text-primary)">暂无聚合异常记录</h3>
        <p class="mt-1.5 max-w-md text-xs leading-relaxed" style="color: var(--text-muted)">
          接入 .NET / Vue SDK 即可开始实时追踪；您也可以立即生成一组包含后端支付超时、空引用、Vue 组件报错与分布式链路追踪的真实仿真数据。
        </p>
        <button
          type="button"
          class="sun-btn-primary mt-4 inline-flex items-center gap-1.5 px-4 py-2 text-xs"
          @click="emit('simulate')"
        >
          <Sparkles class="h-3.5 w-3.5" aria-hidden="true" />
          一键模拟生产流量
        </button>
      </div>

      <div v-else class="divide-y" style="border-color: var(--border-subtle)">
        <button
          v-for="issue in topIssues"
          :key="issue.id"
          type="button"
          class="group flex w-full flex-col justify-between gap-3 px-5 py-3.5 text-left transition sm:flex-row sm:items-center"
          style="border-color: var(--border-subtle)"
          @mouseenter="($event.currentTarget as HTMLElement).style.background = 'var(--bg-surface-hover)'"
          @mouseleave="($event.currentTarget as HTMLElement).style.background = 'transparent'"
          @click="emit('open-issue', issue.id)"
        >
          <div class="min-w-0 flex-1 space-y-1.5">
            <div class="flex flex-wrap items-center gap-2">
              <span
                class="sun-badge"
                :style="{
                  background: statusMeta(issue.status).bg,
                  color: statusMeta(issue.status).color,
                  borderColor: statusMeta(issue.status).border
                }"
              >
                {{ statusMeta(issue.status).text }}
              </span>
              <span
                class="sun-badge font-mono"
                style="background: var(--bg-inset); color: var(--text-secondary); border-color: var(--border-subtle)"
              >
                {{ issue.serviceName }}
              </span>
              <span class="truncate text-sm font-semibold" style="color: var(--text-primary)">
                {{ issue.title }}
              </span>
            </div>
            <div class="flex flex-wrap items-center gap-x-3 gap-y-1 text-[11px]" style="color: var(--text-muted)">
              <span class="truncate font-mono">{{ issue.culprit }}</span>
              <span class="font-mono">v{{ issue.lastRelease }}</span>
              <span>{{ formatRelativeTime(issue.lastSeenAt) }}</span>
            </div>
          </div>

          <div class="flex shrink-0 items-center gap-5">
            <div class="hidden w-24 sm:block">
              <div class="mb-1 flex justify-between font-mono text-[10px]" style="color: var(--text-subtle)">
                <span>占比</span>
                <span>{{ Math.round((issue.totalOccurrences / maxIssueOccurrences) * 100) }}%</span>
              </div>
              <div class="h-1.5 w-full overflow-hidden rounded-full" style="background: var(--bg-inset)">
                <div
                  class="h-full rounded-full"
                  :style="{
                    width: `${Math.max(12, Math.round((issue.totalOccurrences / maxIssueOccurrences) * 100))}%`,
                    background: 'var(--brand-primary)'
                  }"
                />
              </div>
            </div>

            <div class="text-right">
              <div class="font-mono text-sm font-bold tabular-nums" style="color: var(--text-primary)">
                {{ issue.totalOccurrences }}
              </div>
              <div class="text-[10px]" style="color: var(--text-subtle)">触发次数</div>
            </div>
            <div class="text-right">
              <div class="font-mono text-sm font-semibold tabular-nums" style="color: var(--text-secondary)">
                {{ issue.affectedUsers }}
              </div>
              <div class="text-[10px]" style="color: var(--text-subtle)">影响用户</div>
            </div>
            <ArrowUpRight
              class="h-4 w-4 shrink-0 transition group-hover:translate-x-0.5 group-hover:-translate-y-0.5"
              style="color: var(--text-subtle)"
              aria-hidden="true"
            />
          </div>
        </button>
      </div>
    </div>
  </div>
</template>
