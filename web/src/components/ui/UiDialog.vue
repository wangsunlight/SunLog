<script setup lang="ts">
import { onBeforeUnmount, watch } from 'vue';
import { X } from 'lucide-vue-next';
import { cn } from '@/lib/utils';
import { pushModalEscape } from '@/lib/modalStack';

const props = withDefaults(
  defineProps<{
    open: boolean;
    title: string;
    description?: string;
    maxWidth?: string;
    class?: string;
  }>(),
  {
    maxWidth: 'max-w-lg'
  }
);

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
        class="fixed inset-0 z-[1000] bg-black/45"
        aria-hidden="true"
        @click="close"
      />
    </Transition>

    <Transition name="sun-dialog">
      <div
        v-if="open"
        class="pointer-events-none fixed inset-0 z-[1010] flex items-center justify-center p-4"
      >
        <div
          role="dialog"
          aria-modal="true"
          :aria-label="title"
          :class="
            cn(
              'pointer-events-auto flex max-h-[90vh] w-full flex-col rounded-xl border border-border bg-card p-6 text-card-foreground shadow-xl [contain:layout_style] focus:outline-none',
              maxWidth,
              props.class
            )
          "
        >
          <div class="flex shrink-0 items-start justify-between gap-4">
            <div class="space-y-1">
              <h3 class="text-base font-semibold leading-none tracking-tight text-foreground">
                {{ title }}
              </h3>
              <p v-if="description" class="text-xs text-muted-foreground">
                {{ description }}
              </p>
            </div>
            <button
              type="button"
              aria-label="Close"
              class="flex h-7 w-7 shrink-0 items-center justify-center rounded-md text-muted-foreground transition-colors hover:bg-accent hover:text-foreground focus:outline-none focus:ring-2 focus:ring-ring/40"
              @click="close"
            >
              <X class="pointer-events-none h-4 w-4" />
            </button>
          </div>

          <div class="mt-4 flex-1 overflow-y-auto overscroll-contain pr-0.5">
            <slot />
          </div>

          <div v-if="$slots.footer" class="mt-5 flex shrink-0 items-center justify-end gap-2 border-t border-border/60 pt-4">
            <slot name="footer" />
          </div>
        </div>
      </div>
    </Transition>
  </Teleport>
</template>
