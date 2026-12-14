<script setup lang="ts">
import { Loader2 } from 'lucide-vue-next';
import { cn } from '@/lib/utils';

const props = defineProps<{
  show: boolean;
  label?: string;
  class?: string;
}>();
</script>

<template>
  <div
    v-if="show"
    :class="
      cn(
        'absolute inset-0 z-10 flex items-center justify-center gap-2 bg-card/75 text-xs text-muted-foreground',
        props.class
      )
    "
  >
    <Loader2 class="h-4 w-4 animate-spin text-primary" />
    <span v-if="label">{{ label }}</span>
  </div>
</template>
