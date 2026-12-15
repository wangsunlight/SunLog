<script setup lang="ts">
import { computed, defineAsyncComponent, onBeforeUnmount, onMounted, reactive, ref, watch } from 'vue';
import { Toaster, toast } from 'vue-sonner';
import {
  ConfigProvider,
  DropdownMenuContent,
  DropdownMenuItem,
  DropdownMenuLabel,
  DropdownMenuPortal,
  DropdownMenuRoot,
  DropdownMenuSeparator,
  DropdownMenuTrigger
} from 'reka-ui';
import {
  Activity,
  AlertTriangle,
  Bell,
  Bug,
  ChevronDown,
  FolderKanban,
  Info,
  KeyRound,
  Loader2,
  LogOut,
  Menu,
  Moon,
  PanelLeftClose,
  PanelLeftOpen,
  Plug,
  Search,
  ServerCog,
  Sun,
  Terminal,
  Users,
  X
} from 'lucide-vue-next';
import { api, setUnauthorizedHandler, type ProjectInfo, type UserProfile } from '@/api';
import { useTheme } from '@/composables/useTheme';
import { roleMeta, toastError } from '@/lib/meta';
import { useModalEscape } from '@/lib/modalStack';
import LoginView from '@/views/LoginView.vue';
import UiButton from '@/components/ui/UiButton.vue';
import UiBadge from '@/components/ui/UiBadge.vue';
import UiSelect from '@/components/ui/UiSelect.vue';
import UiDialog from '@/components/ui/UiDialog.vue';
import UiInput from '@/components/ui/UiInput.vue';
import McpTokenDialog from '@/components/McpTokenDialog.vue';
import CommandPalette from '@/components/CommandPalette.vue';
import BrandLogo from '@/components/BrandLogo.vue';

const OverviewView = defineAsyncComponent(() => import('@/views/OverviewView.vue'));
const IssuesView = defineAsyncComponent(() => import('@/views/IssuesView.vue'));
const LogsView = defineAsyncComponent(() => import('@/views/LogsView.vue'));
const ProjectsView = defineAsyncComponent(() => import('@/views/ProjectsView.vue'));
const AlertsView = defineAsyncComponent(() => import('@/views/AlertsView.vue'));
const UsersView = defineAsyncComponent(() => import('@/views/UsersView.vue'));
const SystemView = defineAsyncComponent(() => import('@/views/SystemView.vue'));

type NavKey = 'overview' | 'issues' | 'logs' | 'projects' | 'alerts' | 'users' | 'system';
const validTabs = new Set<NavKey>(['overview', 'issues', 'logs', 'projects', 'alerts', 'users', 'system']);

const { theme, toggleTheme } = useTheme();

// Auth & current user
const authChecked = ref(false);
const authRequired = ref(true);
const authenticated = ref(false);
const usingDefaultPassword = ref(false);
const defaultPwdBannerDismissed = ref(false);
const currentUser = ref<UserProfile | null>(null);
let sessionExpiredNotified = false;
const AUTH_SYNC_KEY = 'sunlog-auth-sync';

const isAdmin = computed(() => currentUser.value?.role === 'admin');
const canWrite = computed(() => currentUser.value?.role === 'admin' || currentUser.value?.role === 'developer');
const mustChangePassword = computed(() => Boolean(authenticated.value && currentUser.value?.mustChangePassword));

// Layout & navigation
const collapsed = ref(false);
const mobileNavOpen = ref(false);
const activeTab = ref<NavKey>('overview');
const projects = ref<ProjectInfo[]>([]);
const projectsLoaded = ref(false);
const selectedProjectId = ref<string>('');
const selectedIssueId = ref<string>('');
const selectedTraceId = ref<string>('');
const selectedServiceName = ref<string>('');
const initialLogMinLevel = ref<string>('');
const initialLogEnvironment = ref<string>('');
const hasMcpToken = ref(false);

// Change password, MCP personal token & Cmd+K command palette modals
const pwdModalOpen = ref(false);
const pwdSubmitting = ref(false);
const pwdForm = reactive({ oldPassword: '', newPassword: '', confirmPassword: '' });
const mcpModalOpen = ref(false);
const cmdPaletteOpen = ref(false);
useModalEscape(() => mobileNavOpen.value, () => { mobileNavOpen.value = false; });

const navItems = computed(() => {
  const base: { key: NavKey; label: string; icon: typeof Activity }[] = [
    { key: 'overview', label: '总览仪表盘', icon: Activity },
    { key: 'issues', label: '异常聚合', icon: Bug },
    { key: 'logs', label: '日志中心', icon: Terminal },
    { key: 'projects', label: '项目管理', icon: FolderKanban },
    { key: 'alerts', label: '告警规则', icon: Bell }
  ];
  if (isAdmin.value) {
    base.push({ key: 'users', label: '用户与权限', icon: Users });
    base.push({ key: 'system', label: '系统运维', icon: ServerCog });
  }
  return base;
});

