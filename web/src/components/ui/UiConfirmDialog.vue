<script setup lang="ts">
import { onBeforeUnmount, watch } from 'vue';
import UiButton from '@/components/ui/UiButton.vue';
import { pushModalEscape } from '@/lib/modalStack';

const props = withDefaults(
  defineProps<{
    open: boolean;
    title: string;
    description?: string;
    confirmText?: string;
    cancelText?: string;
    destructive?: boolean;
    loading?: boolean;
  }>(),
  {
    confirmText: '确认',
    cancelText: '取消',
    destructive: false,
    loading: false
  }
);

const emit = defineEmits<{
  (e: 'update:open', value: boolean): void;
  (e: 'confirm'): void;
}>();

let releaseEsc: (() => void) | null = null;

function close() {
  if (props.loading) return;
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
        class="fixed inset-0 z-[1100] bg-black/50"
        aria-hidden="true"
        @click="close"
      />
    </Transition>

    <Transition name="sun-dialog">
      <div
        v-if="open"
        class="pointer-events-none fixed inset-0 z-[1110] flex items-center justify-center p-4"
      >
        <div
          role="alertdialog"
          aria-modal="true"
          :aria-label="title"
          class="pointer-events-auto w-full max-w-md rounded-xl border border-border bg-card p-6 text-card-foreground shadow-xl [contain:layout_style] focus:outline-none"
        >
          <h3 class="text-base font-semibold text-foreground">{{ title }}</h3>
          <p v-if="description" class="mt-2 text-xs leading-relaxed text-muted-foreground">
            {{ description }}
          </p>

          <div class="mt-6 flex items-center justify-end gap-2">
            <UiButton variant="outline" size="sm" :disabled="loading" @click="close">{{ cancelText }}</UiButton>
            <UiButton
              :variant="destructive ? 'destructive' : 'default'"
              size="sm"
              :loading="loading"
              @click="emit('confirm')"
            >
              {{ confirmText }}
            </UiButton>
          </div>
        </div>
      </div>
    </Transition>
  </Teleport>
</template>
