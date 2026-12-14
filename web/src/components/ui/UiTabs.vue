<script setup lang="ts">
import { cn } from '@/lib/utils';

export interface TabOption {
  value: string;
  label: string;
}

const props = withDefaults(
  defineProps<{
    modelValue: string;
    options: TabOption[];
    size?: 'sm' | 'default';
    class?: string;
  }>(),
  { size: 'default' }
);

const emit = defineEmits<{
  (e: 'update:modelValue', value: string): void;
}>();
</script>

<template>
  <div
    role="tablist"
    :class="cn('inline-flex items-center rounded-lg border border-border/80 bg-muted/70 p-0.5', props.class)"
  >
    <button
      v-for="opt in options"
      :key="opt.value"
      type="button"
      role="tab"
      :aria-selected="modelValue === opt.value"
      :class="
        cn(
          'inline-flex items-center gap-1.5 rounded-md font-medium whitespace-nowrap transition-all',
          size === 'sm' ? 'px-2.5 py-1 text-xs' : 'px-3 py-1.5 text-xs',
          modelValue === opt.value
            ? 'bg-card text-foreground shadow-2xs ring-1 ring-border/70 dark:bg-zinc-800 dark:ring-zinc-700'
            : 'text-foreground/70 hover:text-foreground'
        )
      "
      @click="emit('update:modelValue', opt.value)"
    >
      <slot name="icon" :value="opt.value" />
      <span>{{ opt.label }}</span>
    </button>
  </div>
</template>