const projectOptions = computed(() => {
  if (!isAdmin.value && projects.value.length === 0) {
    return [{ label: '暂未分配项目', value: '' }];
  }
  if (!isAdmin.value && projects.value.length === 1) {
    return [{ label: projects.value[0].name, value: projects.value[0].id }];
  }
  const allLabel = isAdmin.value ? '全部项目（全局视图）' : `全部已授权项目 (${projects.value.length})`;
  return [
    { label: allLabel, value: '' },
    ...projects.value.map((p) => ({ label: p.name, value: p.id }))
  ];
});

function enforceTabAccess() {
  if (!currentUser.value) return;
  if ((activeTab.value === 'users' || activeTab.value === 'system') && !isAdmin.value) {
    activeTab.value = 'overview';
    syncUrl(true);
  }
}

function readStateFromUrl() {
  if (typeof window === 'undefined') return;
  const sp = new URLSearchParams(window.location.search);
  const tab = sp.get('tab') as NavKey | null;
  activeTab.value = tab && validTabs.has(tab) ? tab : 'overview';
  selectedProjectId.value = sp.get('projectId') ?? '';
  selectedIssueId.value = sp.get('issueId') ?? '';
  selectedTraceId.value = sp.get('traceId') ?? '';
  selectedServiceName.value = sp.get('service') ?? '';
  initialLogMinLevel.value = sp.get('minLevel') ?? '';
  initialLogEnvironment.value = sp.get('env') ?? '';
  if (authenticated.value) enforceTabAccess();
}

function syncUrl(replace = false, syncLogProps = false) {
  if (typeof window === 'undefined') return;
  const sp = new URLSearchParams(activeTab.value === 'logs' ? window.location.search : '');
  if (activeTab.value !== 'overview') sp.set('tab', activeTab.value);
  else sp.delete('tab');
  if (selectedProjectId.value) sp.set('projectId', selectedProjectId.value);
  else sp.delete('projectId');
  if (activeTab.value === 'issues' && selectedIssueId.value) sp.set('issueId', selectedIssueId.value);
  else sp.delete('issueId');
  if (activeTab.value === 'logs' && syncLogProps) {
    if (selectedTraceId.value) sp.set('traceId', selectedTraceId.value);
    else sp.delete('traceId');
    if (selectedServiceName.value) sp.set('service', selectedServiceName.value);
    else sp.delete('service');
    if (initialLogMinLevel.value) sp.set('minLevel', initialLogMinLevel.value);
    else sp.delete('minLevel');
    if (initialLogEnvironment.value) sp.set('env', initialLogEnvironment.value);
    else sp.delete('env');
  }
  const q = sp.toString();
  const next = `${window.location.pathname}${q ? `?${q}` : ''}`;
  if (next === `${window.location.pathname}${window.location.search}`) return;
  if (replace) window.history.replaceState(null, '', next);
  else window.history.pushState(null, '', next);
}

async function loadMcpStatus() {
  try {
    const st = await api.getMcpToken();
    hasMcpToken.value = Boolean(st.hasToken);
  } catch {
    hasMcpToken.value = false;
  }
}

async function loadProjects() {
  try {
    projects.value = await api.getProjects();
    projectsLoaded.value = true;
    if (selectedProjectId.value && !projects.value.some((p) => p.id === selectedProjectId.value)) {
      selectedProjectId.value = '';
    }
    if (!isAdmin.value && projects.value.length === 1 && !selectedProjectId.value) {
      selectedProjectId.value = projects.value[0].id;
    }
  } catch {
    projects.value = [];
  }
}

function broadcastAuthSync(action: 'login' | 'logout') {
  try {
    localStorage.setItem(AUTH_SYNC_KEY, `${action}:${Date.now()}`);
  } catch {
    // ignore storage errors
  }
}

function closeAllShellOverlays() {
  mobileNavOpen.value = false;
  pwdModalOpen.value = false;
  mcpModalOpen.value = false;
  cmdPaletteOpen.value = false;
}

async function checkAuth() {
  try {
    const st = await api.getAuthStatus();
    authRequired.value = st.authRequired;
    currentUser.value = st.user ?? null;
    usingDefaultPassword.value = Boolean(st.usingDefaultPassword);
    if (st.authenticated) {
      enforceTabAccess();
      if (!st.user?.mustChangePassword) {
        await Promise.all([loadProjects(), loadMcpStatus()]);
      }
      authenticated.value = true;
      sessionExpiredNotified = false;
    } else {
      authenticated.value = false;
      hasMcpToken.value = false;
      closeAllShellOverlays();
    }
  } catch {
    authenticated.value = false;
    currentUser.value = null;
    usingDefaultPassword.value = false;
    closeAllShellOverlays();
  } finally {
    authChecked.value = true;
  }
}

