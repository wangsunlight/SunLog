<script setup lang="ts">
import { computed, onMounted, reactive, ref } from 'vue';
import { toast } from 'vue-sonner';
import {
  Info,
  KeyRound,
  Pencil,
  Plug,
  RefreshCw,
  Search,
  Trash2,
  UserPlus
} from 'lucide-vue-next';
import { api, formatDateTime, type ProjectInfo, type UserProfile, type UserRole } from '@/api';
import { roleMeta, toastError } from '@/lib/meta';
import UiCard from '@/components/ui/UiCard.vue';
import UiButton from '@/components/ui/UiButton.vue';
import UiBadge from '@/components/ui/UiBadge.vue';
import UiInput from '@/components/ui/UiInput.vue';
import UiSelect from '@/components/ui/UiSelect.vue';
import UiSwitch from '@/components/ui/UiSwitch.vue';
import UiMultiSelect from '@/components/ui/UiMultiSelect.vue';
import UiDialog from '@/components/ui/UiDialog.vue';
import UiConfirmDialog from '@/components/ui/UiConfirmDialog.vue';
import UiLoadingOverlay from '@/components/ui/UiLoadingOverlay.vue';

const props = defineProps<{
  projects: ProjectInfo[];
  currentUserId: string;
}>();

const emit = defineEmits<{
  (e: 'self-updated', user: UserProfile): void;
  (e: 'self-mcp-revoked'): void;
}>();

const loading = ref(false);
const users = ref<UserProfile[]>([]);
const searchQuery = ref('');
const roleFilter = ref('');
const togglingIds = ref(new Set<string>());
let loadSeq = 0;

// Create / Edit User Dialog
const modalOpen = ref(false);
const modalSubmitting = ref(false);
const editingUser = ref<UserProfile | null>(null);
const form = reactive<{
  username: string;
  password: string;
  displayName: string;
  email: string;
  role: UserRole;
  enabled: boolean;
  mustChangePassword: boolean;
  projectIds: string[];
}>({
  username: '',
  password: '',
  displayName: '',
  email: '',
  role: 'developer',
  enabled: true,
  mustChangePassword: true,
  projectIds: []
});

// Reset Password Dialog
const resetModalOpen = ref(false);
const resetSubmitting = ref(false);
const resetTarget = ref<UserProfile | null>(null);
const resetForm = reactive({ newPassword: '', confirmPassword: '', mustChangePassword: true });

// Delete / Revoke MCP Confirm
const deleteDialog = reactive<{
  open: boolean;
  mode: 'delete' | 'revoke-mcp';
  target: UserProfile | null;
  working: boolean;
}>({
  open: false,
  mode: 'delete',
  target: null,
  working: false
});

const roleOptions = [
  { label: '超级管理员（Admin）', value: 'admin' },
  { label: '研发成员（Developer）', value: 'developer' },
  { label: '只读成员（Viewer）', value: 'viewer' }
];

const roleFilterOptions = [
  { label: '全部角色', value: '' },
  ...roleOptions
];

const projectMap = computed(() => {
  const m: Record<string, string> = {};
  for (const p of props.projects) m[p.id] = p.name;
  return m;
});

const projectSelectOptions = computed(() =>
  props.projects.map((p) => ({ label: `${p.name} (${p.id})`, value: p.id }))
);

const filteredUsers = computed(() => {
  const q = searchQuery.value.trim().toLowerCase();
  return users.value.filter((u) => {
    if (roleFilter.value && u.role !== roleFilter.value) return false;
    if (!q) return true;
    return (
      u.username.toLowerCase().includes(q) ||
      (u.displayName || '').toLowerCase().includes(q) ||
      (u.email || '').toLowerCase().includes(q)
    );
  });
});

async function loadUsers() {
  const seq = ++loadSeq;
  loading.value = true;
  try {
    const res = await api.getUsers();
    if (seq !== loadSeq) return;
    users.value = res;
  } catch (err) {
    if (seq !== loadSeq) return;
    toastError(err, '加载用户列表失败');
  } finally {
    if (seq === loadSeq) loading.value = false;
  }
}

function openCreateModal() {
  editingUser.value = null;
  form.username = '';
  form.password = '';
  form.displayName = '';
  form.email = '';
  form.role = 'developer';
  form.enabled = true;
  form.mustChangePassword = true;
  form.projectIds = props.projects.length ? [props.projects[0].id] : [];
  modalOpen.value = true;
}

function openEditModal(user: UserProfile) {
  editingUser.value = user;
  form.username = user.username;
  form.password = '';
  form.displayName = user.displayName;
  form.email = user.email || '';
  form.role = user.role;
  form.enabled = user.enabled;
  form.projectIds = [...(user.projectIds || [])];
  modalOpen.value = true;
}

