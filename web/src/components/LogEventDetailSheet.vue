<script setup lang="ts">
import { computed } from 'vue';
import { toast } from 'vue-sonner';
import { Copy } from 'lucide-vue-next';
import { formatTimestamp, type LogEvent } from '@/api';
import UiSheet from '@/components/ui/UiSheet.vue';
import UiButton from '@/components/ui/UiButton.vue';
import UiBadge from '@/components/ui/UiBadge.vue';

const props = defineProps<{
  open: boolean;
  event: LogEvent | null;
}>();

const emit = defineEmits<{
  (e: 'update:open', value: boolean): void;
}>();

function levelBadgeVariant(level: string): 'rose' | 'amber' | 'blue' | 'muted' {
  switch (level) {
    case 'fatal':
    case 'error':
      return 'rose';
    case 'warning':
      return 'amber';
    case 'info':
      return 'blue';
    default:
      return 'muted';
  }
}

const prettyJson = computed(() => {
  if (!props.open || !props.event) return '';
  const ev = props.event;
  return JSON.stringify(
    {
      id: ev.id,
      tags: ev.tags,
      properties: ev.properties,
      http: ev.http,
      breadcrumbs: ev.breadcrumbs
    },
    null,
    2
  );
});

async function copySingleJson() {
  if (!props.event) return;
  try {
    await navigator.clipboard.writeText(JSON.stringify(props.event, null, 2));
    toast.success('已复制完整脱敏 JSON');
  } catch {
    toast.warning('当前浏览器环境不支持剪贴板写入');
  }
}
</script>

<template>
  <UiSheet
    :open="open"
    title="日志事件完整详情"
    :description="event ? `${event.serviceName} · ${formatTimestamp(event.timestamp)}` : ''"
    @update:open="emit('update:open', $event)"
  >
    <template #extra>
      <UiButton v-if="event" variant="outline" size="xs" @click="copySingleJson">
        <Copy class="h-3 w-3" /> 复制 JSON
      </UiButton>
    </template>

    <div v-if="event" class="space-y-4">
      <div class="grid grid-cols-2 gap-2.5 rounded-lg border border-border bg-muted/30 p-3.5 text-xs">
        <div>
          <div class="text-[11px] text-muted-foreground">级别</div>
          <div class="mt-1">
            <UiBadge :variant="levelBadgeVariant(event.level)" class="font-mono uppercase">
              {{ event.level }}
            </UiBadge>
          </div>
        </div>
        <div>
          <div class="text-[11px] text-muted-foreground">时间</div>
          <div class="mt-1 font-mono text-foreground">{{ formatTimestamp(event.timestamp) }}</div>
        </div>
        <div>
          <div class="text-[11px] text-muted-foreground">服务</div>
          <div class="mt-1 font-mono font-medium text-foreground">{{ event.serviceName }}</div>
        </div>
        <div>
          <div class="text-[11px] text-muted-foreground">环境 / 版本</div>
          <div class="mt-1 font-mono text-foreground">{{ event.environment }} · v{{ event.release }}</div>
        </div>
        <div>
          <div class="text-[11px] text-muted-foreground">用户</div>
          <div class="mt-1 font-mono text-foreground">{{ event.userId || '-' }}</div>
        </div>
        <div>
          <div class="text-[11px] text-muted-foreground">耗时</div>
          <div class="mt-1 font-mono text-foreground">
            {{ event.durationMs > 0 ? `${Math.round(event.durationMs)}ms` : '-' }}
          </div>
        </div>
        <div class="col-span-2">
          <div class="text-[11px] text-muted-foreground">TraceId</div>
          <div class="mt-1 font-mono text-foreground">{{ event.traceId || '-' }}</div>
        </div>
      </div>

      <div>
        <div class="mb-1.5 text-xs font-semibold text-foreground">消息原文</div>
        <pre class="overflow-x-auto whitespace-pre-wrap rounded-lg border border-border bg-muted/40 p-3 font-mono text-xs text-foreground">{{ event.message }}</pre>
      </div>

      <div v-if="event.stackTrace">
        <div class="mb-1.5 text-xs font-semibold text-rose-500">异常堆栈</div>
        <pre class="overflow-x-auto rounded-lg border border-rose-500/30 bg-[#1a0f14] p-3 font-mono text-xs text-rose-100">{{ event.stackTrace }}</pre>
      </div>

      <div>
        <div class="mb-1.5 text-xs font-semibold text-foreground">完整结构化载荷（已脱敏）</div>
        <pre class="max-h-96 overflow-auto rounded-lg border border-border bg-muted/40 p-3 font-mono text-xs text-foreground">{{ prettyJson }}</pre>
      </div>
    </div>
  </UiSheet>
</template>