async function onLoggedIn(payload: { user: UserProfile; usingDefaultPassword?: boolean }) {
  currentUser.value = payload.user;
  usingDefaultPassword.value = Boolean(payload.usingDefaultPassword);
  defaultPwdBannerDismissed.value = false;
  sessionExpiredNotified = false;
  enforceTabAccess();
  // Load & validate authorized projects BEFORE mounting workspace views (skip if forced password change required first)
  if (!payload.user.mustChangePassword) {
    await Promise.all([loadProjects(), loadMcpStatus()]);
  }
  authenticated.value = true;
  broadcastAuthSync('login');
  if (payload.user.mustChangePassword) {
    toast.info('首次登录或密码已重置，请先修改您的登录密码');
  } else {
    toast.success(`欢迎回来，${payload.user.displayName || payload.user.username}`);
  }
}

function resetWorkspaceState() {
  authenticated.value = false;
  currentUser.value = null;
  usingDefaultPassword.value = false;
  projects.value = [];
  projectsLoaded.value = false;
  selectedProjectId.value = '';
  selectedIssueId.value = '';
  selectedTraceId.value = '';
  selectedServiceName.value = '';
  initialLogMinLevel.value = '';
  initialLogEnvironment.value = '';
  hasMcpToken.value = false;
  activeTab.value = 'overview';
  closeAllShellOverlays();
}

async function handleLogout() {
  try {
    await api.logout();
  } catch {
    // Clear local state regardless of network failure
  } finally {
    resetWorkspaceState();
    syncUrl(true);
    broadcastAuthSync('logout');
    toast.info('已安全退出登录');
  }
}

async function submitChangePassword() {
  if (pwdSubmitting.value) return;
  if (!pwdForm.oldPassword || !pwdForm.newPassword) {
    toast.warning('请填写当前密码与新密码');
    return;
  }
  if (pwdForm.newPassword.length < 6) {
    toast.warning('新密码长度不能少于 6 位');
    return;
  }
  if (pwdForm.newPassword !== pwdForm.confirmPassword) {
    toast.warning('两次输入的新密码不一致');
    return;
  }
  pwdSubmitting.value = true;
  try {
    const wasForced = mustChangePassword.value;
    const res = await api.changePassword(pwdForm.oldPassword, pwdForm.newPassword);
    usingDefaultPassword.value = false;
    if (res.user) {
      currentUser.value = res.user;
    } else if (currentUser.value) {
      currentUser.value = { ...currentUser.value, mustChangePassword: false };
    }
    pwdForm.oldPassword = '';
    pwdForm.newPassword = '';
    pwdForm.confirmPassword = '';
    pwdModalOpen.value = false;
    if (wasForced) {
      await Promise.all([loadProjects(), loadMcpStatus()]);
      toast.success('密码修改成功，欢迎进入 SunLog');
    } else {
      toast.success('密码修改成功，历史设备会话已自动失效');
    }
  } catch (err) {
    toastError(err, '修改密码失败');
  } finally {
    pwdSubmitting.value = false;
  }
}

function selectNav(key: NavKey) {
  if ((key === 'users' || key === 'system') && !isAdmin.value) return;
  if (key === 'logs') {
    selectedTraceId.value = '';
    selectedServiceName.value = '';
    initialLogMinLevel.value = '';
    initialLogEnvironment.value = '';
  }
  activeTab.value = key;
  mobileNavOpen.value = false;
  syncUrl(false, key === 'logs');
}

function onGlobalKeydown(e: KeyboardEvent) {
  if (!authenticated.value || mustChangePassword.value) return;
  if ((e.metaKey || e.ctrlKey) && e.key.toLowerCase() === 'k') {
    e.preventDefault();
    cmdPaletteOpen.value = !cmdPaletteOpen.value;
  }
}

function openIssue(issueId: string, projectId?: string) {
  if (projectId && projects.value.some((p) => p.id === projectId)) {
    selectedProjectId.value = projectId;
  }
  selectedIssueId.value = issueId;
  activeTab.value = 'issues';
  syncUrl(false);
}

function handleIssueSelected(issueId: string) {
  selectedIssueId.value = issueId;
  syncUrl(true);
}

function jumpTrace(traceId: string) {
  selectedTraceId.value = traceId;
  selectedServiceName.value = '';
  initialLogMinLevel.value = '';
  initialLogEnvironment.value = '';
  activeTab.value = 'logs';
  syncUrl(false, true);
}

