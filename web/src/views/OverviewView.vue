<script setup lang="ts">
import { computed, onBeforeUnmount, onMounted, ref, shallowRef, watch } from 'vue';
import {
  api,
  formatRelativeTime,
  type DashboardStats,
  type HistogramBucket,
  type IssueStack,
  type ServiceHotspotItem
} from '@/api';
import { statusMeta, toastError } from '@/lib/meta';
import { pad2 } from '@/lib/format';
import { useEnvironments } from '@/composables/useEnvironments';
import { ArrowRight, ChevronRight, FolderKanban, RefreshCw } from 'lucide-vue-next';
import TrafficChart from '@/components/TrafficChart.vue';
import SparklineSvg from '@/components/SparklineSvg.vue';
import UiCard from '@/components/ui/UiCard.vue';
import UiBadge from '@/components/ui/UiBadge.vue';
import UiButton from '@/components/ui/UiButton.vue';
import UiSegmented from '@/components/ui/UiSegmented.vue';
import UiSelect from '@/components/ui/UiSelect.vue';

const props = defineProps<{
  projectId: string;
  projectsCount?: number;
  isAdmin?: boolean;
}>();

const emit = defineEmits<{
  (e: 'open-issue', issueId: string): void;
  (e: 'jump-issues'): void;
  (e: 'jump-logs', minLevel?: string, serviceName?: string, environment?: string): void;
  (e: 'jump-projects'): void;
}>();

const stats = ref<DashboardStats | null>(null);
const buckets = shallowRef<HistogramBucket[]>([]);
const topIssues = shallowRef<IssueStack[]>([]);
const hotspots = shallowRef<ServiceHotspotItem[]>([]);
const environmentFilter = ref<string>('');
const { environments, environmentOptions, loadEnvironments } = useEnvironments(() => props.projectId, environmentFilter);
const hours = ref<number>(24);
const chartMode = ref<'bar' | 'area'>('bar');
const autoRefreshSec = ref<number>(0);
const loading = ref(false);
const lastUpdated = ref<string>('');
let timer: number | null = null;
let loadSeq = 0;

const modeSegments = [
  { label: '堆叠柱状', value: 'bar' },
  { label: '趋势面积', value: 'area' }
];

const timeSegments = [
  { label: '近 6h', value: 6 },
  { label: '近 24h', value: 24 },
  { label: '近 7d', value: 168 }
];

const refreshOptions = [
  { label: '手动刷新', value: 0 },
  { label: '每 10 秒刷新', value: 10 },
  { label: '每 30 秒刷新', value: 30 }
];

const totalSpark = computed(() => buckets.value.slice(-14).map((b) => b.totalCount));
const errorSpark = computed(() => buckets.value.slice(-14).map((b) => b.errorCount));
const warnSpark = computed(() => buckets.value.slice(-14).map((b) => b.warningCount + b.errorCount));

const serviceBreakdown = computed(() => {
  const maxErr = Math.max(...hotspots.value.map((x) => x.errorEvents), 1);
  return hotspots.value.map((x) => ({
    service: x.serviceName,
    occurrences: x.errorEvents,
    issues: x.distinctIssues,
    errorRate: x.totalEvents > 0 ? Math.round((x.errorEvents / x.totalEvents) * 1000) / 10 : 0,
    hasFatal: x.hasFatal,
    pct: Math.max(8, Math.round((x.errorEvents / maxErr) * 100))
  }));
});

function formatTrend(pct?: number | null): string | null {
  if (pct === null || pct === undefined) return null;
  const sign = pct > 0 ? '+' : '';
  return `环比 ${sign}${pct.toFixed(1)}%`;
}

function bucketForHours(h: number) {
  if (h <= 6) return 15;
  if (h <= 24) return 60;
  return 360;
}

async function loadData() {
  const seq = ++loadSeq;
  loading.value = true;
  try {
    const pid = props.projectId || undefined;
    const env = environmentFilter.value || undefined;
    const [d, h, svc, iss] = await Promise.all([
      api.getDashboard(pid, hours.value, env),
      api.getHistogram(pid, hours.value, bucketForHours(hours.value), env),
      api.getServiceHotspots(pid, hours.value, env, 20),
      api.getIssues({ projectId: pid, environment: env, activeOnly: true, sortBy: 'occurrences', pageSize: 10 })
    ]);
    if (seq !== loadSeq) return;
    stats.value = d;
    buckets.value = h;
    hotspots.value = svc;
    topIssues.value = iss.items;
    const now = new Date();
    lastUpdated.value = `${pad2(now.getHours())}:${pad2(now.getMinutes())}`;
  } catch (err) {
    if (seq !== loadSeq) return;
    toastError(err, String(err), '加载仪表盘失败');
  } finally {
    if (seq === loadSeq) loading.value = false;
  }
}