async function handleSaveUser() {
  if (!editingUser.value) {
    if (!form.username.trim()) {
      toast.warning('请输入登录用户名');
      return;
    }
    if (form.password.length < 6) {
      toast.warning('初始密码长度不能少于 6 位');
      return;
    }
  }
  modalSubmitting.value = true;
  try {
    if (editingUser.value) {
      const updated = await api.updateUser(editingUser.value.id, {
        displayName: form.displayName.trim() || editingUser.value.username,
        email: form.email.trim(),
        role: form.role,
        enabled: form.enabled,
        projectIds: form.role === 'admin' ? [] : form.projectIds
      });
      if (updated.id === props.currentUserId) {
        emit('self-updated', updated);
      }
      toast.success(`已更新成员「${editingUser.value.username}」权限配置`);
    } else {
      await api.createUser({
        username: form.username.trim(),
        password: form.password,
        displayName: form.displayName.trim() || form.username.trim(),
        email: form.email.trim() || undefined,
        role: form.role,
        enabled: form.enabled,
        mustChangePassword: form.mustChangePassword,
        projectIds: form.role === 'admin' ? [] : form.projectIds
      });
      toast.success(`成员账号「${form.username.trim()}」创建成功`);
    }
    modalOpen.value = false;
    await loadUsers();
  } catch (err) {
    toastError(err, '保存用户失败');
  } finally {
    modalSubmitting.value = false;
  }
}

async function handleToggleEnabled(user: UserProfile, checked: boolean) {
  const next = new Set(togglingIds.value);
  next.add(user.id);
  togglingIds.value = next;
  try {
    const updated = await api.updateUser(user.id, { enabled: checked });
    const idx = users.value.findIndex((u) => u.id === user.id);
    if (idx >= 0) users.value[idx] = updated;
    toast.success(checked ? `已启用账号 ${user.username}` : `已停用账号 ${user.username}（现有会话立即失效）`);
  } catch (err) {
    toastError(err, '更新账号状态失败');
  } finally {
    const after = new Set(togglingIds.value);
    after.delete(user.id);
    togglingIds.value = after;
  }
}

function openResetPasswordModal(user: UserProfile) {
  resetTarget.value = user;
  resetForm.newPassword = '';
  resetForm.confirmPassword = '';
  resetForm.mustChangePassword = user.id !== props.currentUserId;
  resetModalOpen.value = true;
}

async function handleResetPassword() {
  if (!resetTarget.value) return;
  if (resetForm.newPassword.length < 6) {
    toast.warning('新密码长度不能少于 6 位');
    return;
  }
  if (resetForm.newPassword !== resetForm.confirmPassword) {
    toast.warning('两次输入的新密码不一致');
    return;
  }
  resetSubmitting.value = true;
  try {
    await api.resetUserPassword(
      resetTarget.value.id,
      resetForm.newPassword,
      resetTarget.value.id === props.currentUserId ? false : resetForm.mustChangePassword
    );
    toast.success(`已重置账号「${resetTarget.value.username}」密码`);
    resetModalOpen.value = false;
    await loadUsers();
  } catch (err) {
    toastError(err, '重置密码失败');
  } finally {
    resetSubmitting.value = false;
  }
}

function askDeleteUser(user: UserProfile) {
  deleteDialog.mode = 'delete';
  deleteDialog.target = user;
  deleteDialog.open = true;
}

function askRevokeMcp(user: UserProfile) {
  deleteDialog.mode = 'revoke-mcp';
  deleteDialog.target = user;
  deleteDialog.open = true;
}

async function confirmDeleteUser() {
  if (!deleteDialog.target) return;
  deleteDialog.working = true;
  try {
    if (deleteDialog.mode === 'revoke-mcp') {
      await api.revokeUserMcpToken(deleteDialog.target.id);
      if (deleteDialog.target.id === props.currentUserId) {
        emit('self-mcp-revoked');
      }
      toast.success(`已吊销成员「${deleteDialog.target.username}」的 MCP 个人凭证`);
    } else {
      await api.deleteUser(deleteDialog.target.id);
      toast.success(`已删除用户「${deleteDialog.target.username}」`);
    }
    deleteDialog.open = false;
    await loadUsers();
  } catch (err) {
    toastError(err, '操作失败');
  } finally {
    deleteDialog.working = false;
  }
}

onMounted(loadUsers);
</script>

