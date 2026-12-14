<script setup lang="ts">
import { cn } from '@/lib/utils';

export interface SegmentOption {
  label: string;
  value: string | number;
}

const props = defineProps<{
  modelValue: string | number;
  options: SegmentOption[];
  size?: 'xs' | 'sm';
  class?: string;
}>();

const emit = defineEmits<{
  (e: 'update:modelValue', value: string | number): void;
}>();
</script>

<template>
  <div
    role="tablist"
    :class="
      cn(
        'inline-flex items-center rounded-lg border border-border/80 bg-muted/70 p-0.5',
        props.class
      )
    "
  >
    <button
      v-for="opt in options"
      :key="String(opt.value)"
      type="button"
      role="tab"
      :aria-selected="modelValue === opt.value"
      :class="
        cn(
          'rounded-md font-medium whitespace-nowrap transition-all',
          size === 'xs' ? 'px-2 py-1 text-[11px]' : 'px-2.5 py-1 text-xs',
          modelValue === opt.value
            ? 'bg-card text-foreground shadow-2xs ring-1 ring-border/70 dark:bg-zinc-800 dark:ring-zinc-700'
            : 'text-foreground/70 hover:text-foreground'
        )
      "
      @click="emit('update:modelValue', opt.value)"
    >
      {{ opt.label }}
    </button>
  </div>
</template>
