<script setup lang="ts">
import { computed, nextTick, onBeforeUnmount, onMounted, ref, watch } from 'vue';
import {
  Search,
  LayoutDashboard,
  Bug,
  TerminalSquare,
  FolderKanban,
  SlidersHorizontal,
  Sparkles,
  Sun,
  Moon,
  CornerDownLeft,
  X
} from 'lucide-vue-next';

export type CommandAction =
  | { type: 'nav'; target: 'overview' | 'issues' | 'logs' | 'projects' | 'settings' }
  | { type: 'simulate' }
  | { type: 'toggle-theme' }
  | { type: 'log-search'; query: string };

const props = defineProps<{
  open: boolean;
  isDark: boolean;
}>();

const emit = defineEmits<{
  (e: 'close'): void;
  (e: 'execute', action: CommandAction): void;
}>();

const query = ref('');
const activeIndex = ref(0);
const inputRef = ref<HTMLInputElement | null>(null);

interface CommandItem {
  id: string;
  group: string;
  label: string;
  hint: string;
  icon: unknown;
  action: CommandAction;
}

const baseCommands = computed<CommandItem[]>(() => [
  { id: 'nav-overview', group: '页面跳转', label: '总览仪表盘', hint: '实时吞吐、异常尖峰与服务健康', icon: LayoutDashboard, action: { type: 'nav', target: 'overview' } },
  { id: 'nav-issues', group: '页面跳转', label: '异常聚合中心', hint: '堆栈指纹去重、SourceMap 还原与 Trace 瀑布', icon: Bug, action: { type: 'nav', target: 'issues' } },
  { id: 'nav-logs', group: '页面跳转', label: '日志检索与实时流', hint: 'FTS5 全文检索、导出与 SSE Live Tail', icon: TerminalSquare, action: { type: 'nav', target: 'logs' } },
  { id: 'nav-projects', group: '页面跳转', label: '项目管理与接入向导', hint: '.NET / Vue / SourceMap / OTLP / MCP', icon: FolderKanban, action: { type: 'nav', target: 'projects' } },
  { id: 'nav-settings', group: '页面跳转', label: '告警与存储引擎', hint: '五大数据引擎拓扑与飞书/钉钉告警', icon: SlidersHorizontal, action: { type: 'nav', target: 'settings' } },
  { id: 'act-sim', group: '快捷操作', label: '一键模拟生产流量', hint: '注入 36 条全栈日志、报错与链路样本', icon: Sparkles, action: { type: 'simulate' } },
  {
    id: 'act-theme',
    group: '快捷操作',
    label: props.isDark ? '切换为明亮日间模式' : '切换为深邃暗夜模式',
    hint: '同步切换控制台与 ECharts 主题',
    icon: props.isDark ? Sun : Moon,
    action: { type: 'toggle-theme' }
  }
]);

const filtered = computed<CommandItem[]>(() => {
  const q = query.value.trim().toLowerCase();
  if (!q) return baseCommands.value;
  const matched = baseCommands.value.filter(
    (c) => c.label.toLowerCase().includes(q) || c.hint.toLowerCase().includes(q) || c.group.includes(q)
  );
  return [
    ...matched,
    {
      id: 'fts-run',
      group: '全文检索',
      label: `在日志流中全文检索：「${query.value.trim()}」`,
      hint: '使用 FTS5 Trigram 索引秒级定位相关日志',
      icon: Search,
      action: { type: 'log-search', query: query.value.trim() }
    }
  ];
});

watch(
  () => props.open,
  async (val) => {
    if (val) {
      query.value = '';
      activeIndex.value = 0;
      await nextTick();
      inputRef.value?.focus();
    }
  }
);

watch(filtered, () => {
  activeIndex.value = 0;
});

function runItem(item?: CommandItem) {
  if (!item) return;
  emit('execute', item.action);
  emit('close');
}

function onKeyDown(e: KeyboardEvent) {
  if (!props.open) return;
  if (e.key === 'Escape') {
    e.preventDefault();
    emit('close');
  } else if (e.key === 'ArrowDown') {
    e.preventDefault();
    activeIndex.value = (activeIndex.value + 1) % Math.max(1, filtered.value.length);
  } else if (e.key === 'ArrowUp') {
    e.preventDefault();
    activeIndex.value = (activeIndex.value - 1 + filtered.value.length) % Math.max(1, filtered.value.length);
  } else if (e.key === 'Enter') {
    e.preventDefault();
    runItem(filtered.value[activeIndex.value]);
  }
}

