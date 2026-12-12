<script setup lang="ts">
import { defineAsyncComponent, onBeforeUnmount, onMounted, ref, watch } from 'vue';
import {
  LayoutDashboard,
  Bug,
  TerminalSquare,
  FolderKanban,
  SlidersHorizontal,
  Sparkles,
  Loader2,
  Sun,
  Moon,
  Search,
  PanelLeftClose,
  PanelLeftOpen,
  Menu,
  X,
  Radio,
  Lock,
  LogOut
} from 'lucide-vue-next';
import { api, type ProjectInfo } from '@/api';
import { useToast } from '@/composables/useToast';
import { useTheme } from '@/composables/useTheme';
import type { CommandAction } from '@/components/CommandPalette.vue';

const OverviewView = defineAsyncComponent(() => import('@/views/OverviewView.vue'));
const IssuesView = defineAsyncComponent(() => import('@/views/IssuesView.vue'));
const LogsView = defineAsyncComponent(() => import('@/views/LogsView.vue'));
const ProjectsView = defineAsyncComponent(() => import('@/views/ProjectsView.vue'));
const SettingsView = defineAsyncComponent(() => import('@/views/SettingsView.vue'));
const CommandPalette = defineAsyncComponent(() => import('@/components/CommandPalette.vue'));

type NavKey = 'overview' | 'issues' | 'logs' | 'projects' | 'settings';
const validTabs = new Set<NavKey>(['overview', 'issues', 'logs', 'projects', 'settings']);

const toast = useToast();
const { theme, toggleTheme } = useTheme();

// Optional admin auth state
const authChecked = ref(false);
const authRequired = ref(false);
const authenticated = ref(true);
const loginPassword = ref('');
const loginError = ref('');
const loggingIn = ref(false);

const activeTab = ref<NavKey>('overview');
const sidebarCollapsed = ref(false);
const mobileDrawerOpen = ref(false);
const commandOpen = ref(false);

const projects = ref<ProjectInfo[]>([]);
const selectedProjectId = ref<string>('');
const selectedIssueId = ref<string>('');
const selectedTraceId = ref<string>('');
const initialLogMinLevel = ref<string>('');
const initialLogSearch = ref<string>('');
const refreshTrigger = ref(0);
const simulating = ref(false);

const navItems: { key: NavKey; label: string; icon: unknown }[] = [
  { key: 'overview', label: '总览仪表盘', icon: LayoutDashboard },
  { key: 'issues', label: '异常聚合中心', icon: Bug },
  { key: 'logs', label: '日志与实时流', icon: TerminalSquare },
  { key: 'projects', label: '项目与接入向导', icon: FolderKanban },
  { key: 'settings', label: '告警与存储引擎', icon: SlidersHorizontal }
];

const pageTitles: Record<NavKey, { title: string; subtitle: string }> = {
  overview: { title: '总览仪表盘', subtitle: '全栈日志吞吐、异常热点分布与多引擎实时遥测' },
  issues: { title: '异常聚合中心', subtitle: '智能堆栈指纹去重、SourceMap 源码还原、批量分诊与 Trace 瀑布' },
  logs: { title: '日志检索与实时流', subtitle: 'FTS5 全文检索、分页导出与毫秒级 SSE Live Tail 终端' },
  projects: { title: '项目管理与接入向导', subtitle: 'API Key 轮换管理、多语言 SDK 与 MCP 协议接入向导' },
  settings: { title: '告警与存储引擎', subtitle: '可视化数据流拓扑、五大数据库一键部署与多通道告警开关' }
};

function readStateFromUrl() {
  if (typeof window === 'undefined') return;
  const sp = new URLSearchParams(window.location.search);
  const tab = sp.get('tab') as NavKey | null;
  activeTab.value = tab && validTabs.has(tab) ? tab : 'overview';
  selectedProjectId.value = sp.get('projectId') ?? '';
  selectedIssueId.value = sp.get('issueId') ?? '';
  selectedTraceId.value = sp.get('traceId') ?? '';
  initialLogMinLevel.value = sp.get('minLevel') ?? '';
}

function syncUrl(replace = false) {
  if (typeof window === 'undefined') return;
  const sp = new URLSearchParams();
  if (activeTab.value !== 'overview') sp.set('tab', activeTab.value);
  if (selectedProjectId.value) sp.set('projectId', selectedProjectId.value);
  if (activeTab.value === 'issues' && selectedIssueId.value) sp.set('issueId', selectedIssueId.value);
  if (activeTab.value === 'logs' && selectedTraceId.value) sp.set('traceId', selectedTraceId.value);
  if (activeTab.value === 'logs' && initialLogMinLevel.value) sp.set('minLevel', initialLogMinLevel.value);

  const query = sp.toString();
  const nextUrl = `${window.location.pathname}${query ? `?${query}` : ''}`;
  if (nextUrl === `${window.location.pathname}${window.location.search}`) return;
  if (replace) window.history.replaceState(null, '', nextUrl);
  else window.history.pushState(null, '', nextUrl);
}

