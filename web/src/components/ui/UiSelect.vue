<script setup lang="ts">
import { computed } from 'vue';
import {
  SelectContent,
  SelectItem,
  SelectItemIndicator,
  SelectItemText,
  SelectPortal,
  SelectRoot,
  SelectTrigger,
  SelectValue,
  SelectViewport
} from 'reka-ui';
import { Check, ChevronDown } from 'lucide-vue-next';
import { cn } from '@/lib/utils';

export interface SelectOption {
  label: string;
  value: string | number;
}

const EMPTY_SENTINEL = '__SUNLOG_EMPTY__';

const props = withDefaults(
  defineProps<{
    modelValue: string | number;
    options: SelectOption[];
    placeholder?: string;
    disabled?: boolean;
    size?: 'sm' | 'default';
    class?: string;
    ariaLabel?: string;
  }>(),
  {
    placeholder: '请选择',
    disabled: false,
    size: 'default'
  }
);

const emit = defineEmits<{
  (e: 'update:modelValue', value: string | number): void;
}>();

const normalizedOptions = computed(() =>
  props.options.map((opt) => ({
    label: opt.label,
    rawValue: opt.value,
    itemValue: String(opt.value) === '' ? EMPTY_SENTINEL : String(opt.value)
  }))
);

const internalValue = computed<string>({
  get: () => {
    const s = String(props.modelValue ?? '');
    return s === '' ? EMPTY_SENTINEL : s;
  },
  set: (v: string) => {
    const hit = normalizedOptions.value.find((o) => o.itemValue === v);
    if (hit) {
      emit('update:modelValue', hit.rawValue);
      return;
    }
    if (v === EMPTY_SENTINEL) {
      emit('update:modelValue', '');
      return;
    }
    emit('update:modelValue', typeof props.modelValue === 'number' && !Number.isNaN(Number(v)) ? Number(v) : v);
  }
});

const activeLabel = computed(() => {
  const hit = normalizedOptions.value.find((o) => o.itemValue === internalValue.value);
  return hit?.label ?? '';
});
</script>

<template>
  <SelectRoot v-model="internalValue" :disabled="disabled">
    <SelectTrigger
      :aria-label="ariaLabel || placeholder"
      :class="
        cn(
          'inline-flex w-full items-center justify-between gap-2 rounded-md border border-input bg-card px-2.5 text-left text-[13px] text-foreground shadow-2xs transition-colors hover:bg-accent/50 focus:outline-none focus:ring-2 focus:ring-ring/40 focus:border-ring disabled:cursor-not-allowed disabled:opacity-50',
          size === 'sm' ? 'h-7 text-xs px-2' : 'h-8',
          props.class
        )
      "
    >
      <SelectValue :placeholder="placeholder" class="truncate">
        <span :class="cn('truncate', !activeLabel && 'text-muted-foreground')">{{ activeLabel || placeholder }}</span>
      </SelectValue>
      <ChevronDown class="h-3.5 w-3.5 shrink-0 text-muted-foreground opacity-70" />
    </SelectTrigger>

    <SelectPortal>
      <SelectContent
        position="popper"
        :side-offset="4"
        class="sun-popover-in z-[1200] max-h-72 min-w-[var(--reka-select-trigger-width)] overflow-hidden rounded-lg border border-border bg-popover text-popover-foreground shadow-lg"
      >
        <SelectViewport class="p-1">
          <SelectItem
            v-for="opt in normalizedOptions"
            :key="opt.itemValue"
            :value="opt.itemValue"
            class="relative flex w-full cursor-pointer select-none items-center rounded-md py-1.5 pl-2.5 pr-8 text-[13px] outline-none transition-colors data-[highlighted]:bg-accent data-[highlighted]:text-accent-foreground data-[state=checked]:font-medium data-[state=checked]:text-primary"
          >
            <SelectItemText class="truncate">{{ opt.label }}</SelectItemText>
            <SelectItemIndicator class="absolute right-2 flex h-4 w-4 items-center justify-center text-primary">
              <Check class="h-3.5 w-3.5" />
            </SelectItemIndicator>
          </SelectItem>
        </SelectViewport>
      </SelectContent>
    </SelectPortal>
  </SelectRoot>
</template>
