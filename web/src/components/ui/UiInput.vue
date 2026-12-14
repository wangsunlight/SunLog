<script setup lang="ts">
import { X } from 'lucide-vue-next';
import { cn } from '@/lib/utils';

defineOptions({ inheritAttrs: false });

const props = withDefaults(
  defineProps<{
    modelValue?: string | number;
    type?: string;
    placeholder?: string;
    disabled?: boolean;
    clearable?: boolean;
    min?: number;
    max?: number;
    maxlength?: number;
    autocomplete?: string;
    class?: string;
    inputClass?: string;
  }>(),
  {
    modelValue: '',
    type: 'text',
    disabled: false,
    clearable: false
  }
);

const emit = defineEmits<{
  (e: 'update:modelValue', v: string): void;
  (e: 'enter'): void;
  (e: 'clear'): void;
}>();

function onInput(e: Event) {
  emit('update:modelValue', (e.target as HTMLInputElement).value);
}

function handleClear() {
  emit('update:modelValue', '');
  emit('clear');
}
</script>

<template>
  <div
    :class="
      cn(
        'flex h-8 w-full min-w-0 items-center gap-1.5 rounded-md border border-input bg-card px-2.5 text-[13px] text-foreground shadow-2xs transition-colors focus-within:border-ring focus-within:ring-2 focus-within:ring-ring/35',
        disabled ? 'cursor-not-allowed opacity-50' : '',
        props.class
      )
    "
  >
    <span v-if="$slots.prefix" class="pointer-events-none flex shrink-0 items-center text-muted-foreground">
      <slot name="prefix" />
    </span>
    <input
      v-bind="$attrs"
      :type="type"
      :value="modelValue"
      :placeholder="placeholder"
      :disabled="disabled"
      :min="min"
      :max="max"
      :maxlength="maxlength"
      :autocomplete="autocomplete"
      :class="
        cn(
          'h-full w-full min-w-0 flex-1 bg-transparent text-[13px] leading-normal text-foreground outline-none placeholder:text-muted-foreground/75 disabled:cursor-not-allowed',
          props.inputClass
        )
      "
      @input="onInput"
      @keydown.enter="emit('enter')"
    />
    <button
      v-if="clearable && String(modelValue).length > 0 && !disabled"
      type="button"
      aria-label="清除"
      class="flex h-4 w-4 shrink-0 items-center justify-center rounded-full text-muted-foreground transition-colors hover:bg-muted hover:text-foreground"
      @click="handleClear"
    >
      <X class="h-3 w-3" />
    </button>
    <span v-if="$slots.suffix" class="shrink-0 whitespace-nowrap text-muted-foreground">
      <slot name="suffix" />
    </span>
  </div>
</template>
