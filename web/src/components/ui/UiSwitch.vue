<script setup lang="ts">
import { SwitchRoot, SwitchThumb } from 'reka-ui';
import { cn } from '@/lib/utils';

const props = withDefaults(
  defineProps<{
    modelValue: boolean;
    disabled?: boolean;
    size?: 'sm' | 'default';
    class?: string;
    ariaLabel?: string;
  }>(),
  {
    disabled: false,
    size: 'default'
  }
);

const emit = defineEmits<{
  (e: 'update:modelValue', value: boolean): void;
  (e: 'change', value: boolean): void;
}>();

function handleUpdate(val: boolean) {
  emit('update:modelValue', val);
  emit('change', val);
}
</script>

<template>
  <SwitchRoot
    :model-value="modelValue"
    :disabled="disabled"
    :aria-label="ariaLabel"
    :class="
      cn(
        'peer inline-flex shrink-0 cursor-pointer items-center rounded-full border-2 border-transparent transition-colors focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-ring/50 disabled:cursor-not-allowed disabled:opacity-50 data-[state=checked]:bg-primary data-[state=unchecked]:bg-zinc-300 dark:data-[state=unchecked]:bg-zinc-700',
        size === 'sm' ? 'h-4 w-7' : 'h-5 w-9',
        props.class
      )
    "
    @update:model-value="handleUpdate"
  >
    <SwitchThumb
      :class="
        cn(
          'pointer-events-none block rounded-full bg-white shadow-sm ring-0 transition-transform',
          size === 'sm'
            ? 'h-3 w-3 data-[state=checked]:translate-x-3 data-[state=unchecked]:translate-x-0'
            : 'h-4 w-4 data-[state=checked]:translate-x-4 data-[state=unchecked]:translate-x-0'
        )
      "
    />
  </SwitchRoot>
</template>
