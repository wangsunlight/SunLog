<script setup lang="ts">
import { onBeforeUnmount, watch } from 'vue';
import { X } from 'lucide-vue-next';
import { cn } from '@/lib/utils';
import { pushModalEscape } from '@/lib/modalStack';

const props = defineProps<{
  open: boolean;
  title: string;
  description?: string;
  class?: string;
}>();

const emit = defineEmits<{
  (e: 'update:open', value: boolean): void;
}>();

let releaseEsc: (() => void) | null = null;

function close() {
  emit('update:open', false);
}

watch(
  () => props.open,
  (isOpen) => {
    if (isOpen) {
      releaseEsc?.();
      releaseEsc = pushModalEscape(close);
    } else {
      releaseEsc?.();
      releaseEsc = null;
    }
  },
  { immediate: true }
);

onBeforeUnmount(() => {
  releaseEsc?.();
  releaseEsc = null;
});
</script>

<template>
  <Teleport to="body">
    <Transition name="sun-fade">
      <div
        v-if="open"
        class="fixed inset-0 z-[1040] bg-black/40"
        aria-hidden="true"
        @click="close"
      />
    </Transition>

    <Transition name="sun-sheet">
      <div
        v-if="open"
        role="dialog"
        aria-modal="true"
        :aria-label="title"
        :class="
          cn(
            'fixed inset-y-0 right-0 z-[1050] flex h-full w-full max-w-[660px] flex-col border-l border-border bg-card text-card-foreground shadow-xl [contain:layout_style_paint] focus:outline-none',
            props.class
          )
        "
      >
        <div class="flex shrink-0 items-center justify-between gap-3 border-b border-border px-5 py-3.5">
          <div class="min-w-0">
            <h3 class="truncate text-sm font-semibold text-foreground">{{ title }}</h3>
            <p v-if="description" class="truncate text-xs text-muted-foreground">
              {{ description }}
            </p>
          </div>
          <div class="flex shrink-0 items-center gap-2">
            <slot name="extra" />
            <button
              type="button"
              aria-label="Close"
              class="flex h-7 w-7 items-center justify-center rounded-md text-muted-foreground transition-colors hover:bg-accent hover:text-foreground focus:outline-none focus:ring-2 focus:ring-ring/40"
              @click="close"
            >
              <X class="pointer-events-none h-4 w-4" />
            </button>
          </div>
        </div>

        <div class="flex-1 overflow-y-auto overscroll-contain px-5 py-4">
          <slot />
        </div>
      </div>
    </Transition>
  </Teleport>
</template>