<template>
  <div class="space-y-4">
    <!-- Page Header -->
    <div class="flex flex-wrap items-center justify-between gap-3">
      <div>
        <h2 class="text-lg font-semibold tracking-tight text-foreground">用户与权限</h2>
        <p class="mt-0.5 text-xs text-muted-foreground">
          基于角色的访问控制（RBAC）与项目级数据隔离，账号仅由超级管理员统一创建与分配
        </p>
      </div>
      <div class="flex items-center gap-2">
        <UiButton variant="outline" size="sm" :loading="loading" @click="loadUsers">
          <RefreshCw v-if="!loading" class="h-3.5 w-3.5" />
          刷新
        </UiButton>
        <UiButton size="sm" @click="openCreateModal">
          <UserPlus class="h-3.5 w-3.5" />
          新建用户
        </UiButton>
      </div>
    </div>

    <!-- Subtle RBAC Policy Callout -->
    <div class="flex items-start gap-2.5 rounded-xl border border-blue-500/25 bg-blue-500/[0.06] px-4 py-3 text-xs text-foreground">
      <Info class="mt-0.5 h-4 w-4 shrink-0 text-blue-600 dark:text-blue-400" />
      <div class="leading-relaxed text-muted-foreground">
        <strong class="font-medium text-foreground">角色权限说明：</strong>
        超级管理员拥有全部项目及用户/项目管理权限；研发成员可查看并处置授权项目内的日志、异常与告警规则；只读成员仅可查阅授权项目，不可修改状态且自动隐藏项目 API Key。
      </div>
    </div>

    <!-- Filter & Users Table -->
    <UiCard class="overflow-hidden">
      <div class="flex flex-wrap items-center justify-between gap-3 border-b border-border p-4">
        <div class="flex w-full flex-wrap items-center gap-2 sm:w-auto">
          <UiInput
            v-model="searchQuery"
            placeholder="搜索用户名、姓名或邮箱…"
            clearable
            class="w-full sm:w-[260px]"
          >
            <template #prefix><Search class="h-3.5 w-3.5" /></template>
          </UiInput>
          <div class="w-[190px]">
            <UiSelect v-model="roleFilter" :options="roleFilterOptions" aria-label="按角色筛选" />
          </div>
        </div>
        <span class="text-xs text-muted-foreground">
          共 <strong class="font-semibold text-foreground">{{ filteredUsers.length }}</strong> 名成员
        </span>
      </div>

      <div class="relative overflow-x-auto">
        <UiLoadingOverlay :show="loading" />

        <table class="w-full min-w-[940px] border-collapse text-left text-xs">
          <thead>
            <tr class="border-b border-border bg-muted/40 text-[11px] font-medium text-muted-foreground">
              <th class="w-[240px] px-4 py-2.5">成员信息</th>
              <th class="w-[125px] px-3 py-2.5">系统角色</th>
              <th class="w-[250px] px-3 py-2.5">授权项目范围</th>
              <th class="w-[155px] px-3 py-2.5">最近登录</th>
              <th class="w-[95px] px-3 py-2.5">账号状态</th>
              <th class="w-[195px] px-4 py-2.5 text-right">操作</th>
            </tr>
          </thead>
          <tbody class="divide-y divide-border/70">
            <tr v-if="filteredUsers.length === 0 && !loading">
              <td colspan="6" class="py-14 text-center text-muted-foreground">暂无匹配成员</td>
            </tr>
            <tr v-for="user in filteredUsers" :key="user.id" class="transition-colors hover:bg-muted/35">
              <td class="px-4 py-3">
                <div class="flex items-center gap-2.5">
                  <span
                    class="flex h-8 w-8 shrink-0 items-center justify-center rounded-full text-xs font-semibold text-white"
                    :class="user.role === 'admin' ? 'bg-blue-600' : user.role === 'developer' ? 'bg-cyan-600' : 'bg-zinc-500'"
                  >
                    {{ (user.displayName || user.username).slice(0, 1).toUpperCase() }}
                  </span>
                  <div class="min-w-0">
                    <div class="flex flex-wrap items-center gap-1.5">
                      <span class="truncate font-medium text-foreground">{{ user.displayName || user.username }}</span>
                      <UiBadge v-if="user.id === currentUserId" variant="emerald" class="text-[10px]">当前账号</UiBadge>
                      <UiBadge v-if="user.hasMcpToken" variant="violet" class="text-[10px]">已配置 MCP</UiBadge>
                    </div>
                    <div class="truncate text-[11px] text-muted-foreground">
                      @{{ user.username }}<span v-if="user.email"> · {{ user.email }}</span>
                    </div>
                  </div>
                </div>
              </td>

              <td class="px-3 py-3">
                <UiBadge :variant="roleMeta[user.role]?.variant || 'muted'">
                  {{ roleMeta[user.role]?.text || user.role }}
                </UiBadge>
              </td>

              <td class="px-3 py-3">
                <UiBadge v-if="user.role === 'admin'" variant="blue">全部项目（不受限）</UiBadge>
                <div v-else-if="user.projectIds && user.projectIds.length" class="flex flex-wrap gap-1">
                  <UiBadge v-for="pid in user.projectIds" :key="pid" variant="muted">
                    {{ projectMap[pid] || pid }}
                  </UiBadge>
                </div>
                <UiBadge v-else variant="amber">未分配项目</UiBadge>
              </td>

              <td class="px-3 py-3 font-mono text-[11px] text-muted-foreground">
                {{ user.lastLoginAt ? formatDateTime(user.lastLoginAt) : '从未登录' }}
              </td>

              <td class="px-3 py-3">
                <UiSwitch
                  :model-value="user.enabled"
                  :disabled="user.id === currentUserId || togglingIds.has(user.id)"
                  size="sm"
                  :aria-label="`切换账号 ${user.username}`"
                  @change="handleToggleEnabled(user, $event)"
                />
              </td>

              <td class="px-4 py-3 text-right">
                <div class="inline-flex items-center gap-1">
                  <UiButton variant="ghost" size="xs" @click="openEditModal(user)">
                    <Pencil class="h-3 w-3" /> 编辑
                  </UiButton>
                  <UiButton
                    v-if="user.hasMcpToken"
                    variant="ghost"
                    size="xs"
                    class="text-amber-600 hover:bg-amber-500/10 hover:text-amber-600 dark:text-amber-400"
                    title="立即吊销该成员的个人 MCP 凭证"
                    @click="askRevokeMcp(user)"
                  >
                    <Plug class="h-3 w-3" /> 吊销 MCP
                  </UiButton>
                  <UiButton
                    variant="ghost"
                    size="xs"
                    :disabled="user.id === currentUserId"
                    :title="user.id === currentUserId ? '请通过右上角个人菜单修改当前账号密码' : '重置登录密码'"
                    @click="openResetPasswordModal(user)"
                  >
                    <KeyRound class="h-3 w-3" /> 改密
                  </UiButton>
                  <UiButton
                    variant="ghost"
                    size="xs"
                    class="text-destructive hover:bg-destructive/10 hover:text-destructive"
                    :disabled="user.id === currentUserId"
                    :title="user.id === currentUserId ? '不能删除当前登录账号' : '删除用户'"
                    @click="askDeleteUser(user)"
                  >
                    <Trash2 class="h-3 w-3" /> 删除
                  </UiButton>
                </div>
              </td>
            </tr>
          </tbody>
        </table>
      </div>
    </UiCard>

    <!-- Create / Edit User Dialog -->
    <UiDialog
      v-model:open="modalOpen"
      :title="editingUser ? `编辑成员 · ${editingUser.username}` : '新建平台成员'"
      description="配置成员角色与细粒度项目访问授权。"
      max-width="max-w-xl"
    >
      <form id="user-form" class="space-y-4" @submit.prevent="handleSaveUser">
        <div class="grid grid-cols-1 gap-3 sm:grid-cols-2">
          <div class="space-y-1.5">
            <label class="text-xs font-medium text-foreground">登录用户名 <span class="text-destructive">*</span></label>
            <UiInput
              v-model="form.username"
              :disabled="Boolean(editingUser)"
              placeholder="例如：zhangsan"
              autocomplete="off"
            />
          </div>
          <div class="space-y-1.5">
            <label class="text-xs font-medium text-foreground">显示名称</label>
            <UiInput v-model="form.displayName" placeholder="例如：张三" />
          </div>
        </div>

        <div v-if="!editingUser" class="space-y-1.5">
          <label class="text-xs font-medium text-foreground">初始密码（至少 6 位） <span class="text-destructive">*</span></label>
          <UiInput
            v-model="form.password"
            type="password"
            placeholder="请为该成员设置初始登录密码"
            autocomplete="new-password"
          />
        </div>

        <div class="grid grid-cols-1 gap-3 sm:grid-cols-2">
          <div class="space-y-1.5">
            <label class="text-xs font-medium text-foreground">邮箱</label>
            <UiInput v-model="form.email" placeholder="name@company.com" />
          </div>
          <div class="space-y-1.5">
            <label class="text-xs font-medium text-foreground">系统角色 <span class="text-destructive">*</span></label>
            <UiSelect
              :model-value="form.role"
              :options="roleOptions"
              :disabled="editingUser?.id === currentUserId"
              aria-label="系统角色"
              @update:model-value="form.role = String($event) as UserRole"
            />
          </div>
        </div>

        <div v-if="form.role !== 'admin'" class="space-y-1.5">
          <label class="text-xs font-medium text-foreground">授权可访问的项目</label>
          <UiMultiSelect
            v-model="form.projectIds"
            :options="projectSelectOptions"
            placeholder="请选择授权项目"
          />
          <p class="text-[11px] text-muted-foreground">
            该成员仅能查看和检索此处选中的项目数据（包含日志、异常、告警与 MCP 查询）
          </p>
        </div>

        <div
          v-if="!editingUser"
          class="flex items-center justify-between rounded-lg border border-border bg-muted/30 px-3.5 py-2.5"
        >
          <div>
            <div class="text-xs font-medium text-foreground">首次登录强制修改密码</div>
            <div class="text-[11px] text-muted-foreground">开启后该成员首次登录必须更换初始密码才可进入控制台</div>
          </div>
          <UiSwitch v-model="form.mustChangePassword" aria-label="首次登录强制修改密码" />
        </div>

        <div
          v-if="editingUser?.id !== currentUserId"
          class="flex items-center justify-between rounded-lg border border-border bg-muted/30 px-3.5 py-2.5"
        >
          <div>
            <div class="text-xs font-medium text-foreground">账号启用状态</div>
            <div class="text-[11px] text-muted-foreground">停用后该成员所有活跃令牌立即失效</div>
          </div>
          <UiSwitch v-model="form.enabled" aria-label="账号启用状态" />
        </div>
      </form>
      <template #footer>
        <UiButton variant="outline" size="sm" @click="modalOpen = false">取消</UiButton>
        <UiButton type="submit" form="user-form" size="sm" :loading="modalSubmitting">保存</UiButton>
      </template>
    </UiDialog>

    <!-- Reset Password Dialog -->
    <UiDialog
      v-model:open="resetModalOpen"
      :title="`重置密码 · ${resetTarget?.username || ''}`"
      description="管理员可直接重置成员登录密码，新密码不少于 6 位。"
      max-width="max-w-md"
    >
      <form id="reset-pwd-form" class="space-y-3.5" @submit.prevent="handleResetPassword">
        <div class="space-y-1.5">
          <label class="text-xs font-medium text-foreground">新密码（至少 6 位） <span class="text-destructive">*</span></label>
          <UiInput v-model="resetForm.newPassword" type="password" placeholder="请输入新密码" autocomplete="new-password" />
        </div>
        <div class="space-y-1.5">
          <label class="text-xs font-medium text-foreground">确认新密码 <span class="text-destructive">*</span></label>
          <UiInput v-model="resetForm.confirmPassword" type="password" placeholder="请再次输入新密码" autocomplete="new-password" />
        </div>
        <div
          v-if="resetTarget?.id !== currentUserId"
          class="flex items-center justify-between rounded-lg border border-border bg-muted/30 px-3 py-2"
        >
          <div>
            <div class="text-xs font-medium text-foreground">下次登录强制修改密码</div>
            <div class="text-[11px] text-muted-foreground">防止临时密码长期复用</div>
          </div>
          <UiSwitch v-model="resetForm.mustChangePassword" aria-label="下次登录强制修改密码" />
        </div>
      </form>
      <template #footer>
        <UiButton variant="outline" size="sm" @click="resetModalOpen = false">取消</UiButton>
        <UiButton type="submit" form="reset-pwd-form" size="sm" :loading="resetSubmitting">确认重置</UiButton>
      </template>
    </UiDialog>

    <!-- Delete / Revoke MCP Confirm Dialog -->
    <UiConfirmDialog
      v-model:open="deleteDialog.open"
      :title="
        deleteDialog.mode === 'revoke-mcp'
          ? `确认吊销「${deleteDialog.target?.username || ''}」的 MCP 个人凭证？`
          : `确认永久删除用户「${deleteDialog.target?.username || ''}」？`
      "
      :description="
        deleteDialog.mode === 'revoke-mcp'
          ? '吊销后该成员在 IDE 中配置的 MCP 凭证将立即失效，不影响其控制台登录。'
          : '删除后该账号无法再登录系统且相关项目授权与 MCP 凭证将一并清除。'
      "
      :confirm-text="deleteDialog.mode === 'revoke-mcp' ? '确认吊销' : '确认删除'"
      destructive
      :loading="deleteDialog.working"
      @confirm="confirmDeleteUser"
    />
  </div>
</template>
