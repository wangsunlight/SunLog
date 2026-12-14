<script setup lang="ts">
import { computed, nextTick, onBeforeUnmount, ref, watch } from 'vue';
import {
  Activity,
  Bell,
  Bug,
  CornerDownLeft,
  FolderKanban,
  GitBranch,
  Loader2,
  Moon,
  Plug,
  Search,
  ServerCog,
  Sun,
  Terminal,
  Users
} from 'lucide-vue-next';
import { api, type IssueStack, type ProjectInfo } from '@/api';
import { statusMeta, type BadgeVariant } from '@/lib/meta';
import { useModalEscape } from '@/lib/modalStack';
import UiBadge from '@/components/ui/UiBadge.vue';

type NavKey = 'overview' | 'issues' | 'logs' | 'projects' | 'alerts' | 'users' | 'system';

interface CommandItem {
  id: string;
  group: 'trace' | 'issues' | 'actions' | 'nav' | 'projects';
  title: string;
  subtitle?: string;
  badge?: string;
  badgeVariant?: BadgeVariant;
  icon: typeof Activity;
  run: () => void;
}

const props = defineProps<{
  open: boolean;
  projects: ProjectInfo[];
  selectedProjectId: string;
  isAdmin: boolean;
  theme: 'light' | 'dark';
}>();

const emit = defineEmits<{
  (e: 'update:open', value: boolean): void;
  (e: 'select-nav', tab: NavKey): void;
  (e: 'select-project', projectId: string): void;
  (e: 'open-issue', issueId: string, projectId?: string): void;
  (e: 'jump-trace', traceId: string): void;
  (e: 'open-mcp'): void;
  (e: 'toggle-theme'): void;
}>();

const query = ref('');
const inputRef = ref<HTMLInputElement | null>(null);
const listRef = ref<HTMLDivElement | null>(null);
const activeIndex = ref(0);
const searchingIssues = ref(false);
const matchedIssues = ref<IssueStack[]>([]);
let searchTimer: ReturnType<typeof setTimeout> | null = null;
let searchSeq = 0;

onBeforeUnmount(() => {
  if (searchTimer) {
    clearTimeout(searchTimer);
    searchTimer = null;
  }
});

function close() {
  emit('update:open', false);
}

useModalEscape(() => props.open, close);

const detectedTraceId = computed(() => {
  const raw = query.value.trim();
  if (!raw) return '';
  if (raw.toLowerCase().startsWith('trace:')) {
    return raw.slice(6).trim();
  }
  if (/^[a-f0-9-]{16,64}$/i.test(raw)) {
    return raw;
  }
  return '';
});

