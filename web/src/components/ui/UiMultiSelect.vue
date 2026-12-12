<script setup lang="ts">
import { computed, ref } from 'vue';
import { PopoverContent, PopoverPortal, PopoverRoot, PopoverTrigger } from 'reka-ui';
import { ChevronDown, X } from 'lucide-vue-next';
import UiCheckbox from '@/components/ui/UiCheckbox.vue';
import { cn } from '@/lib/utils';

export interface MultiOption {
  label: string;
  value: string;
}

const props = withDefaults(
  defineProps<{
    modelValue: string[];
    options: MultiOption[];
    placeholder?: string;
    disabled?: boolean;
    class?: string;
  }>(),
  {
    placeholder: '请选择项目…',
    disabled: false
  }
);

const emit = defineEmits<{
  (e: 'update:modelValue', value: string[]): void;
}>();

const open = ref(false);

const optionMap = computed(() => {
  const m: Record<string, string> = {};
  for (const o of props.options) m[o.value] = o.label;
  return m;
});

function toggle(val: string) {
  const set = new Set(props.modelValue);
  if (set.has(val)) set.delete(val);
  else set.add(val);
  emit('update:modelValue', Array.from(set));
}

function removeItem(val: string) {
  if (props.disabled) return;
  emit(
    'update:modelValue',
    props.modelValue.filter((v) => v !== val)
  );
}
</script>

<template>
  <PopoverRoot v-model:open="open">
    <PopoverTrigger as-child :disabled="disabled">
      <div
        role="combobox"
        :aria-expanded="open"
        :aria-disabled="disabled"
        tabindex="0"
        :class="
          cn(
            'flex min-h-9 w-full cursor-pointer flex-wrap items-center justify-between gap-1.5 rounded-md border border-input bg-card px-2.5 py-1.5 text-left text-[13px] shadow-2xs transition-colors hover:bg-accent/40 focus:outline-none focus:ring-2 focus:ring-ring/40',
            disabled ? 'pointer-events-none opacity-50' : '',
            props.class
          )
        "
        @keydown.enter.prevent="!disabled && (open = !open)"
        @keydown.space.prevent="!disabled && (open = !open)"
      >
        <div class="flex flex-1 flex-wrap items-center gap-1">
          <span v-if="modelValue.length === 0" class="text-muted-foreground/75">{{ placeholder }}</span>
          <span
            v-for="val in modelValue"
            :key="val"
            class="inline-flex items-center gap-1 rounded bg-secondary px-1.5 py-0.5 text-[11px] font-medium text-secondary-foreground"
          >
            {{ optionMap[val] || val }}
            <button
              v-if="!disabled"
              type="button"
              :aria-label="`移除 ${optionMap[val] || val}`"
              class="rounded hover:bg-background/60"
              @click.stop="removeItem(val)"
            >
              <X class="h-3 w-3 opacity-70 hover:opacity-100" />
            </button>
          </span>
        </div>
        <ChevronDown class="h-3.5 w-3.5 shrink-0 text-muted-foreground opacity-70" />
      </div>
    </PopoverTrigger>

    <PopoverPortal>
      <PopoverContent
        align="start"
        :side-offset="4"
        class="sun-popover-in z-[1200] max-h-60 w-[var(--reka-popover-trigger-width)] overflow-y-auto rounded-lg border border-border bg-popover p-1.5 text-popover-foreground shadow-lg"
      >
        <div v-if="options.length === 0" class="px-2 py-3 text-center text-xs text-muted-foreground">
          暂无可选项目
        </div>
        <div
          v-for="opt in options"
          :key="opt.value"
          class="flex cursor-pointer items-center gap-2 rounded-md px-2 py-1.5 text-[13px] transition-colors hover:bg-accent"
          @click="toggle(opt.value)"
        >
          <UiCheckbox :model-value="modelValue.includes(opt.value)" @click.stop @update:model-value="toggle(opt.value)" />
          <span class="truncate">{{ opt.label }}</span>
        </div>
      </PopoverContent>
    </PopoverPortal>
  </PopoverRoot>
</template>