async function checkAuthAndBoot() {
  try {
    const st = await api.getAuthStatus();
    authRequired.value = st.authRequired;
    authenticated.value = st.authenticated;
  } catch {
    authRequired.value = false;
    authenticated.value = true;
  } finally {
    authChecked.value = true;
  }

  if (authenticated.value) {
    await loadProjects();
  }
}

async function submitLogin() {
  if (!loginPassword.value) {
    loginError.value = '请输入管理员密码';
    return;
  }
  loggingIn.value = true;
  loginError.value = '';
  try {
    await api.login(loginPassword.value);
    authenticated.value = true;
    loginPassword.value = '';
    toast.success('管理员身份验证通过');
    await loadProjects();
  } catch {
    loginError.value = '密码错误，请重试';
  } finally {
    loggingIn.value = false;
  }
}

async function handleLogout() {
  await api.logout();
  authenticated.value = false;
  toast.info('已退出管理员会话');
}

async function loadProjects() {
  try {
    projects.value = await api.getProjects();
  } catch {
    // Ignore transient error
  }
}

async function simulateTraffic() {
  if (simulating.value) return;
  simulating.value = true;
  try {
    const res = await api.simulateDemoTraffic(selectedProjectId.value || undefined, 36);
    refreshTrigger.value++;
    toast.success(`已注入 ${res.simulated} 条全栈仿真日志与异常（含 PII 脱敏与 Trace 链路）`);
  } catch (err) {
    toast.error(`模拟流量失败: ${err instanceof Error ? err.message : String(err)}`);
  } finally {
    simulating.value = false;
  }
}

function navigateTo(tab: NavKey) {
  activeTab.value = tab;
  mobileDrawerOpen.value = false;
  syncUrl(false);
}

function openIssue(issueId: string) {
  selectedIssueId.value = issueId;
  activeTab.value = 'issues';
  mobileDrawerOpen.value = false;
  syncUrl(false);
}

function handleIssueSelected(issueId: string) {
  selectedIssueId.value = issueId;
  syncUrl(true);
}

function jumpTrace(traceId: string) {
  selectedTraceId.value = traceId;
  initialLogMinLevel.value = '';
  initialLogSearch.value = '';
  activeTab.value = 'logs';
  mobileDrawerOpen.value = false;
  syncUrl(false);
}

function jumpLogs(minLevel?: string) {
  selectedTraceId.value = '';
  initialLogSearch.value = '';
  initialLogMinLevel.value = minLevel ?? '';
  activeTab.value = 'logs';
  mobileDrawerOpen.value = false;
  syncUrl(false);
}

function handleCommand(action: CommandAction) {
  if (action.type === 'nav') {
    navigateTo(action.target);
  } else if (action.type === 'simulate') {
    simulateTraffic();
  } else if (action.type === 'toggle-theme') {
    toggleTheme();
  } else if (action.type === 'log-search') {
    initialLogSearch.value = action.query;
    selectedTraceId.value = '';
    initialLogMinLevel.value = '';
    navigateTo('logs');
  }
}

function onGlobalKeydown(e: KeyboardEvent) {
  if (!authenticated.value) return;
  if ((e.metaKey || e.ctrlKey) && e.key.toLowerCase() === 'k') {
    e.preventDefault();
    commandOpen.value = !commandOpen.value;
  }
}

watch(selectedProjectId, () => syncUrl(true));

onMounted(() => {
  readStateFromUrl();
  checkAuthAndBoot();
  window.addEventListener('keydown', onGlobalKeydown);
  window.addEventListener('popstate', readStateFromUrl);
});

onBeforeUnmount(() => {
  window.removeEventListener('keydown', onGlobalKeydown);
  window.removeEventListener('popstate', readStateFromUrl);
});
</script>

