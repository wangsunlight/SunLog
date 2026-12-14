<script setup lang="ts">
import type { StackFrameInfo } from '@/api';
import UiBadge from '@/components/ui/UiBadge.vue';

defineProps<{ frames: StackFrameInfo[] }>();
</script>

<template>
  <div class="divide-y divide-border overflow-hidden rounded-lg border border-border font-mono text-xs">
    <div
      v-for="(frame, idx) in frames"
      :key="idx"
      class="space-y-1.5 px-3 py-2.5"
      :class="frame.inApp ? 'bg-primary/[0.04] dark:bg-primary/10' : ''"
    >
      <div class="flex flex-wrap items-center justify-between gap-2">
        <div class="flex min-w-0 items-center gap-1.5">
          <UiBadge v-if="frame.inApp" variant="blue">业务代码</UiBadge>
          <span class="truncate font-semibold text-foreground">{{ frame.function }}</span>
        </div>
        <span v-if="frame.fileName" class="text-[11px] text-muted-foreground">
          {{ frame.fileName }}<template v-if="frame.lineNumber">:{{ frame.lineNumber }}</template>
        </span>
      </div>
    </div>
  </div>
</template>
