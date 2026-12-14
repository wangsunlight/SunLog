<script setup lang="ts">
const props = withDefaults(
  defineProps<{
    size?: 'sm' | 'md' | 'lg';
  }>(),
  { size: 'md' }
);

const wrapperClass: Record<'sm' | 'md' | 'lg', string> = {
  sm: 'h-7 w-7 rounded-lg',
  md: 'h-8 w-8 rounded-lg',
  lg: 'h-10 w-10 rounded-xl'
};

const svgClass: Record<'sm' | 'md' | 'lg', string> = {
  sm: 'h-4 w-4',
  md: 'h-5 w-5',
  lg: 'h-6 w-6'
};
</script>

<template>
  <div :class="['flex shrink-0 items-center justify-center bg-primary/12 text-primary', wrapperClass[props.size]]">
    <svg viewBox="0 0 32 32" :class="svgClass" aria-hidden="true">
      <circle cx="16" cy="16" r="8.5" fill="none" stroke="currentColor" stroke-width="2.8" />
      <circle cx="16" cy="16" r="3.4" fill="#10B981" />
    </svg>
  </div>
</template>
