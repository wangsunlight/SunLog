<script setup lang="ts">
import { computed, onBeforeUnmount, onMounted, ref, watch } from 'vue';
import * as echarts from 'echarts/core';
import { BarChart, LineChart } from 'echarts/charts';
import { GridComponent, TooltipComponent, LegendComponent } from 'echarts/components';
import { CanvasRenderer } from 'echarts/renderers';
import { Loader2 } from 'lucide-vue-next';
import type { HistogramBucket } from '@/api';
import { useTheme } from '@/composables/useTheme';

echarts.use([BarChart, LineChart, GridComponent, TooltipComponent, LegendComponent, CanvasRenderer]);

const props = withDefaults(
  defineProps<{
    buckets: HistogramBucket[];
    mode?: 'bar' | 'area';
    loading?: boolean;
  }>(),
  {
    mode: 'bar',
    loading: false
  }
);

const { theme } = useTheme();
const container = ref<HTMLDivElement | null>(null);
let chart: echarts.ECharts | null = null;
let ro: ResizeObserver | null = null;

const isEmpty = computed(() => props.buckets.length === 0 || props.buckets.every((b) => b.totalCount === 0));

function renderChart() {
  if (!container.value) return;
  if (!chart) {
    chart = echarts.init(container.value);
  }

  const isDark = theme.value === 'dark';
  const axisColor = isDark ? '#a1a1aa' : '#71717a';
  const gridColor = isDark ? 'rgba(161,161,170,0.12)' : '#f4f4f5';
  const tooltipBg = isDark ? '#111114' : '#ffffff';
  const tooltipBorder = isDark ? '#27272a' : '#e4e4e7';
  const tooltipText = isDark ? '#fafafa' : '#09090b';

  const infoColor = isDark ? '#3b82f6' : '#2563eb';
  const warnColor = '#f59e0b';
  const errColor = '#ef4444';

  const spanHours =
    props.buckets.length >= 2
      ? (new Date(props.buckets[props.buckets.length - 1].bucketStartUtc).getTime() -
          new Date(props.buckets[0].bucketStartUtc).getTime()) /
        3_600_000
      : 0;
  const includeDate = spanHours > 26;

  const labels = props.buckets.map((b) => {
    const d = new Date(b.bucketStartUtc);
    const pad = (n: number) => String(n).padStart(2, '0');
    const hhmm = `${pad(d.getHours())}:${pad(d.getMinutes())}`;
    return includeDate ? `${pad(d.getMonth() + 1)}-${pad(d.getDate())} ${hhmm}` : hhmm;
  });
  const normalData = props.buckets.map((b) => Math.max(0, b.totalCount - b.errorCount - b.warningCount));
  const warnData = props.buckets.map((b) => b.warningCount);
  const errorData = props.buckets.map((b) => b.errorCount);

  const isArea = props.mode === 'area';

  const series = isArea
    ? [
        {
          name: '常规日志',
          type: 'line',
          smooth: 0.35,
          showSymbol: false,
          lineStyle: { width: 2, color: infoColor },
          itemStyle: { color: infoColor },
          areaStyle: {
            color: new echarts.graphic.LinearGradient(0, 0, 0, 1, [
              { offset: 0, color: isDark ? 'rgba(59,130,246,0.28)' : 'rgba(37,99,235,0.16)' },
              { offset: 1, color: 'rgba(37,99,235,0.0)' }
            ])
          },
          data: normalData
        },
        {
          name: '警告 Warn',
          type: 'line',
          smooth: 0.35,
          showSymbol: false,
          lineStyle: { width: 2, color: warnColor, type: 'dashed' },
          itemStyle: { color: warnColor },
          areaStyle: {
            color: new echarts.graphic.LinearGradient(0, 0, 0, 1, [
              { offset: 0, color: isDark ? 'rgba(245,158,11,0.22)' : 'rgba(245,158,11,0.14)' },
              { offset: 1, color: 'rgba(245,158,11,0.0)' }
            ])
          },
          data: warnData
        },
        {
          name: '错误 Error/Fatal',
          type: 'line',
          smooth: 0.35,
          showSymbol: false,
          lineStyle: { width: 2.2, color: errColor },
          itemStyle: { color: errColor },
          areaStyle: {
            color: new echarts.graphic.LinearGradient(0, 0, 0, 1, [
              { offset: 0, color: isDark ? 'rgba(239,68,68,0.3)' : 'rgba(239,68,68,0.18)' },
              { offset: 1, color: 'rgba(239,68,68,0.0)' }
            ])
          },
          data: errorData
        }
      ]
    : [
        {
          name: '常规日志',
          type: 'bar',
          stack: 'total',
          barMaxWidth: 16,
          itemStyle: { color: infoColor, borderRadius: [0, 0, 2, 2] },
          data: normalData
        },
        {
          name: '警告 Warn',
          type: 'bar',
          stack: 'total',
          barMaxWidth: 16,
          itemStyle: { color: warnColor },
          data: warnData
        },
        {
          name: '错误 Error/Fatal',
          type: 'bar',
          stack: 'total',
          barMaxWidth: 16,
          itemStyle: { color: errColor, borderRadius: [3, 3, 0, 0] },
          data: errorData
        }
      ];

  chart.setOption(
    {
      backgroundColor: 'transparent',
      animationDuration: 280,
      tooltip: {
        trigger: 'axis',
        backgroundColor: tooltipBg,
        borderColor: tooltipBorder,
        borderWidth: 1,
        padding: [8, 12],
        textStyle: { color: tooltipText, fontSize: 12 },
        axisPointer: {
          type: isArea ? 'line' : 'shadow',
          lineStyle: { color: infoColor, width: 1, type: 'dashed' },
          shadowStyle: { color: isDark ? 'rgba(59,130,246,0.1)' : 'rgba(37,99,235,0.05)' }
        }
      },
      legend: {
        top: 0,
        right: 4,
        icon: 'roundRect',
        itemWidth: 10,
        itemHeight: 10,
        itemGap: 14,
        textStyle: { color: axisColor, fontSize: 12 }
      },
      grid: { left: 12, right: 18, top: 32, bottom: 20, containLabel: true },
      xAxis: {
        type: 'category',
        data: labels,
        boundaryGap: !isArea,
        axisLine: { lineStyle: { color: gridColor } },
        axisLabel: { color: axisColor, fontSize: 11, fontFamily: 'Fira Code, monospace' },
        axisTick: { show: false }
      },
      yAxis: {
        type: 'value',
        minInterval: 1,
        splitLine: { lineStyle: { color: gridColor, type: 'dashed' } },
        axisLabel: { color: axisColor, fontSize: 11, fontFamily: 'Fira Code, monospace' }
      },
      series
    },
    true
  );
}

onMounted(() => {
  renderChart();
  if (container.value) {
    ro = new ResizeObserver(() => chart?.resize());
    ro.observe(container.value);
  }
});

watch(() => [props.buckets, props.mode, theme.value], renderChart, { deep: true });

onBeforeUnmount(() => {
  ro?.disconnect();
  chart?.dispose();
  chart = null;
});
</script>

<template>
  <div class="relative">
    <div ref="container" class="h-[268px] w-full" role="img" aria-label="日志与异常时序分布图表" />
    <div
      v-if="!loading && isEmpty"
      class="pointer-events-none absolute inset-0 flex items-center justify-center text-xs text-muted-foreground"
    >
      所选时间窗口内暂无遥测事件
    </div>
    <div
      v-if="loading"
      class="absolute inset-0 flex items-center justify-center rounded-lg bg-card/65"
    >
      <Loader2 class="h-5 w-5 animate-spin text-primary" />
    </div>
  </div>
</template>
