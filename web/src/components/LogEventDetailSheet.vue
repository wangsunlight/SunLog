<script setup lang="ts">
import { computed, ref, shallowRef, watch } from 'vue';
import { Copy, Filter, History, Loader2 } from 'lucide-vue-next';
import { api, formatTimestamp, type LogEvent } from '@/api';
import { copyWithToast, levelBadgeVariant, toastError } from '@/lib/meta';
import UiSheet from '@/components/ui/UiSheet.vue';
import UiButton from '@/components/ui/UiButton.vue';
import UiBadge from '@/components/ui/UiBadge.vue';
import StackFramesList from '@/components/StackFramesList.vue';

const props = defineProps<{
  open: boolean;
  event: LogEvent | null;
}>();

const emit = defineEmits<{
  (e: 'update:open', value: boolean): void;
  (e: 'filter-trace', traceId: string): void;
  (e: 'filter-field', payload: { field: 'service' | 'env' | 'user' | 'release'; value: string }): void;
  (e: 'select-event', ev: LogEvent): void;
}>();

const surroundingOpen = ref(false);
const surroundingLoading = ref(false);
const surroundingEvents = shallowRef<LogEvent[]>([]);
let surroundingSeq = 0;

const prettyJson = computed(() => {
  if (!props.open || !props.event) return '';
  const ev = props.event;
  return JSON.stringify(
    {
      id: ev.id,
      projectId: ev.projectId,
      eventType: ev.eventType,
      exceptionType: ev.exceptionType,
      stackHash: ev.stackHash,
      spanId: ev.spanId,
      userId: ev.userId,
      userEmail: ev.userEmail,
      tags: ev.tags,
      properties: ev.properties,
      http: ev.http,
      breadcrumbs: ev.breadcrumbs,
      stackFrames: ev.stackFrames
    },
    null,
    2
  );
});

const copySingleJson = () => props.event && copyWithToast(JSON.stringify(props.event, null, 2), '完整 JSON');
const copyTrace = (traceId: string) => copyWithToast(traceId, 'TraceId');

function applyFieldFilter(field: 'service' | 'env' | 'user' | 'release', value: string) {
  emit('filter-field', { field, value });
  emit('update:open', false);
}

async function toggleSurrounding() {
  if (!props.event) return;
  if (surroundingOpen.value) {
    surroundingOpen.value = false;
    return;
  }
  surroundingOpen.value = true;
  surroundingLoading.value = true;
  const seq = ++surroundingSeq;
  try {
    const res = await api.getSurroundingEvents(props.event.id, 30, 15, props.event.projectId);
    if (seq !== surroundingSeq) return;
    surroundingEvents.value = res.items;
  } catch (err) {
    if (seq !== surroundingSeq) return;
    toastError(err, '加载前后上下文日志失败');
    surroundingEvents.value = [];
  } finally {
    if (seq === surroundingSeq) surroundingLoading.value = false;
  }
}

watch(
  () => [props.open, props.event?.id] as const,
  () => {
    surroundingSeq++;
    surroundingOpen.value = false;
    surroundingLoading.value = false;
    surroundingEvents.value = [];
  }
);
</script>

