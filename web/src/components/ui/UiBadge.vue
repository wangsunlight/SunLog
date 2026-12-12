<script setup lang="ts">
import { computed } from 'vue';
import { cva, type VariantProps } from 'class-variance-authority';
import { cn } from '@/lib/utils';

const badgeVariants = cva(
  'inline-flex items-center gap-1 rounded-md border px-2 py-0.5 text-[11px] font-medium leading-4 whitespace-nowrap transition-colors',
  {
    variants: {
      variant: {
        default: 'border-transparent bg-primary text-primary-foreground',
        secondary: 'border-transparent bg-secondary text-secondary-foreground',
        outline: 'border-border bg-transparent text-foreground',
        muted: 'border-border/70 bg-muted/70 text-muted-foreground',
        blue: 'border-blue-500/25 bg-blue-500/10 text-blue-600 dark:text-blue-400',
        cyan: 'border-cyan-500/25 bg-cyan-500/10 text-cyan-700 dark:text-cyan-400',
        emerald: 'border-emerald-500/25 bg-emerald-500/10 text-emerald-700 dark:text-emerald-400',
        amber: 'border-amber-500/30 bg-amber-500/10 text-amber-700 dark:text-amber-400',
        rose: 'border-rose-500/25 bg-rose-500/10 text-rose-600 dark:text-rose-400',
        violet: 'border-violet-500/25 bg-violet-500/10 text-violet-700 dark:text-violet-400'
      }
    },
    defaultVariants: {
      variant: 'secondary'
    }
  }
);

type BadgeVariants = VariantProps<typeof badgeVariants>;

const props = withDefaults(
  defineProps<{
    variant?: BadgeVariants['variant'];
    class?: string;
  }>(),
  {
    variant: 'secondary'
  }
);

const classes = computed(() => cn(badgeVariants({ variant: props.variant }), props.class));
</script>

<template>
  <span :class="classes"><slot /></span>
</template>
