<script setup lang="ts">
import { computed } from 'vue';

const props = withDefaults(
  defineProps<{
    values: number[];
    strokeColor: string;
    fillColor?: string;
    height?: number;
  }>(),
  {
    fillColor: 'transparent',
    height: 32
  }
);

const viewW = 120;
const viewH = 32;

const geometry = computed(() => {
  const pts = props.values.length > 1 ? props.values : [0, 0, 0, 0];
  const max = Math.max(...pts, 1);
  const min = Math.min(...pts, 0);
  const span = Math.max(max - min, 1);
  const stepX = viewW / (pts.length - 1);

  const coords = pts.map((v, idx) => {
    const x = Number((idx * stepX).toFixed(2));
    const y = Number((viewH - 4 - ((v - min) / span) * (viewH - 8)).toFixed(2));
    return { x, y };
  });

  const line = coords.map((p, i) => `${i === 0 ? 'M' : 'L'}${p.x},${p.y}`).join(' ');
  const area = `${line} L${viewW},${viewH} L0,${viewH} Z`;
  const last = coords[coords.length - 1];
  return { line, area, last };
});
</script>

<template>
  <svg
    :viewBox="`0 0 ${viewW} ${viewH}`"
    :style="{ height: `${height}px` }"
    class="w-full overflow-visible"
    aria-hidden="true"
    focusable="false"
  >
    <path v-if="fillColor !== 'transparent'" :d="geometry.area" :fill="fillColor" />
    <path
      :d="geometry.line"
      fill="none"
      :stroke="strokeColor"
      stroke-width="1.8"
      stroke-linecap="round"
      stroke-linejoin="round"
    />
    <circle :cx="geometry.last.x" :cy="geometry.last.y" r="2.6" :fill="strokeColor" />
  </svg>
</template>