<template>
  <UiSheet
    :open="open"
    title="日志事件完整详情"
    :description="event ? `${event.serviceName} · ${formatTimestamp(event.timestamp)}` : ''"
    @update:open="emit('update:open', $event)"
  >
    <template #extra>
      <UiButton v-if="event" variant="outline" size="xs" @click="toggleSurrounding">
        <History class="h-3 w-3" /> {{ surroundingOpen ? '收起上下文' : '前后上下文 (±30s)' }}
      </UiButton>
      <UiButton v-if="event" variant="outline" size="xs" @click="copySingleJson">
        <Copy class="h-3 w-3" /> 复制 JSON
      </UiButton>
    </template>

    <div v-if="event" class="space-y-4">
      <!-- Surrounding Logs Inline Timeline -->
      <div v-if="surroundingOpen" class="overflow-hidden rounded-lg border border-primary/30 bg-card">
        <div class="flex items-center justify-between border-b border-border bg-primary/[0.06] px-3.5 py-2 text-xs">
          <span class="font-semibold text-foreground">
            同服务上下文日志（{{ event.serviceName }} · ±30 秒，共 {{ surroundingEvents.length }} 条）
          </span>
          <span class="text-[11px] text-muted-foreground">点击任意行切换查看</span>
        </div>
        <div v-if="surroundingLoading" class="flex items-center justify-center py-6 text-xs text-muted-foreground">
          <Loader2 class="mr-2 h-4 w-4 animate-spin text-primary" /> 正在加载前后日志…
        </div>
        <div v-else-if="surroundingEvents.length === 0" class="py-6 text-center text-xs text-muted-foreground">
          前后 30 秒内暂无其他日志
        </div>
        <div v-else class="max-h-60 divide-y divide-border/70 overflow-y-auto font-mono text-[11px]">
          <button
            v-for="item in surroundingEvents"
            :key="item.id"
            type="button"
            class="flex w-full items-baseline gap-2 px-3 py-1.5 text-left transition-colors hover:bg-muted/50"
            :class="item.id === event.id ? 'bg-primary/10 font-semibold text-foreground' : 'text-muted-foreground'"
            @click="emit('select-event', item)"
          >
            <span class="shrink-0 tabular-nums">{{ formatTimestamp(item.timestamp) }}</span>
            <UiBadge :variant="levelBadgeVariant(item.level)" class="shrink-0 px-1 py-0 text-[10px] uppercase">
              {{ item.level.slice(0, 3) }}
            </UiBadge>
            <span class="min-w-0 flex-1 truncate text-foreground">{{ item.message }}</span>
          </button>
        </div>
      </div>

      <div class="grid grid-cols-2 gap-2.5 rounded-lg border border-border bg-muted/30 p-3.5 text-xs">
        <div>
          <div class="text-[11px] text-muted-foreground">级别 / 来源</div>
          <div class="mt-1 flex flex-wrap items-center gap-1.5">
            <UiBadge :variant="levelBadgeVariant(event.level)" class="font-mono uppercase">
              {{ event.level }}
            </UiBadge>
            <UiBadge variant="muted" class="font-mono">{{ event.eventType }}</UiBadge>
          </div>
        </div>
        <div>
          <div class="text-[11px] text-muted-foreground">时间</div>
          <div class="mt-1 font-mono text-foreground">{{ formatTimestamp(event.timestamp) }}</div>
        </div>
        <div>
          <div class="text-[11px] text-muted-foreground">服务（点击筛选）</div>
          <button
            type="button"
            class="mt-1 rounded px-1 -mx-1 font-mono font-medium text-foreground transition-colors hover:bg-primary/10 hover:text-primary"
            title="按此服务筛选日志"
            @click="applyFieldFilter('service', event.serviceName)"
          >
            {{ event.serviceName }}
          </button>
        </div>
        <div>
          <div class="text-[11px] text-muted-foreground">环境（点击筛选）</div>
          <div class="mt-1 flex flex-wrap items-center gap-1.5 font-mono">
            <button
              type="button"
              class="rounded bg-muted px-1.5 py-0.5 text-[11px] text-foreground hover:bg-primary/15 hover:text-primary"
              title="按此环境筛选日志"
              @click="applyFieldFilter('env', event.environment)"
            >
              {{ event.environment }}
            </button>
          </div>
        </div>
        <div>
          <div class="text-[11px] text-muted-foreground">用户</div>
          <div class="mt-1 truncate font-mono text-foreground" :title="event.userEmail || event.userId || ''">
            <button
              v-if="event.userId"
              type="button"
              class="rounded px-1 -mx-1 text-foreground hover:bg-primary/10 hover:text-primary"
              title="按此用户筛选日志"
              @click="applyFieldFilter('user', event.userId)"
            >
              {{ event.userId }}
            </button>
            <span v-else>-</span>
            <span v-if="event.userEmail" class="text-muted-foreground"> ({{ event.userEmail }})</span>
          </div>
        </div>
        <div>
          <div class="text-[11px] text-muted-foreground">耗时</div>
          <div class="mt-1 font-mono text-foreground">
            {{ event.durationMs > 0 ? `${Math.round(event.durationMs)}ms` : '-' }}
          </div>
        </div>
        <div v-if="event.exceptionType" class="col-span-2">
          <div class="text-[11px] text-muted-foreground">异常类型</div>
          <div class="mt-1 break-all font-mono font-medium text-rose-600 dark:text-rose-400">{{ event.exceptionType }}</div>
        </div>
        <div class="col-span-2">
          <div class="text-[11px] text-muted-foreground">TraceId / SpanId</div>
          <div v-if="event.traceId" class="mt-1 flex flex-wrap items-center gap-1.5">
            <code class="rounded bg-muted px-1.5 py-0.5 font-mono text-[11px] text-foreground">{{ event.traceId }}</code>
            <span v-if="event.spanId" class="font-mono text-[11px] text-muted-foreground">span={{ event.spanId }}</span>
            <UiButton variant="ghost" size="xs" @click="copyTrace(event.traceId!)">
              <Copy class="h-3 w-3" /> 复制
            </UiButton>
            <UiButton
              variant="outline"
              size="xs"
              @click="emit('filter-trace', event.traceId!); emit('update:open', false)"
            >
              <Filter class="h-3 w-3" /> 按此链路过滤
            </UiButton>
          </div>
          <div v-else class="mt-1 font-mono text-foreground">-</div>
        </div>
      </div>

      <div>
        <div class="mb-1.5 text-xs font-semibold text-foreground">消息原文</div>
        <pre class="overflow-x-auto whitespace-pre-wrap rounded-lg border border-border bg-muted/40 p-3 font-mono text-xs text-foreground">{{ event.message }}</pre>
      </div>

      <div v-if="event.stackFrames?.length">
        <div class="mb-1.5 text-xs font-semibold text-foreground">结构化调用堆栈</div>
        <StackFramesList :frames="event.stackFrames" />
      </div>

      <div v-else-if="event.stackTrace">
        <div class="mb-1.5 text-xs font-semibold text-rose-500">异常堆栈</div>
        <pre class="overflow-x-auto rounded-lg border border-rose-500/30 bg-[#1a0f14] p-3 font-mono text-xs text-rose-100">{{ event.stackTrace }}</pre>
      </div>

      <div>
        <div class="mb-1.5 text-xs font-semibold text-foreground">完整结构化载荷</div>
        <pre class="max-h-96 overflow-auto rounded-lg border border-border bg-muted/40 p-3 font-mono text-xs text-foreground">{{ prettyJson }}</pre>
      </div>
    </div>
  </UiSheet>
</template>
