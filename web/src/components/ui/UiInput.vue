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
    readonly?: boolean;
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
    readonly: false,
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
  <div :class="cn('relative flex items-center', props.class)">
    <div v-if="$slots.prefix" class="pointer-events-none absolute left-2.5 flex items-center text-muted-foreground">
      <slot name="prefix" />
    </div>
    <input
      v-bind="$attrs"
      :type="type"
      :value="modelValue"
      :placeholder="placeholder"
      :disabled="disabled"
      :readonly="readonly"
      :min="min"
      :max="max"
      :maxlength="maxlength"
      :autocomplete="autocomplete"
      :class="
        cn(
          'flex h-8 w-full rounded-md border border-input bg-card px-3 py-1 text-[13px] text-foreground shadow-2xs transition-colors placeholder:text-muted-foreground/75 focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-ring/40 focus-visible:border-ring disabled:cursor-not-allowed disabled:opacity-50',
          $slots.prefix ? 'pl-8' : '',
          clearable && String(modelValue).length > 0 ? 'pr-7' : '',
          $slots.suffix ? 'pr-8' : '',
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
      class="absolute right-2 flex h-4 w-4 items-center justify-center rounded-full text-muted-foreground hover:bg-muted hover:text-foreground"
      @click="handleClear"
    >
      <X class="h-3 w-3" />
    </button>
    <div v-else-if="$slots.suffix" class="absolute right-2.5 flex items-center text-muted-foreground">
      <slot name="suffix" />
    </div>
  </div>
</template>