const allItems = computed<CommandItem[]>(() => {
  const q = query.value.trim().toLowerCase();
  const items: CommandItem[] = [];

  if (detectedTraceId.value) {
    const tid = detectedTraceId.value;
    items.push({
      id: `trace:${tid}`,
      group: 'trace',
      title: `按 TraceId 追踪完整链路：${tid}`,
      subtitle: '跳转到日志中心并筛选该 TraceId 关联的前后端日志',
      badge: 'Trace',
      badgeVariant: 'violet',
      icon: GitBranch,
      run: () => {
        emit('jump-trace', tid);
        close();
      }
    });
  }

  for (const iss of matchedIssues.value) {
    const meta = statusMeta(iss.status);
    items.push({
      id: `issue:${iss.id}`,
      group: 'issues',
      title: iss.title,
      subtitle: `${iss.serviceName} · ${iss.culprit} · ${iss.totalOccurrences} 次`,
      badge: meta.text,
      badgeVariant: meta.variant,
      icon: Bug,
      run: () => {
        emit('open-issue', iss.id, iss.projectId);
        close();
      }
    });
  }

  const actions: CommandItem[] = [
    {
      id: 'act:mcp',
      group: 'actions',
      title: '配置 MCP 个人凭证（AI 排障接入）',
      subtitle: '复制 Cursor / Claude Code / Antigravity MCP 配置与 10 项工具列表',
      icon: Plug,
      run: () => {
        emit('open-mcp');
        close();
      }
    },
    {
      id: 'act:theme',
      group: 'actions',
      title: props.theme === 'light' ? '切换为暗夜模式' : '切换为明亮模式',
      subtitle: '即时切换控制台界面主题',
      icon: props.theme === 'light' ? Moon : Sun,
      run: () => {
        emit('toggle-theme');
        close();
      }
    }
  ];

  const navs: CommandItem[] = [
    { id: 'nav:overview', group: 'nav', title: '前往：总览仪表盘', subtitle: 'KPI 趋势、流量图与服务异常热点', icon: Activity, run: () => { emit('select-nav', 'overview'); close(); } },
    { id: 'nav:issues', group: 'nav', title: '前往：异常聚合（Issues）', subtitle: '结构化堆栈、团队笔记与状态流转', icon: Bug, run: () => { emit('select-nav', 'issues'); close(); } },
    { id: 'nav:logs', group: 'nav', title: '前往：日志中心（Logs）', subtitle: '全文检索、常用视图与 Live Tail 实时流', icon: Terminal, run: () => { emit('select-nav', 'logs'); close(); } },
    { id: 'nav:projects', group: 'nav', title: '前往：项目管理', subtitle: 'API Key、接入指南与数据保留策略', icon: FolderKanban, run: () => { emit('select-nav', 'projects'); close(); } },
    { id: 'nav:alerts', group: 'nav', title: '前往：告警规则与推送历史', subtitle: '飞书 / 钉钉 / 企微告警与加签审计', icon: Bell, run: () => { emit('select-nav', 'alerts'); close(); } },
    ...(props.isAdmin
      ? [
          { id: 'nav:users', group: 'nav' as const, title: '前往：用户与权限', subtitle: '账号角色与项目 RBAC 隔离', icon: Users, run: () => { emit('select-nav', 'users'); close(); } },
          { id: 'nav:system', group: 'nav' as const, title: '前往：系统运维', subtitle: '存储拓扑、健康探针与深链域名配置', icon: ServerCog, run: () => { emit('select-nav', 'system'); close(); } }
        ]
      : [])
  ];

  const projItems: CommandItem[] = [
    ...(props.isAdmin || props.projects.length > 1
      ? [
          {
            id: 'proj:all',
            group: 'projects' as const,
            title: '切换项目：全部已授权项目',
            subtitle: props.selectedProjectId === '' ? '当前选中' : '查看所有可见项目汇总',
            badge: props.selectedProjectId === '' ? '当前' : undefined,
            badgeVariant: 'blue' as const,
            icon: FolderKanban,
            run: () => {
              emit('select-project', '');
              close();
            }
          }
        ]
      : []),
    ...props.projects.map((p) => ({
      id: `proj:${p.id}`,
      group: 'projects' as const,
      title: `切换项目：${p.name}`,
      subtitle: `${p.id} · ${p.platform}`,
      badge: props.selectedProjectId === p.id ? '当前' : undefined,
      badgeVariant: 'blue' as const,
      icon: FolderKanban,
      run: () => {
        emit('select-project', p.id);
        close();
      }
    }))
  ];

  const matchText = (item: CommandItem) =>
    !q ||
    item.title.toLowerCase().includes(q) ||
    (item.subtitle ?? '').toLowerCase().includes(q) ||
    item.id.toLowerCase().includes(q);

  items.push(...actions.filter(matchText), ...navs.filter(matchText), ...projItems.filter(matchText));
  return items;
});

watch(
  () => props.open,
  async (open) => {
    if (open) {
      query.value = '';
      matchedIssues.value = [];
      activeIndex.value = 0;
      await nextTick();
      inputRef.value?.focus();
    } else if (searchTimer) {
      clearTimeout(searchTimer);
      searchTimer = null;
    }
  }
);

watch(query, (val) => {
  activeIndex.value = 0;
  if (searchTimer) clearTimeout(searchTimer);
  const kw = val.trim();
  if (kw.length < 2 || kw.toLowerCase().startsWith('trace:')) {
    matchedIssues.value = [];
    searchingIssues.value = false;
    return;
  }
  searchingIssues.value = true;
  const seq = ++searchSeq;
  searchTimer = setTimeout(async () => {
    try {
      const res = await api.getIssues({
        projectId: props.selectedProjectId || undefined,
        search: kw,
        pageSize: 6
      });
      if (seq === searchSeq) {
        matchedIssues.value = res.items;
      }
    } catch {
      if (seq === searchSeq) matchedIssues.value = [];
    } finally {
      if (seq === searchSeq) searchingIssues.value = false;
    }
  }, 200);
});

watch(allItems, (list) => {
  if (activeIndex.value >= list.length) {
    activeIndex.value = Math.max(0, list.length - 1);
  }
});

function scrollActiveIntoView() {
  nextTick(() => {
    const el = listRef.value?.querySelector<HTMLElement>(`[data-cmd-idx="${activeIndex.value}"]`);
    el?.scrollIntoView({ block: 'nearest' });
  });
}

function onKeydown(e: KeyboardEvent) {
  if (e.key === 'ArrowDown') {
    e.preventDefault();
    if (allItems.value.length > 0) {
      activeIndex.value = (activeIndex.value + 1) % allItems.value.length;
      scrollActiveIntoView();
    }
  } else if (e.key === 'ArrowUp') {
    e.preventDefault();
    if (allItems.value.length > 0) {
      activeIndex.value = (activeIndex.value - 1 + allItems.value.length) % allItems.value.length;
      scrollActiveIntoView();
    }
  } else if (e.key === 'Enter') {
    const target = allItems.value[activeIndex.value];
    if (target) {
      e.preventDefault();
      target.run();
    }
  }
}

