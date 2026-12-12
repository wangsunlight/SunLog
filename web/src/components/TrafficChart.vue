<script setup lang="ts">
import { onBeforeUnmount, onMounted, ref, watch } from 'vue';
import * as echarts from 'echarts/core';
import { BarChart, LineChart } from 'echarts/charts';
import { GridComponent, TooltipComponent, LegendComponent } from 'echarts/components';
import { CanvasRenderer } from 'echarts/renderers';
import type { HistogramBucket } from '@/api';
import { useTheme } from '@/composables/useTheme';

// Tree-shaken ECharts registration (~60% smaller bundle vs full echarts import)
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

function renderChart() {
  if (!container.value) return;
  if (!chart) {
    chart = echarts.init(container.value);
  }

  const isDark = theme.value === 'dark';
  const axisColor = isDark ? '#94A3B8' : '#475569';
  const gridColor = isDark ? 'rgba(148,163,184,0.10)' : 'rgba(15,23,42,0.08)';
  const tooltipBg = isDark ? '#172033' : '#FFFFFF';
  const tooltipBorder = isDark ? 'rgba(148,163,184,0.22)' : 'rgba(15,23,42,0.14)';
  const tooltipText = isDark ? '#F8FAFC' : '#0F172A';

  const infoColor = isDark ? '#38BDF8' : '#0284C7';
  const warnColor = isDark ? '#F59E0B' : '#D97706';
  const errColor = isDark ? '#F43F5E' : '#E11D48';

  const labels = props.buckets.map((b) => {
    const d = new Date(b.bucketStartUtc);
    return `${String(d.getHours()).padStart(2, '0')}:${String(d.getMinutes()).padStart(2, '0')}`;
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
          smooth: 0.32,
          symbol: 'circle',
          symbolSize: 5,
          showSymbol: false,
          lineStyle: { width: 2, color: infoColor, type: 'solid' },
          itemStyle: { color: infoColor },
          areaStyle: {
            color: new echarts.graphic.LinearGradient(0, 0, 0, 1, [
              { offset: 0, color: isDark ? 'rgba(56,189,248,0.28)' : 'rgba(2,132,199,0.20)' },
              { offset: 1, color: 'rgba(56,189,248,0.0)' }
            ])
          },
          data: normalData
        },
        {
          name: '警告 Warn',
          type: 'line',
          smooth: 0.32,
          symbol: 'diamond',
          symbolSize: 6,
          showSymbol: false,
          lineStyle: { width: 2, color: warnColor, type: 'dashed' },
          itemStyle: { color: warnColor },
          areaStyle: {
            color: new echarts.graphic.LinearGradient(0, 0, 0, 1, [
              { offset: 0, color: isDark ? 'rgba(245,158,11,0.22)' : 'rgba(217,119,6,0.16)' },
              { offset: 1, color: 'rgba(245,158,11,0.0)' }
            ])
          },
          data: warnData
        },
        {
          name: '错误 Error/Fatal',
          type: 'line',
          smooth: 0.32,
          symbol: 'rect',
          symbolSize: 6,
          showSymbol: false,
          lineStyle: { width: 2.4, color: errColor, type: 'solid' },
          itemStyle: { color: errColor },
          areaStyle: {
            color: new echarts.graphic.LinearGradient(0, 0, 0, 1, [
              { offset: 0, color: isDark ? 'rgba(244,63,94,0.34)' : 'rgba(225,29,72,0.22)' },
              { offset: 1, color: 'rgba(244,63,94,0.0)' }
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
          barMaxWidth: 18,
          itemStyle: { color: infoColor, borderRadius: [0, 0, 2, 2] },
          data: normalData
        },
        {
          name: '警告 Warn',
          type: 'bar',
          stack: 'total',
          barMaxWidth: 18,
          itemStyle: { color: warnColor },
          data: warnData
        },
        {
          name: '错误 Error/Fatal',
          type: 'bar',
          stack: 'total',
          barMaxWidth: 18,
          itemStyle: { color: errColor, borderRadius: [4, 4, 0, 0] },
          data: errorData
        }
      ];

  chart.setOption(
    {
      backgroundColor: 'transparent',
      animationDuration: 340,
      tooltip: {
        trigger: 'axis',
        backgroundColor: tooltipBg,
        borderColor: tooltipBorder,
        borderWidth: 1,
        padding: [10, 12],
        textStyle: { color: tooltipText, fontSize: 12, fontFamily: 'Fira Sans, sans-serif' },
        axisPointer: {
          type: isArea ? 'line' : 'shadow',
          lineStyle: { color: warnColor, width: 1, type: 'dashed' },
          shadowStyle: { color: isDark ? 'rgba(245,158,11,0.08)' : 'rgba(217,119,6,0.07)' }
        }
      },
      legend: {
        top: 0,
        right: 2,
        itemWidth: 10,
        itemHeight: 10,
        itemGap: 14,
        textStyle: { color: axisColor, fontSize: 11 }
      },
      grid: { left: 36, right: 24, top: 34, bottom: 24 },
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
  <div class="relative h-[268px] w-full" role="img" aria-label="日志与异常时序分布图表">
    <div ref="container" class="h-full w-full" />
    <div
      v-if="loading"
      class="absolute inset-0 flex items-center justify-center rounded-xl backdrop-blur-[2px]"
      style="background: var(--bg-glass)"
    >
      <span class="text-xs font-medium" style="color: var(--text-muted)">正在刷新遥测时序数据…</span>
    </div>
  </div>
</template>
