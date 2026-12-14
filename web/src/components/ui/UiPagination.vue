<script setup lang="ts">
import { computed } from 'vue';
import UiButton from '@/components/ui/UiButton.vue';

const props = withDefaults(
  defineProps<{
    page: number;
    total: number;
    pageSize: number;
    loading?: boolean;
    compact?: boolean;
  }>(),
  { loading: false, compact: false }
);

const emit = defineEmits<{
  (e: 'change', page: number): void;
}>();

const totalPages = computed(() => Math.max(1, Math.ceil(props.total / Math.max(1, props.pageSize))));

function go(next: number) {
  const target = Math.max(1, Math.min(totalPages.value, next));
  if (target !== props.page) emit('change', target);
}
</script>

<template>
  <div class="flex items-center justify-between gap-2 text-xs text-muted-foreground">
    <span class="tabular-nums">
      <template v-if="compact">{{ page }} / {{ totalPages }}</template>
      <template v-else>共 {{ total.toLocaleString() }} 条 · 第 {{ page }} / {{ totalPages }} 页</template>
    </span>
    <div class="flex items-center gap-1.5">
      <UiButton variant="outline" size="xs" :disabled="loading || page <= 1" @click="go(page - 1)">
        上一页
      </UiButton>
      <UiButton variant="outline" size="xs" :disabled="loading || page >= totalPages" @click="go(page + 1)">
        下一页
      </UiButton>
    </div>
  </div>
</template>