const groupLabels: Record<CommandItem['group'], string> = {
  trace: '链路直达',
  issues: '匹配异常（Issues）',
  actions: '快捷操作',
  nav: '页面导航',
  projects: '切换项目作用域'
};

const groupedItems = computed(() => {
  const order: CommandItem['group'][] = ['trace', 'issues', 'actions', 'nav', 'projects'];
  const groups: Array<{ group: CommandItem['group']; label: string; items: Array<{ item: CommandItem; flatIndex: number }> }> = [];
  let idx = 0;
  for (const g of order) {
    const list = allItems.value.filter((x) => x.group === g);
    if (list.length > 0) {
      groups.push({
        group: g,
        label: groupLabels[g],
        items: list.map((item) => ({ item, flatIndex: idx++ }))
      });
    }
  }
  return groups;
});
</script>

<template>
  <Teleport to="body">
    <Transition name="sun-fade">
      <div
        v-if="open"
        class="fixed inset-0 z-[1300] bg-black/50"
        aria-hidden="true"
        @click="close"
      />
    </Transition>
    <Transition name="sun-fade">
      <div
        v-if="open"
        role="dialog"
        aria-modal="true"
        aria-label="全局命令面板"
        class="fixed inset-x-0 top-[10vh] z-[1310] mx-auto w-[calc(100%-24px)] max-w-xl overflow-hidden rounded-xl border border-border bg-card shadow-2xl"
        @keydown="onKeydown"
      >
        <div class="flex items-center gap-2.5 border-b border-border px-3.5 py-3">
          <Search class="h-4 w-4 shrink-0 text-muted-foreground" />
          <input
            ref="inputRef"
            v-model="query"
            type="text"
            placeholder="搜索异常、切换项目、输入命令，或粘贴 TraceId 直跳链路…"
            class="w-full bg-transparent text-sm text-foreground placeholder:text-muted-foreground focus:outline-none"
          />
          <Loader2 v-if="searchingIssues" class="h-4 w-4 shrink-0 animate-spin text-primary" />
          <kbd class="hidden shrink-0 rounded border border-border bg-muted px-1.5 py-0.5 font-mono text-[10px] text-muted-foreground sm:inline-block">
            ESC
          </kbd>
        </div>

        <div ref="listRef" class="max-h-[58vh] overflow-y-auto p-2">
          <div v-if="groupedItems.length === 0" class="py-10 text-center text-xs text-muted-foreground">
            未找到匹配命令或异常，尝试输入服务名、异常关键字或粘贴 TraceId
          </div>

          <div v-for="grp in groupedItems" :key="grp.group" class="mb-2 last:mb-0">
            <div class="px-2.5 py-1 text-[11px] font-semibold text-muted-foreground">
              {{ grp.label }}
            </div>
            <div class="space-y-0.5">
              <button
                v-for="entry in grp.items"
                :key="entry.item.id"
                :data-cmd-idx="entry.flatIndex"
                type="button"
                class="flex w-full items-center justify-between gap-2.5 rounded-lg px-2.5 py-2 text-left text-xs transition-colors"
                :class="
                  entry.flatIndex === activeIndex
                    ? 'bg-primary/10 text-foreground dark:bg-primary/15'
                    : 'text-foreground hover:bg-muted/60'
                "
                @mouseenter="activeIndex = entry.flatIndex"
                @click="entry.item.run()"
              >
                <div class="flex min-w-0 flex-1 items-center gap-2.5">
                  <component
                    :is="entry.item.icon"
                    class="h-4 w-4 shrink-0"
                    :class="entry.flatIndex === activeIndex ? 'text-primary' : 'text-muted-foreground'"
                  />
                  <div class="min-w-0 flex-1">
                    <div class="truncate font-medium">{{ entry.item.title }}</div>
                    <div v-if="entry.item.subtitle" class="truncate text-[11px] text-muted-foreground">
                      {{ entry.item.subtitle }}
                    </div>
                  </div>
                </div>
                <div class="flex shrink-0 items-center gap-1.5">
                  <UiBadge v-if="entry.item.badge" :variant="entry.item.badgeVariant || 'muted'">
                    {{ entry.item.badge }}
                  </UiBadge>
                  <CornerDownLeft v-if="entry.flatIndex === activeIndex" class="h-3.5 w-3.5 text-primary" />
                </div>
              </button>
            </div>
          </div>
        </div>

        <div class="flex items-center justify-between border-t border-border bg-muted/30 px-3.5 py-2 text-[11px] text-muted-foreground">
          <div class="flex items-center gap-3">
            <span><kbd class="rounded border border-border bg-card px-1 font-mono text-[10px]">↑↓</kbd> 选择</span>
            <span><kbd class="rounded border border-border bg-card px-1 font-mono text-[10px]">↵</kbd> 执行</span>
          </div>
          <span>提示：直接粘贴 TraceId 可一键跳转链路</span>
        </div>
      </div>
    </Transition>
  </Teleport>
</template>