onMounted(() => window.addEventListener('keydown', onKeyDown));
onBeforeUnmount(() => window.removeEventListener('keydown', onKeyDown));
</script>

<template>
  <Teleport to="body">
    <div
      v-if="open"
      class="fixed inset-0 z-50 flex items-start justify-center px-4 pt-[12vh]"
      style="background: var(--bg-scrim); backdrop-filter: blur(6px)"
      role="dialog"
      aria-modal="true"
      aria-label="全局命令面板"
      @click.self="emit('close')"
    >
      <div
        class="sun-enter w-full max-w-xl overflow-hidden rounded-2xl border"
        style="background: var(--bg-surface); border-color: var(--border-default); box-shadow: var(--shadow-overlay)"
      >
        <!-- Input Bar -->
        <div class="flex items-center gap-3 border-b px-4 py-3.5" style="border-color: var(--border-subtle)">
          <Search class="h-4 w-4 shrink-0" style="color: var(--brand-primary)" aria-hidden="true" />
          <input
            ref="inputRef"
            v-model="query"
            type="text"
            placeholder="输入页面名称、命令，或输入关键词全文检索日志（如：skuPrice、超时）…"
            class="w-full bg-transparent text-sm focus:outline-none"
            style="color: var(--text-primary)"
            aria-label="搜索命令或日志"
          />
          <button
            type="button"
            class="rounded-md p-1 transition hover:opacity-80"
            style="color: var(--text-muted)"
            aria-label="关闭命令面板"
            @click="emit('close')"
          >
            <X class="h-4 w-4" aria-hidden="true" />
          </button>
        </div>

        <!-- Results -->
        <div class="max-h-80 overflow-y-auto p-2">
          <button
            v-for="(item, idx) in filtered"
            :key="item.id"
            type="button"
            class="flex w-full items-center justify-between gap-3 rounded-xl px-3 py-2.5 text-left transition"
            :style="
              idx === activeIndex
                ? { background: 'var(--brand-soft)', color: 'var(--text-primary)' }
                : { color: 'var(--text-secondary)' }
            "
            @mouseenter="activeIndex = idx"
            @click="runItem(item)"
          >
            <div class="flex min-w-0 items-center gap-3">
              <div
                class="flex h-8 w-8 shrink-0 items-center justify-center rounded-lg border"
                :style="
                  idx === activeIndex
                    ? { background: 'var(--bg-surface)', borderColor: 'var(--brand-border)', color: 'var(--brand-primary)' }
                    : { background: 'var(--bg-inset)', borderColor: 'var(--border-subtle)', color: 'var(--text-muted)' }
                "
              >
                <component :is="item.icon" class="h-4 w-4" aria-hidden="true" />
              </div>
              <div class="min-w-0">
                <div class="truncate text-xs font-semibold" style="color: var(--text-primary)">{{ item.label }}</div>
                <div class="truncate text-[11px]" style="color: var(--text-muted)">{{ item.hint }}</div>
              </div>
            </div>

            <div class="flex shrink-0 items-center gap-2">
              <span
                class="rounded px-1.5 py-0.5 text-[10px] font-medium"
                style="background: var(--bg-inset); color: var(--text-muted)"
              >
                {{ item.group }}
              </span>
              <CornerDownLeft v-if="idx === activeIndex" class="h-3.5 w-3.5" style="color: var(--brand-primary)" aria-hidden="true" />
            </div>
          </button>
        </div>

        <!-- Footer Shortcuts -->
        <div
          class="flex items-center justify-between border-t px-4 py-2 text-[11px]"
          style="border-color: var(--border-subtle); background: var(--bg-inset); color: var(--text-muted)"
        >
          <div class="flex items-center gap-3">
            <span><kbd class="font-mono font-semibold">↑↓</kbd> 选择</span>
            <span><kbd class="font-mono font-semibold">Enter</kbd> 执行</span>
            <span><kbd class="font-mono font-semibold">Esc</kbd> 关闭</span>
          </div>
          <span class="font-mono">SunLog Quick Command</span>
        </div>
      </div>
    </div>
  </Teleport>
</template>
