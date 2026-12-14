<script setup lang="ts">
import UiButton from '@/components/ui/UiButton.vue';
import UiDialog from '@/components/ui/UiDialog.vue';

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
  { confirmText: '确认', cancelText: '取消', destructive: false, loading: false }
);

const emit = defineEmits<{
  (e: 'update:open', value: boolean): void;
  (e: 'confirm'): void;
}>();

const close = () => {
  if (!props.loading) emit('update:open', false);
};
</script>

<template>
  <UiDialog :open="open" :title="title" :description="description" max-width="max-w-md" @update:open="close">
    <template #footer>
      <UiButton variant="outline" size="sm" :disabled="loading" @click="close">{{ cancelText }}</UiButton>
      <UiButton :variant="destructive ? 'destructive' : 'default'" size="sm" :loading="loading" @click="emit('confirm')">
        {{ confirmText }}
      </UiButton>
    </template>
  </UiDialog>
</template>