function resetAutoRefresh() {
  if (timer) {
    window.clearInterval(timer);
    timer = null;
  }
  if (autoRefreshSec.value > 0) {
    timer = window.setInterval(() => {
      if (document.visibilityState === 'visible' && !loading.value) {
        loadData();
      }
    }, autoRefreshSec.value * 1000);
  }
}

watch(
  () => props.projectId,
  async () => {
    const resetEnv = await loadEnvironments();
    if (!resetEnv) await loadData();
  }
);
watch(() => [hours.value, environmentFilter.value], loadData);
watch(autoRefreshSec, resetAutoRefresh);

onMounted(() => {
  loadEnvironments();
  loadData();
});

onBeforeUnmount(() => {
  if (timer) window.clearInterval(timer);
});
</script>

<template>
  <div class="space-y-4">
    <!-- Row 1: KPI Metrics -->
    <div class="grid grid-cols-1 gap-4 sm:grid-cols-2 xl:grid-cols-4">
      <UiCard
        role="button"
        tabindex="0"
        class="cursor-pointer p-4 transition-colors hover:border-primary/40 focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-ring/40"
        @click="emit('jump-logs', undefined, undefined, environmentFilter || undefined)"
        @keydown.enter.prevent="emit('jump-logs', undefined, undefined, environmentFilter || undefined)"
        @keydown.space.prevent="emit('jump-logs', undefined, undefined, environmentFilter || undefined)"
      >
        <div class="flex flex-wrap items-center justify-between gap-1 text-xs text-muted-foreground">
          <span>周期事件总量</span>
          <UiBadge v-if="formatTrend(stats?.totalEventsChangePercent)" variant="blue">
            {{ formatTrend(stats?.totalEventsChangePercent) }}
          </UiBadge>
          <UiBadge v-else variant="blue">全部日志</UiBadge>
        </div>
        <div class="mt-3 flex items-end justify-between gap-2">
          <div class="min-w-0">
            <div class="text-2xl font-bold tracking-tight tabular-nums text-foreground">
              {{ (stats?.totalEvents24h ?? 0).toLocaleString() }}
            </div>
            <div class="mt-1 truncate text-xs text-muted-foreground">
              {{ (stats?.totalIngestedSinceBoot ?? 0) > 0 ? `累计摄取 ${(stats?.totalIngestedSinceBoot ?? 0).toLocaleString()} 条` : '查看日志明细' }}
            </div>
          </div>
          <div class="w-20 shrink-0 2xl:w-24">
            <SparklineSvg :values="totalSpark" stroke-color="#2563eb" />
          </div>
        </div>
      </UiCard>

      <UiCard
        role="button"
        tabindex="0"
        class="cursor-pointer p-4 transition-colors hover:border-rose-500/40 focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-ring/40"
        @click="emit('jump-logs', 'error', undefined, environmentFilter || undefined)"
        @keydown.enter.prevent="emit('jump-logs', 'error', undefined, environmentFilter || undefined)"
        @keydown.space.prevent="emit('jump-logs', 'error', undefined, environmentFilter || undefined)"
      >
        <div class="flex flex-wrap items-center justify-between gap-1 text-xs text-muted-foreground">
          <span class="truncate">错误与异常率</span>
          <div class="flex shrink-0 items-center gap-1">
            <UiBadge v-if="formatTrend(stats?.errorEventsChangePercent)" :variant="(stats?.errorEventsChangePercent ?? 0) > 0 ? 'rose' : 'emerald'">
              {{ formatTrend(stats?.errorEventsChangePercent) }}
            </UiBadge>
            <UiBadge :variant="(stats?.errorRatePercent ?? 0) >= 10 ? 'rose' : 'amber'">
              {{ (stats?.errorRatePercent ?? 0).toFixed(2) }}%
            </UiBadge>
          </div>
        </div>
        <div class="mt-3 flex items-end justify-between gap-2">
          <div class="min-w-0">
            <div class="text-2xl font-bold tracking-tight tabular-nums text-rose-500">
              {{ (stats?.errorEvents24h ?? 0).toLocaleString() }}
            </div>
            <div class="mt-1 inline-flex items-center gap-1 whitespace-nowrap text-xs text-muted-foreground">
              查看错误日志 <ArrowRight class="h-3 w-3 shrink-0" />
            </div>
          </div>
          <div class="w-20 shrink-0 2xl:w-24">
            <SparklineSvg :values="errorSpark" stroke-color="#ef4444" />
          </div>
        </div>
      </UiCard>

      <UiCard
        role="button"
        tabindex="0"
        class="cursor-pointer p-4 transition-colors hover:border-amber-500/40 focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-ring/40"
        @click="emit('jump-issues')"
        @keydown.enter.prevent="emit('jump-issues')"
        @keydown.space.prevent="emit('jump-issues')"
      >
        <div class="flex flex-wrap items-center justify-between gap-1 text-xs text-muted-foreground">
          <span class="truncate">待处理聚合异常</span>
          <UiBadge :variant="(stats?.openIssuesCount ?? 0) > 0 ? 'amber' : 'emerald'" class="shrink-0">
            {{ (stats?.openIssuesCount ?? 0) > 0 ? '待处理' : '已清零' }}
          </UiBadge>
        </div>
        <div class="mt-3 flex items-end justify-between gap-2">
          <div class="min-w-0">
            <div class="text-2xl font-bold tracking-tight tabular-nums text-amber-500">
              {{ (stats?.openIssuesCount ?? 0).toLocaleString() }}
            </div>
            <div class="mt-1 inline-flex items-center gap-1 whitespace-nowrap text-xs text-muted-foreground">
              进入异常聚合 <ArrowRight class="h-3 w-3 shrink-0" />
            </div>
          </div>
          <div class="w-20 shrink-0 2xl:w-24">
            <SparklineSvg :values="warnSpark" stroke-color="#f59e0b" />
          </div>
        </div>
      </UiCard>

      <UiCard class="p-4">
        <div class="flex items-center justify-between text-xs text-muted-foreground">
          <span>受影响独立用户</span>
          <UiBadge variant="cyan">{{ stats?.totalProjects ?? 0 }} 个项目</UiBadge>
        </div>
        <div class="mt-3 flex items-end justify-between gap-3">
          <div>
            <div class="text-2xl font-bold tracking-tight tabular-nums text-foreground">
              {{ (stats?.affectedUsers24h ?? 0).toLocaleString() }}
            </div>
            <div class="mt-1 text-xs text-muted-foreground">
              {{ !projectId && (stats?.totalIngestedSinceBoot ?? 0) > 0 ? `实时队列积压 ${stats?.queuedInPipeline ?? 0} 条` : `近 ${hours}h 独立用户去重` }}
            </div>
          </div>
        </div>
      </UiCard>
    </div>

    <!-- Row 2: Telemetry Chart + Service Hotspots -->
    <div class="grid grid-cols-1 gap-4 xl:grid-cols-12">
      <UiCard class="p-5 xl:col-span-8">
        <div class="mb-4 flex flex-wrap items-center justify-between gap-3">
          <div class="flex items-center gap-2">
            <h3 class="text-sm font-semibold text-foreground">全栈遥测时序分布</h3>
            <span v-if="lastUpdated" class="text-[11px] tabular-nums text-muted-foreground">
              更新于 {{ lastUpdated }}
            </span>
          </div>
          <div class="flex flex-wrap items-center gap-2">
            <div v-if="environments.length > 0" class="w-[116px]">
              <UiSelect v-model="environmentFilter" :options="environmentOptions" size="sm" aria-label="环境筛选" />
            </div>
            <UiSegmented
              :model-value="chartMode"
              :options="modeSegments"
              size="xs"
              @update:model-value="chartMode = $event as 'bar' | 'area'"
            />
            <UiSegmented
              :model-value="hours"
              :options="timeSegments"
              size="xs"
              @update:model-value="hours = Number($event)"
            />
            <div class="w-[116px]">
              <UiSelect v-model="autoRefreshSec" :options="refreshOptions" size="sm" aria-label="自动刷新频率" />
            </div>
            <UiButton variant="outline" size="icon-sm" :loading="loading" aria-label="立即刷新" @click="loadData">
              <RefreshCw v-if="!loading" class="h-3.5 w-3.5" />
            </UiButton>
          </div>
        </div>
        <TrafficChart :buckets="buckets" :mode="chartMode" :loading="loading" />
      </UiCard>

      <UiCard class="flex flex-col p-5 xl:col-span-4">
        <div class="mb-4 flex shrink-0 items-center justify-between gap-2">
          <div class="flex items-center gap-2">
            <h3 class="text-sm font-semibold text-foreground">服务异常热点分布</h3>
            <span v-if="serviceBreakdown.length > 0" class="text-[11px] tabular-nums text-muted-foreground">
              共 {{ serviceBreakdown.length }} 个
            </span>
          </div>
          <span class="text-[11px] tabular-nums text-muted-foreground">近 {{ hours > 24 ? `${Math.round(hours / 24)}d` : `${hours}h` }}</span>
        </div>
        <div
          v-if="serviceBreakdown.length === 0"
          class="flex flex-1 items-center justify-center py-12 text-xs text-muted-foreground"
        >
          当前时间窗暂无服务报错热点
        </div>
        <div v-else class="relative min-h-0 flex-1">
          <div class="max-h-[280px] space-y-2.5 overflow-y-auto overscroll-contain pr-1.5 xl:absolute xl:inset-0 xl:max-h-none">
            <button
              v-for="svc in serviceBreakdown"
              :key="svc.service"
              type="button"
              class="block w-full space-y-1.5 rounded-lg p-1.5 text-left transition-colors hover:bg-muted/50"
              :title="`查看 ${svc.service} 错误日志`"
              @click="emit('jump-logs', 'error', svc.service, environmentFilter || undefined)"
            >
              <div class="flex items-center justify-between text-xs">
                <span class="font-mono font-semibold text-foreground">{{ svc.service }}</span>
                <span class="tabular-nums text-muted-foreground">
                  {{ svc.issues }} 类 · <strong class="text-rose-500">{{ svc.occurrences }}</strong> 次 ({{ svc.errorRate }}%)
                </span>
              </div>
              <div class="h-1.5 w-full overflow-hidden rounded-full bg-muted">
                <div
                  class="h-full rounded-full transition-all duration-300"
                  :class="svc.hasFatal ? 'bg-rose-500' : 'bg-primary'"
                  :style="{ width: `${svc.pct}%` }"
                />
              </div>
            </button>
          </div>
        </div>
      </UiCard>
    </div>

    <!-- Row 3: Top Issues Table -->
    <UiCard class="overflow-hidden">
      <div class="flex items-center justify-between border-b border-border px-5 py-3.5">
        <h3 class="text-sm font-semibold text-foreground">高频聚合异常（Top Issues）</h3>
        <span class="text-xs tabular-nums text-muted-foreground">共 {{ topIssues.length }} 项</span>
      </div>

      <div v-if="topIssues.length === 0" class="flex flex-col items-center justify-center gap-3 py-14 text-center">
        <p class="text-xs text-muted-foreground">
          {{ props.projectsCount === 0 && props.isAdmin
            ? '尚未创建项目，先创建首个项目获取 API Key 后，接入 SDK / OTLP / CLEF 即可在此查看聚合异常'
            : '当前暂无聚合异常数据，接入 .NET / 浏览器 SDK 或 OTLP 后异常会自动归组展示' }}
        </p>
        <UiButton variant="outline" size="sm" @click="emit('jump-projects')">
          <FolderKanban class="h-3.5 w-3.5" />
          {{ props.projectsCount === 0 && props.isAdmin ? '创建首个项目' : '查看项目与 API Key' }}
        </UiButton>
      </div>

      <div v-else class="overflow-x-auto">
        <table class="w-full min-w-[780px] border-collapse text-left text-xs">
          <thead>
            <tr class="border-b border-border bg-muted/40 text-[11px] font-medium text-muted-foreground">
              <th class="w-[88px] px-4 py-2.5">状态</th>
              <th class="w-[150px] px-3 py-2.5">服务</th>
              <th class="px-3 py-2.5">异常标题与定位</th>
              <th class="w-[88px] px-3 py-2.5 text-right">触发次数</th>
              <th class="w-[84px] px-3 py-2.5 text-right">影响用户</th>
              <th class="w-[100px] px-3 py-2.5 text-right">最近出现</th>
              <th class="w-10 px-2 py-2.5" />
            </tr>
          </thead>
          <tbody class="divide-y divide-border/70">
            <tr
              v-for="item in topIssues"
              :key="item.id"
              class="cursor-pointer transition-colors hover:bg-muted/40"
              @click="emit('open-issue', item.id)"
            >
              <td class="px-4 py-3">
                <UiBadge :variant="statusMeta(item.status).variant">{{ statusMeta(item.status).text }}</UiBadge>
              </td>
              <td class="px-3 py-3">
                <UiBadge variant="muted" class="max-w-[136px] truncate font-mono">{{ item.serviceName }}</UiBadge>
              </td>
              <td class="max-w-[360px] px-3 py-3">
                <div class="truncate font-medium text-foreground" :title="item.title">{{ item.title }}</div>
                <div class="mt-0.5 truncate font-mono text-[11px] text-muted-foreground" :title="item.culprit">
                  {{ item.culprit }}
                </div>
              </td>
              <td class="px-3 py-3 text-right font-semibold tabular-nums text-foreground">
                {{ item.totalOccurrences }}
              </td>
              <td class="px-3 py-3 text-right tabular-nums text-muted-foreground">
                {{ item.affectedUsers }}
              </td>
              <td class="px-3 py-3 text-right text-muted-foreground">
                {{ formatRelativeTime(item.lastSeenAt) }}
              </td>
              <td class="px-2 py-3 text-center text-muted-foreground">
                <ChevronRight class="inline h-4 w-4" />
              </td>
            </tr>
          </tbody>
        </table>
      </div>
    </UiCard>
  </div>
</template>