function jumpLogs(minLevel?: string, serviceName?: string, environment?: string) {
  selectedTraceId.value = '';
  selectedServiceName.value = serviceName ?? '';
  initialLogMinLevel.value = minLevel ?? '';
  initialLogEnvironment.value = environment ?? '';
  activeTab.value = 'logs';
  syncUrl(false, true);
}

function jumpLogField(field: 'service' | 'env' | 'release' | 'userId', value: string) {
  if (field === 'service') {
    jumpLogs(undefined, value, undefined);
    return;
  }
  if (field === 'env') {
    jumpLogs(undefined, undefined, value);
    return;
  }
  selectedTraceId.value = '';
  selectedServiceName.value = '';
  initialLogMinLevel.value = '';
  initialLogEnvironment.value = '';
  activeTab.value = 'logs';
  if (typeof window !== 'undefined') {
    const sp = new URLSearchParams();
    sp.set('tab', 'logs');
    if (selectedProjectId.value) sp.set('projectId', selectedProjectId.value);
    sp.set(field, value);
    window.history.pushState(null, '', `${window.location.pathname}?${sp.toString()}`);
  }
}

function clearLogUrlFilters() {
  selectedTraceId.value = '';
  selectedServiceName.value = '';
  initialLogMinLevel.value = '';
  initialLogEnvironment.value = '';
  if (typeof window !== 'undefined') {
    const sp = new URLSearchParams();
    sp.set('tab', 'logs');
    if (selectedProjectId.value) sp.set('projectId', selectedProjectId.value);
    window.history.replaceState(null, '', `${window.location.pathname}?${sp.toString()}`);
  }
}

function onStorageSync(ev: StorageEvent) {
  if (ev.key !== AUTH_SYNC_KEY) return;
  checkAuth();
}

function handleSelfProfileUpdated(updated: UserProfile) {
  if (currentUser.value && currentUser.value.id === updated.id) {
    currentUser.value = updated;
  }
}

watch(selectedProjectId, () => syncUrl(true));
watch([isAdmin, activeTab], enforceTabAccess);
watch(pwdModalOpen, (open) => {
  if (!open) {
    pwdForm.oldPassword = '';
    pwdForm.newPassword = '';
    pwdForm.confirmPassword = '';
  }
});

onMounted(() => {
  setUnauthorizedHandler(() => {
    const wasAuth = authenticated.value;
    resetWorkspaceState();
    if (wasAuth && !sessionExpiredNotified) {
      sessionExpiredNotified = true;
      toast.warning('登录会话已过期或已被管理员吊销，请重新登录');
    }
  });
  readStateFromUrl();
  checkAuth();
  window.addEventListener('popstate', readStateFromUrl);
  window.addEventListener('storage', onStorageSync);
  window.addEventListener('keydown', onGlobalKeydown);
});

onBeforeUnmount(() => {
  window.removeEventListener('popstate', readStateFromUrl);
  window.removeEventListener('storage', onStorageSync);
  window.removeEventListener('keydown', onGlobalKeydown);
});
</script>