<template>
  <!-- Optional Admin Auth Gate (only shown when SUNLOG_ADMIN_PASSWORD is configured) -->
  <div
    v-if="authChecked && authRequired && !authenticated"
    class="flex min-h-screen items-center justify-center p-4"
    style="background: var(--bg-canvas); color: var(--text-primary)"
  >
    <form
      class="sun-panel sun-enter w-full max-w-sm space-y-5 p-6"
      @submit.prevent="submitLogin"
    >
      <div class="flex items-center gap-3">
        <div
          class="flex h-10 w-10 items-center justify-center rounded-xl border"
          style="background: var(--brand-soft); border-color: var(--brand-border); color: var(--brand-primary)"
        >
          <Lock class="h-5 w-5" aria-hidden="true" />
        </div>
        <div>
          <h1 class="text-base font-bold" style="color: var(--text-primary)">SunLog 管理控制台</h1>
          <p class="text-xs" style="color: var(--text-muted)">已启用生产鉴权门禁，请输入管理员密码</p>
        </div>
      </div>

      <div class="space-y-1.5">
        <label for="admin-pwd" class="block text-xs font-medium" style="color: var(--text-secondary)">管理员密码</label>
        <input
          id="admin-pwd"
          v-model="loginPassword"
          type="password"
          autocomplete="current-password"
          placeholder="输入 SUNLOG_ADMIN_PASSWORD"
          class="sun-input w-full px-3 py-2.5 text-sm"
        />
        <p v-if="loginError" class="text-xs font-medium" style="color: var(--status-error)">{{ loginError }}</p>
      </div>

      <button type="submit" class="sun-btn-primary w-full py-2.5 text-sm" :disabled="loggingIn">
        {{ loggingIn ? '正在验证…' : '登录控制台' }}
      </button>
    </form>
  </div>

  <!-- Main SunLog Workbench -->
  <div v-else class="flex min-h-screen" style="background: var(--bg-canvas); color: var(--text-primary)">
    <!-- Mobile Drawer Scrim -->
    <div
      v-if="mobileDrawerOpen"
      class="fixed inset-0 z-40 lg:hidden"
      style="background: var(--bg-scrim); backdrop-filter: blur(4px)"
      @click="mobileDrawerOpen = false"
    />

    <!-- Desktop Collapsible Sidebar + Mobile Slide-Out Drawer -->
    <aside
      class="fixed inset-y-0 left-0 z-50 flex flex-col border-r transition-all duration-200 lg:sticky lg:top-0 lg:h-screen lg:translate-x-0"
      :class="[
        mobileDrawerOpen ? 'translate-x-0' : '-translate-x-full',
        sidebarCollapsed ? 'lg:w-[74px]' : 'w-64 lg:w-60'
      ]"
      style="background: var(--bg-sidebar); border-color: var(--border-subtle)"
      aria-label="主导航侧边栏"
    >
      <!-- Brand Header -->
      <div
        class="flex h-14 items-center justify-between gap-2 border-b px-4"
        style="border-color: var(--border-subtle)"
      >
        <div class="flex min-w-0 items-center gap-2.5">
          <div
            class="flex h-8 w-8 shrink-0 items-center justify-center rounded-xl border"
            style="background: var(--brand-soft); border-color: var(--brand-border)"
          >
            <svg viewBox="0 0 24 24" class="h-4 w-4" aria-hidden="true">
              <circle cx="12" cy="12" r="7" fill="none" stroke="var(--brand-primary)" stroke-width="2.4" />
              <circle cx="12" cy="12" r="2.8" fill="var(--status-live)" />
            </svg>
          </div>
          <div v-if="!sidebarCollapsed" class="min-w-0">
            <div class="flex items-center gap-1.5">
              <span class="font-mono text-sm font-bold tracking-tight" style="color: var(--text-primary)">SunLog</span>
              <span
                class="rounded px-1.5 py-0.5 font-mono text-[10px] font-semibold"
                style="background: var(--brand-soft); color: var(--brand-primary)"
              >
                v1.0
              </span>
            </div>
            <div class="truncate text-[10px]" style="color: var(--text-subtle)">Observability Platform</div>
          </div>
        </div>

        <button
          type="button"
          class="hidden h-7 w-7 items-center justify-center rounded-lg transition lg:inline-flex"
          style="color: var(--text-muted)"
          :aria-label="sidebarCollapsed ? '展开导航栏' : '折叠导航栏'"
          @click="sidebarCollapsed = !sidebarCollapsed"
        >
          <PanelLeftOpen v-if="sidebarCollapsed" class="h-4 w-4" aria-hidden="true" />
          <PanelLeftClose v-else class="h-4 w-4" aria-hidden="true" />
        </button>

        <button
          type="button"
          class="inline-flex h-8 w-8 items-center justify-center rounded-lg lg:hidden"
          style="color: var(--text-muted)"
          aria-label="关闭菜单"
          @click="mobileDrawerOpen = false"
        >
          <X class="h-4 w-4" aria-hidden="true" />
        </button>
      </div>

      <!-- Project Scope Selector -->
      <div v-if="!sidebarCollapsed" class="px-3.5 pt-3.5 pb-1.5">
        <label
          for="global-project-select"
          class="mb-1.5 block px-1 text-[10px] font-semibold uppercase tracking-wider"
          style="color: var(--text-subtle)"
        >
          项目作用域
        </label>
        <select
          id="global-project-select"
          v-model="selectedProjectId"
          class="sun-input w-full px-2.5 py-2 text-xs font-medium"
        >
          <option value="">全部项目（全局视图）</option>
          <option v-for="p in projects" :key="p.id" :value="p.id">
            {{ p.name }}
          </option>
        </select>
      </div>

      <!-- Navigation List -->
      <nav class="flex-1 space-y-1 px-2.5 py-3" aria-label="功能导航">
        <button
          v-for="item in navItems"
          :key="item.key"
          type="button"
          class="group flex w-full items-center gap-2.5 rounded-xl px-3 py-2.5 text-xs font-medium transition"
          :class="sidebarCollapsed ? 'justify-center px-0' : ''"
          :style="
            activeTab === item.key
              ? { background: 'var(--brand-soft)', color: 'var(--brand-primary)', boxShadow: 'inset 0 0 0 1px var(--brand-border)' }
              : { color: 'var(--text-secondary)' }
          "
          :title="sidebarCollapsed ? item.label : undefined"
          :aria-current="activeTab === item.key ? 'page' : undefined"
          @click="navigateTo(item.key)"
        >
          <component :is="item.icon" class="h-4 w-4 shrink-0" aria-hidden="true" />
          <span v-if="!sidebarCollapsed" class="truncate">{{ item.label }}</span>
        </button>
      </nav>

      <!-- Live Telemetry & MCP Status Footer -->
      <div
        v-if="!sidebarCollapsed"
        class="border-t p-3.5 text-[11px] space-y-2"
        style="border-color: var(--border-subtle)"
      >
        <div class="sun-inset flex items-center justify-between px-2.5 py-2">
          <div class="flex items-center gap-1.5">
            <span class="relative flex h-2 w-2" aria-hidden="true">
              <span
                class="absolute inline-flex h-full w-full animate-ping rounded-full opacity-75"
                style="background: var(--status-live)"
              />
              <span
                class="relative inline-flex h-2 w-2 rounded-full"
                style="background: var(--status-live)"
              />
            </span>
            <span class="font-medium" style="color: var(--text-secondary)">MCP 服务</span>
          </div>
          <span class="font-mono font-semibold" style="color: var(--status-live)">/mcp</span>
        </div>
        <div class="flex items-center justify-between px-1" style="color: var(--text-subtle)">
          <span>协议兼容</span>
          <span class="font-mono">SDK · OTLP · CLEF</span>
        </div>
        <button
          v-if="authRequired"
          type="button"
          class="sun-btn-secondary flex w-full items-center justify-center gap-1.5 py-1.5 text-[11px]"
          @click="handleLogout"
        >
          <LogOut class="h-3 w-3" aria-hidden="true" />
          退出管理员登录
        </button>
      </div>
    </aside>

    <!-- Main Workspace Column -->
    <div class="flex min-w-0 flex-1 flex-col">
      <!-- Sticky Frosted Glass Top Bar -->
      <header
        class="sticky top-0 z-30 flex h-14 items-center justify-between gap-3 border-b px-4 backdrop-blur-md sm:px-6"
        style="background: var(--bg-glass); border-color: var(--border-subtle)"
      >
        <div class="flex min-w-0 items-center gap-3">
          <button
            type="button"
            class="sun-btn-secondary inline-flex h-9 w-9 shrink-0 items-center justify-center lg:hidden"
            aria-label="打开导航菜单"
            @click="mobileDrawerOpen = true"
          >
            <Menu class="h-4 w-4" aria-hidden="true" />
          </button>

          <div class="min-w-0">
            <h1 class="truncate text-sm font-bold sm:text-base" style="color: var(--text-primary)">
              {{ pageTitles[activeTab].title }}
            </h1>
            <p class="hidden truncate text-[11px] md:block" style="color: var(--text-muted)">
              {{ pageTitles[activeTab].subtitle }}
            </p>
          </div>
        </div>

        <div class="flex shrink-0 items-center gap-2">
          <!-- Command Palette Trigger -->
          <button
            type="button"
            class="sun-btn-secondary hidden h-9 items-center gap-2 px-3 text-xs sm:inline-flex"
            aria-label="打开全局命令面板"
            @click="commandOpen = true"
          >
            <Search class="h-3.5 w-3.5" style="color: var(--text-muted)" aria-hidden="true" />
            <span style="color: var(--text-muted)">命令 / 全文查日志</span>
            <kbd
              class="rounded border px-1.5 py-0.5 font-mono text-[10px]"
              style="background: var(--bg-inset); border-color: var(--border-subtle); color: var(--text-subtle)"
            >
              Ctrl K
            </kbd>
          </button>

          <!-- Live Tail Quick Jump -->
          <button
            type="button"
            class="sun-btn-secondary hidden h-9 items-center gap-1.5 px-2.5 text-xs xl:inline-flex"
            aria-label="前往实时日志流"
            @click="navigateTo('logs')"
          >
            <Radio class="h-3.5 w-3.5" style="color: var(--status-live)" aria-hidden="true" />
            <span>Live Tail</span>
          </button>

          <!-- Light / Dark Theme Switcher -->
          <button
            type="button"
            class="sun-btn-secondary inline-flex h-9 w-9 items-center justify-center"
            :aria-label="theme === 'dark' ? '切换为明亮日间模式' : '切换为深邃暗夜模式'"
            :title="theme === 'dark' ? '切换为明亮模式' : '切换为暗夜模式'"
            @click="toggleTheme"
          >
            <Sun v-if="theme === 'dark'" class="h-4 w-4" style="color: var(--brand-primary)" aria-hidden="true" />
            <Moon v-else class="h-4 w-4" style="color: var(--text-secondary)" aria-hidden="true" />
          </button>

          <!-- Primary Action -->
          <button
            type="button"
            class="sun-btn-primary inline-flex h-9 items-center gap-1.5 px-3.5 text-xs shadow-sm"
            :disabled="simulating"
            @click="simulateTraffic"
          >
            <Loader2 v-if="simulating" class="h-3.5 w-3.5 animate-spin" aria-hidden="true" />
            <Sparkles v-else class="h-3.5 w-3.5" aria-hidden="true" />
            <span>模拟生产流量</span>
          </button>
        </div>
      </header>

      <!-- Main Viewport -->
      <main class="mx-auto w-full max-w-[1600px] flex-1 p-4 sm:p-6">
        <OverviewView
          v-if="activeTab === 'overview'"
          :project-id="selectedProjectId"
          :refresh-trigger="refreshTrigger"
          @open-issue="openIssue"
          @jump-logs="jumpLogs"
          @simulate="simulateTraffic"
        />
        <IssuesView
          v-else-if="activeTab === 'issues'"
          :project-id="selectedProjectId"
          :initial-issue-id="selectedIssueId"
          :refresh-trigger="refreshTrigger"
          @issue-selected="handleIssueSelected"
          @jump-trace="jumpTrace"
        />
        <LogsView
          v-else-if="activeTab === 'logs'"
          :project-id="selectedProjectId"
          :initial-trace-id="selectedTraceId"
          :initial-min-level="initialLogMinLevel"
          :initial-search="initialLogSearch"
          :refresh-trigger="refreshTrigger"
        />
        <ProjectsView
          v-else-if="activeTab === 'projects'"
          @projects-changed="loadProjects"
        />
        <SettingsView v-else />
      </main>
    </div>

    <!-- Global Command Palette -->
    <CommandPalette
      :open="commandOpen"
      :is-dark="theme === 'dark'"
      @close="commandOpen = false"
      @execute="handleCommand"
    />

    <!-- Accessible Live Toast Region -->
    <div
      class="pointer-events-none fixed right-4 bottom-4 z-50 flex flex-col gap-2"
      role="status"
      aria-live="polite"
      aria-atomic="true"
    >
      <div
        v-for="t in toast.toasts.value"
        :key="t.id"
        class="sun-enter pointer-events-auto max-w-sm rounded-xl border px-4 py-2.5 text-xs font-medium backdrop-blur-md"
        :style="
          t.type === 'error'
            ? { background: 'var(--bg-surface)', borderColor: 'var(--status-error-border)', color: 'var(--status-error)', boxShadow: 'var(--shadow-overlay)' }
            : t.type === 'success'
              ? { background: 'var(--bg-surface)', borderColor: 'var(--status-live-border)', color: 'var(--status-live)', boxShadow: 'var(--shadow-overlay)' }
              : { background: 'var(--bg-surface)', borderColor: 'var(--brand-border)', color: 'var(--brand-primary)', boxShadow: 'var(--shadow-overlay)' }
        "
      >
        {{ t.message }}
      </div>
    </div>
  </div>
</template>