<template>
  <ConfigProvider :scroll-body="false">
  <Toaster :theme="theme" position="top-center" rich-colors />

  <!-- Initial Auth Check Spinner -->
  <div v-if="!authChecked" class="flex min-h-screen flex-col items-center justify-center gap-3 bg-background">
    <Loader2 class="h-6 w-6 animate-spin text-primary" />
    <span class="text-xs text-muted-foreground">正在初始化 SunLog…</span>
  </div>

  <!-- Unauthenticated Login Page -->
  <LoginView v-else-if="!authenticated" @logged-in="onLoggedIn" />

  <!-- Mandatory First-Login / Password-Reset Change Gate -->
  <div v-else-if="mustChangePassword" class="flex min-h-screen items-center justify-center bg-background p-4">
    <div class="w-full max-w-md rounded-2xl border border-border bg-card p-6 shadow-xl space-y-4">
      <div class="space-y-1">
        <div class="flex items-center gap-2">
          <KeyRound class="h-5 w-5 text-primary" />
          <h1 class="text-base font-bold text-foreground">首次登录安全验证：请修改登录密码</h1>
        </div>
        <p class="text-xs text-muted-foreground">
          您的账号 <strong class="font-mono text-foreground">@{{ currentUser?.username }}</strong> 为新建账号或刚被管理员重置密码，请先设置新的个人密码（至少 6 位）后进入控制台。
        </p>
      </div>
      <form class="space-y-3.5" @submit.prevent="submitChangePassword">
        <div class="space-y-1.5">
          <label class="text-xs font-medium text-foreground">当前初始 / 临时密码 <span class="text-destructive">*</span></label>
          <UiInput v-model="pwdForm.oldPassword" type="password" placeholder="请输入刚才登录使用的密码" autocomplete="current-password" />
        </div>
        <div class="space-y-1.5">
          <label class="text-xs font-medium text-foreground">新密码（至少 6 位） <span class="text-destructive">*</span></label>
          <UiInput v-model="pwdForm.newPassword" type="password" placeholder="请输入新的个人登录密码" autocomplete="new-password" />
        </div>
        <div class="space-y-1.5">
          <label class="text-xs font-medium text-foreground">确认新密码 <span class="text-destructive">*</span></label>
          <UiInput v-model="pwdForm.confirmPassword" type="password" placeholder="请再次输入新密码" autocomplete="new-password" />
        </div>
        <div class="flex items-center justify-between gap-2 pt-2">
          <UiButton type="button" variant="outline" size="sm" @click="handleLogout">
            <LogOut class="h-3.5 w-3.5" /> 退出登录
          </UiButton>
          <UiButton type="submit" size="sm" :loading="pwdSubmitting">保存新密码并进入</UiButton>
        </div>
      </form>
    </div>
  </div>

  <!-- Main shadcn-vue Enterprise Shell -->
  <div v-else class="flex min-h-screen w-full bg-background text-foreground">
    <!-- Desktop Left Navigation Rail (hidden below md) -->
    <aside
      class="sticky top-0 hidden h-screen shrink-0 flex-col border-r border-sidebar-border bg-sidebar transition-[width] duration-200 md:flex"
      :class="collapsed ? 'w-[64px]' : 'w-[224px]'"
    >
      <!-- Brand Header -->
      <div class="flex h-14 items-center gap-2.5 border-b border-sidebar-border px-3.5">
        <BrandLogo size="md" />
        <div v-if="!collapsed" class="min-w-0 flex-1">
          <div class="flex items-center gap-1.5">
            <span class="font-mono text-sm font-bold tracking-tight text-foreground">SunLog</span>
            <UiBadge variant="blue" class="px-1.5 py-0 text-[10px]">v1.1</UiBadge>
          </div>
          <div class="truncate text-[11px] text-muted-foreground">日志与异常追踪平台</div>
        </div>
      </div>

      <!-- Navigation Links -->
      <nav class="flex-1 space-y-1 overflow-y-auto p-2.5" aria-label="主导航">
        <button
          v-for="item in navItems"
          :key="item.key"
          type="button"
          :title="collapsed ? item.label : undefined"
          class="group flex w-full items-center gap-2.5 rounded-lg px-2.5 py-2 text-[13px] font-medium transition-colors"
          :class="[
            collapsed ? 'justify-center px-0' : '',
            activeTab === item.key
              ? 'bg-primary/10 text-primary dark:bg-primary/15 dark:text-blue-400'
              : 'text-sidebar-foreground hover:bg-sidebar-accent hover:text-sidebar-accent-foreground'
          ]"
          @click="selectNav(item.key)"
        >
          <component
            :is="item.icon"
            class="h-4 w-4 shrink-0"
            :class="activeTab === item.key ? 'text-primary dark:text-blue-400' : 'text-muted-foreground group-hover:text-foreground'"
          />
          <span v-if="!collapsed" class="truncate">{{ item.label }}</span>
        </button>
      </nav>

      <!-- Bottom Collapse Trigger -->
      <div class="border-t border-sidebar-border p-2.5">
        <button
          type="button"
          class="flex w-full items-center gap-2 rounded-lg px-2.5 py-1.5 text-xs text-muted-foreground transition-colors hover:bg-sidebar-accent hover:text-foreground"
          :class="collapsed ? 'justify-center px-0' : ''"
          :aria-label="collapsed ? '展开侧边栏' : '折叠侧边栏'"
          @click="collapsed = !collapsed"
        >
          <PanelLeftOpen v-if="collapsed" class="h-4 w-4 shrink-0" />
          <PanelLeftClose v-else class="h-4 w-4 shrink-0" />
          <span v-if="!collapsed">收起导航</span>
        </button>
      </div>
    </aside>

    <!-- Mobile Slide-Over Navigation Drawer (< md) -->
    <Teleport to="body">
      <Transition name="sun-fade">
        <div
          v-if="mobileNavOpen"
          class="fixed inset-0 z-[1040] bg-black/45 md:hidden"
          aria-hidden="true"
          @click="mobileNavOpen = false"
        />
      </Transition>
      <Transition name="sun-drawer-left">
        <div
          v-if="mobileNavOpen"
          role="dialog"
          aria-modal="true"
          aria-label="移动端导航"
          class="fixed inset-y-0 left-0 z-[1050] flex h-full w-[256px] flex-col border-r border-sidebar-border bg-sidebar shadow-xl [contain:layout_style_paint] focus:outline-none md:hidden"
        >
          <div class="flex h-14 items-center justify-between border-b border-sidebar-border px-4">
            <div class="flex items-center gap-2">
              <BrandLogo size="sm" />
              <span class="font-mono text-sm font-bold text-foreground">SunLog</span>
            </div>
            <button
              type="button"
              aria-label="Close"
              class="flex h-7 w-7 items-center justify-center rounded-md text-muted-foreground hover:bg-accent hover:text-foreground"
              @click="mobileNavOpen = false"
            >
              <X class="pointer-events-none h-4 w-4" />
            </button>
          </div>

          <nav class="flex-1 space-y-1 overflow-y-auto overscroll-contain p-3" aria-label="移动端导航">
            <button
              v-for="item in navItems"
              :key="item.key"
              type="button"
              class="flex w-full items-center gap-2.5 rounded-lg px-3 py-2 text-[13px] font-medium transition-colors"
              :class="
                activeTab === item.key
                  ? 'bg-primary/10 text-primary dark:bg-primary/15 dark:text-blue-400'
                  : 'text-sidebar-foreground hover:bg-sidebar-accent hover:text-sidebar-accent-foreground'
              "
              @click="selectNav(item.key)"
            >
              <component :is="item.icon" class="h-4 w-4 shrink-0" />
              <span>{{ item.label }}</span>
            </button>
          </nav>
        </div>
      </Transition>
    </Teleport>

    <!-- Main Right Column -->
    <div class="flex min-w-0 flex-1 flex-col">
      <!-- Sticky Top Bar -->
      <header class="sticky top-0 z-30 flex h-14 items-center justify-between gap-2 border-b border-border bg-card px-3.5 sm:px-5">
        <div class="flex min-w-0 items-center gap-2">
          <UiButton
            variant="ghost"
            size="icon"
            class="md:hidden"
            aria-label="打开导航菜单"
            @click="mobileNavOpen = true"
          >
            <Menu class="h-4 w-4" />
          </UiButton>

          <div class="w-[155px] sm:w-[220px]">
            <UiSelect
              v-model="selectedProjectId"
              :options="projectOptions"
              :disabled="!isAdmin && projects.length <= 1"
              aria-label="选择项目作用域"
              placeholder="选择项目作用域"
            />
          </div>

          <button
            type="button"
            class="hidden h-8 items-center gap-2 rounded-lg border border-border bg-muted/40 px-2.5 text-xs text-muted-foreground transition-colors hover:bg-accent hover:text-foreground lg:inline-flex"
            title="打开全局命令面板（快捷键 Ctrl+K / Cmd+K）"
            @click="cmdPaletteOpen = true"
          >
            <Search class="h-3.5 w-3.5" />
            <span>搜索异常 / 跳 TraceId…</span>
            <kbd class="ml-2 rounded border border-border bg-card px-1.5 py-0.5 font-mono text-[10px] text-muted-foreground">
              Ctrl K
            </kbd>
          </button>
        </div>

        <div class="flex shrink-0 items-center gap-1.5 sm:gap-2">
          <UiButton
            variant="outline"
            size="sm"
            class="h-8 gap-1.5 px-2.5 text-xs"
            title="配置个人 MCP 凭证，在 Cursor / Claude Code / Antigravity 中直连排障"
            @click="mcpModalOpen = true"
          >
            <Plug class="h-3.5 w-3.5 text-primary" />
            <span class="hidden sm:inline">MCP 接入</span>
            <span
              class="inline-block h-1.5 w-1.5 rounded-full"
              :class="hasMcpToken ? 'bg-emerald-500' : 'bg-amber-400'"
            />
          </UiButton>

          <UiButton
            variant="outline"
            size="icon"
            :title="theme === 'light' ? '切换为暗夜模式' : '切换为明亮模式'"
            :aria-label="theme === 'light' ? '切换为暗夜模式' : '切换为明亮模式'"
            @click="toggleTheme"
          >
            <Moon v-if="theme === 'light'" class="h-4 w-4" />
            <Sun v-else class="h-4 w-4" />
          </UiButton>

          <!-- User Profile Dropdown (Reka UI) -->
          <DropdownMenuRoot>
            <DropdownMenuTrigger as-child>
              <button
                type="button"
                aria-label="个人账号菜单"
                class="flex h-8 items-center gap-2 rounded-lg border border-transparent px-1.5 text-xs transition-colors hover:border-border hover:bg-accent sm:px-2"
              >
                <span class="flex h-6 w-6 shrink-0 items-center justify-center rounded-full bg-primary text-[11px] font-semibold text-primary-foreground">
                  {{ (currentUser?.displayName || currentUser?.username || 'U').slice(0, 1).toUpperCase() }}
                </span>
                <span class="hidden max-w-[96px] truncate font-medium text-foreground sm:inline">
                  {{ currentUser?.displayName || currentUser?.username }}
                </span>
                <UiBadge
                  v-if="currentUser"
                  :variant="roleMeta[currentUser.role]?.variant || 'muted'"
                  class="hidden lg:inline-flex"
                >
                  {{ roleMeta[currentUser.role]?.text }}
                </UiBadge>
                <ChevronDown class="h-3.5 w-3.5 text-muted-foreground" />
              </button>
            </DropdownMenuTrigger>

            <DropdownMenuPortal>
              <DropdownMenuContent
                align="end"
                :side-offset="6"
                class="sun-popover-in z-[1200] min-w-[196px] rounded-xl border border-border bg-popover p-1.5 text-popover-foreground shadow-lg"
              >
                <DropdownMenuLabel class="px-2.5 py-1.5">
                  <div class="text-xs font-semibold text-foreground">
                    {{ currentUser?.displayName || currentUser?.username }}
                  </div>
                  <div class="font-mono text-[11px] font-normal text-muted-foreground">
                    @{{ currentUser?.username }}
                  </div>
                </DropdownMenuLabel>
                <DropdownMenuSeparator class="my-1 h-px bg-border" />
                <DropdownMenuItem
                  class="flex cursor-pointer items-center gap-2 rounded-md px-2.5 py-1.5 text-xs outline-none transition-colors hover:bg-accent focus:bg-accent"
                  @select="mcpModalOpen = true"
                >
                  <Plug class="h-3.5 w-3.5 text-muted-foreground" />
                  MCP 个人凭证
                </DropdownMenuItem>
                <DropdownMenuItem
                  v-if="authRequired"
                  class="flex cursor-pointer items-center gap-2 rounded-md px-2.5 py-1.5 text-xs outline-none transition-colors hover:bg-accent focus:bg-accent"
                  @select="pwdModalOpen = true"
                >
                  <KeyRound class="h-3.5 w-3.5 text-muted-foreground" />
                  修改登录密码
                </DropdownMenuItem>
                <DropdownMenuItem
                  v-if="authRequired"
                  class="flex cursor-pointer items-center gap-2 rounded-md px-2.5 py-1.5 text-xs text-destructive outline-none transition-colors hover:bg-destructive/10 focus:bg-destructive/10"
                  @select="handleLogout"
                >
                  <LogOut class="h-3.5 w-3.5" />
                  退出登录
                </DropdownMenuItem>
              </DropdownMenuContent>
            </DropdownMenuPortal>
          </DropdownMenuRoot>
        </div>
      </header>

      <!-- Workspace Canvas -->
      <main class="mx-auto w-full max-w-[1560px] flex-1 space-y-4 p-4 sm:p-5">
        <!-- Default Admin Password Security Warning -->
        <div
          v-if="usingDefaultPassword && !defaultPwdBannerDismissed"
          class="flex flex-wrap items-center justify-between gap-2 rounded-xl border border-amber-500/35 bg-amber-500/[0.08] px-4 py-2.5 text-xs"
        >
          <div class="flex items-center gap-2 text-amber-800 dark:text-amber-300">
            <AlertTriangle class="h-4 w-4 shrink-0" />
            <span>
              当前管理员账号仍在使用初始默认密码 <code class="rounded bg-amber-500/15 px-1 font-mono">admin123</code>，上线暴露网络前请尽快修改密码。
            </span>
          </div>
          <div class="flex items-center gap-1.5">
            <UiButton size="xs" @click="pwdModalOpen = true">立即修改密码</UiButton>
            <UiButton variant="ghost" size="icon-sm" aria-label="暂时忽略" @click="defaultPwdBannerDismissed = true">
              <X class="h-3.5 w-3.5" />
            </UiButton>
          </div>
        </div>

        <!-- First-Boot Admin Onboarding Banner (No Projects Yet) -->
        <div
          v-if="isAdmin && projectsLoaded && projects.length === 0 && activeTab !== 'projects'"
          class="flex flex-wrap items-center justify-between gap-2 rounded-xl border border-primary/30 bg-primary/[0.06] px-4 py-2.5 text-xs"
        >
          <div class="flex items-center gap-2 text-foreground">
            <FolderKanban class="h-4 w-4 shrink-0 text-primary" />
            <span>
              当前尚未创建任何项目。请先在「项目管理」中创建首个项目并获取专属 API Key，再配置 SDK / OTLP / CLEF 上报日志。
            </span>
          </div>
          <UiButton size="xs" @click="selectNav('projects')">前往创建项目</UiButton>
        </div>

        <!-- Unassigned Non-Admin Project Notice -->
        <div
          v-if="!isAdmin && projectsLoaded && projects.length === 0"
          class="flex items-center gap-2.5 rounded-xl border border-blue-500/25 bg-blue-500/[0.06] px-4 py-3 text-xs text-muted-foreground"
        >
          <Info class="h-4 w-4 shrink-0 text-blue-600 dark:text-blue-400" />
          <span>当前账号尚未分配任何可访问项目，请联系超级管理员在「用户与权限」中为您授权项目后再查看数据。</span>
        </div>

        <OverviewView
          v-if="activeTab === 'overview'"
          :project-id="selectedProjectId"
          :projects-count="projects.length"
          :is-admin="isAdmin"
          @open-issue="openIssue"
          @jump-issues="selectNav('issues')"
          @jump-logs="jumpLogs"
          @jump-projects="selectNav('projects')"
        />
        <IssuesView
          v-else-if="activeTab === 'issues'"
          :project-id="selectedProjectId"
          :initial-issue-id="selectedIssueId"
          :current-user-id="currentUser?.id || ''"
          :is-admin="isAdmin"
          :can-write="canWrite"
          @issue-selected="handleIssueSelected"
          @jump-trace="jumpTrace"
          @jump-log-field="jumpLogField"
        />
        <LogsView
          v-else-if="activeTab === 'logs'"
          :project-id="selectedProjectId"
          :initial-trace-id="selectedTraceId"
          :initial-service-name="selectedServiceName"
          :initial-min-level="initialLogMinLevel"
          :initial-environment="initialLogEnvironment"
          :current-user-id="currentUser?.id || ''"
          :is-admin="isAdmin"
          :can-write="canWrite"
          @clear-url-filters="clearLogUrlFilters"
        />
        <ProjectsView
          v-else-if="activeTab === 'projects'"
          :projects="projects"
          :is-admin="isAdmin"
          :can-write="canWrite"
          @projects-changed="loadProjects"
          @jump-trace="jumpTrace"
        />
        <AlertsView
          v-else-if="activeTab === 'alerts'"
          :projects="projects"
          :selected-project-id="selectedProjectId"
          :is-admin="isAdmin"
          :can-write="canWrite"
          @open-issue="openIssue"
        />
        <UsersView
          v-else-if="activeTab === 'users' && isAdmin"
          :projects="projects"
          :current-user-id="currentUser?.id || ''"
          @self-updated="handleSelfProfileUpdated"
          @self-mcp-revoked="hasMcpToken = false"
        />
        <SystemView v-else-if="activeTab === 'system' && isAdmin" />
      </main>
    </div>
  </div>

  <!-- Change Password Dialog -->
  <UiDialog
    v-model:open="pwdModalOpen"
    title="修改登录密码"
    description="修改当前账号密码后立即生效，新密码不少于 6 位。"
    max-width="max-w-md"
  >
    <form id="change-pwd-form" class="space-y-3.5" @submit.prevent="submitChangePassword">
      <div class="space-y-1.5">
        <label class="text-xs font-medium text-foreground">当前密码 <span class="text-destructive">*</span></label>
        <UiInput v-model="pwdForm.oldPassword" type="password" placeholder="请输入当前密码" autocomplete="current-password" />
      </div>
      <div class="space-y-1.5">
        <label class="text-xs font-medium text-foreground">新密码（至少 6 位） <span class="text-destructive">*</span></label>
        <UiInput v-model="pwdForm.newPassword" type="password" placeholder="请输入新密码" autocomplete="new-password" />
      </div>
      <div class="space-y-1.5">
        <label class="text-xs font-medium text-foreground">确认新密码 <span class="text-destructive">*</span></label>
        <UiInput v-model="pwdForm.confirmPassword" type="password" placeholder="请再次输入新密码" autocomplete="new-password" />
      </div>
    </form>
    <template #footer>
      <UiButton variant="outline" size="sm" @click="pwdModalOpen = false">取消</UiButton>
      <UiButton type="submit" form="change-pwd-form" size="sm" :loading="pwdSubmitting">确认修改</UiButton>
    </template>
  </UiDialog>

  <!-- Per-User Personal MCP Credential Dialog -->
  <McpTokenDialog
    v-if="authenticated && !mustChangePassword"
    v-model:open="mcpModalOpen"
    :user="currentUser"
    @changed="hasMcpToken = $event"
  />

  <!-- Global Cmd/Ctrl+K Command Palette -->
  <CommandPalette
    v-if="authenticated && !mustChangePassword"
    v-model:open="cmdPaletteOpen"
    :projects="projects"
    :selected-project-id="selectedProjectId"
    :is-admin="isAdmin"
    :theme="theme"
    @select-nav="selectNav"
    @select-project="selectedProjectId = $event"
    @open-issue="openIssue"
    @jump-trace="jumpTrace"
    @open-mcp="mcpModalOpen = true"
    @toggle-theme="toggleTheme"
  />
  </ConfigProvider>
</template>
