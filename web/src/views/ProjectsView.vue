<script setup lang="ts">
import { computed, reactive, ref } from 'vue';
import { toast } from 'vue-sonner';
import {
  BookOpen,
  Copy,
  Eye,
  EyeOff,
  FolderKanban,
  KeyRound,
  Pencil,
  Plus,
  RefreshCw,
  Search,
  Trash2
} from 'lucide-vue-next';
import { api, formatDateTime, type ProjectInfo } from '@/api';
import { isMaskedKey } from '@/lib/format';
import { copyWithToast, toastError, type BadgeVariant } from '@/lib/meta';
import UiCard from '@/components/ui/UiCard.vue';
import UiButton from '@/components/ui/UiButton.vue';
import UiBadge from '@/components/ui/UiBadge.vue';
import UiInput from '@/components/ui/UiInput.vue';
import UiSelect from '@/components/ui/UiSelect.vue';
import UiDialog from '@/components/ui/UiDialog.vue';
import UiConfirmDialog from '@/components/ui/UiConfirmDialog.vue';
import ProjectOnboardingSheet from '@/components/ProjectOnboardingSheet.vue';

const props = defineProps<{
  projects: ProjectInfo[];
  isAdmin: boolean;
  canWrite: boolean;
}>();

const emit = defineEmits<{
  (e: 'projects-changed'): void;
  (e: 'jump-trace', traceId: string): void;
}>();

const searchQuery = ref('');
const platformFilter = ref('');
const revealedKeys = reactive<Record<string, boolean>>({});
const rotatingIds = ref(new Set<string>());
const onboardingOpen = ref(false);
const onboardingProjectId = ref<string | null>(null);

const onboardingProject = computed(() =>
  onboardingProjectId.value ? (props.projects.find((p) => p.id === onboardingProjectId.value) ?? null) : null
);

function openOnboarding(proj: ProjectInfo) {
  onboardingProjectId.value = proj.id;
  onboardingOpen.value = true;
}

// Create / Edit Dialog
const modalOpen = ref(false);
const modalSubmitting = ref(false);
const editingProject = ref<ProjectInfo | null>(null);
const form = reactive<{
  name: string;
  platform: string;
  retentionDays: string | number;
  dailyEventQuota: string | number;
}>({
  name: '',
  platform: 'dotnet',
  retentionDays: 30,
  dailyEventQuota: 0
});

// Confirm Dialogs (Rotate Key / Delete Project)
const confirmState = reactive<{
  open: boolean;
  mode: 'rotate' | 'delete';
  target: ProjectInfo | null;
  working: boolean;
}>({
  open: false,
  mode: 'delete',
  target: null,
  working: false
});

const platformOptions = [
  { label: '通用 / 全栈 (Universal)', value: 'universal' },
  { label: '.NET / ASP.NET Core', value: 'dotnet' },
  { label: 'JavaScript / Web', value: 'javascript' },
  { label: 'Vue 3', value: 'vue' },
  { label: 'React / Next.js', value: 'react' },
  { label: 'Node.js', value: 'node' },
  { label: 'Java / Spring Boot', value: 'java' },
  { label: 'Go', value: 'go' },
  { label: 'Python', value: 'python' },
  { label: '移动端 (iOS / Android)', value: 'mobile' }
];

const platformFilterOptions = computed(() => [
  { label: '全部平台', value: '' },
  ...platformOptions
]);

function platformVariant(p: string): BadgeVariant {
  switch (p) {
    case 'dotnet':
    case 'go': return 'blue';
    case 'javascript': return 'amber';
    case 'vue':
    case 'node': return 'emerald';
    case 'react': return 'cyan';
    case 'python':
    case 'mobile': return 'violet';
    default: return 'muted';
  }
}

const filteredProjects = computed(() => {
  const q = searchQuery.value.trim().toLowerCase();
  return props.projects.filter((p) => {
    if (platformFilter.value && p.platform !== platformFilter.value) return false;
    if (!q) return true;
    return (
      p.name.toLowerCase().includes(q) ||
      p.id.toLowerCase().includes(q) ||
      p.slug.toLowerCase().includes(q) ||
      p.platform.toLowerCase().includes(q)
    );
  });
});

function displayKey(project: ProjectInfo): string {
  if (isMaskedKey(project.apiKey)) return project.apiKey || '已隐藏';
  if (revealedKeys[project.id]) return project.apiKey;
  return `${project.apiKey.slice(0, 8)}••••${project.apiKey.slice(-4)}`;
}

function openCreateModal() {
  editingProject.value = null;
  form.name = '';
  form.platform = 'dotnet';
  form.retentionDays = 30;
  form.dailyEventQuota = 0;
  modalOpen.value = true;
}

function openEditModal(project: ProjectInfo) {
  editingProject.value = project;
  form.name = project.name;
  form.platform = project.platform;
  form.retentionDays = project.retentionDays;
  form.dailyEventQuota = project.dailyEventQuota ?? 0;
  modalOpen.value = true;
}

async function handleSave() {
  const trimmedName = form.name.trim();
  if (!trimmedName) {
    toast.warning('请输入项目名称');
    return;
  }
  const rawDays = String(form.retentionDays ?? '').trim();
  const parsedDays = Number(rawDays);
  if (!rawDays || !Number.isFinite(parsedDays) || parsedDays < 1 || parsedDays > 3650) {
    toast.warning('日志保留天数需在 1 ~ 3650 之间');
    return;
  }
  const days = Math.round(parsedDays);
  const rawQuota = String(form.dailyEventQuota ?? '0').trim();
  const parsedQuota = rawQuota === '' ? 0 : Number(rawQuota);
  if (!Number.isFinite(parsedQuota) || parsedQuota < 0) {
    toast.warning('每日事件配额必须为大于等于 0 的整数（0 表示不限制）');
    return;
  }
  const quota = Math.round(parsedQuota);
  modalSubmitting.value = true;
  try {
    if (editingProject.value) {
      await api.updateProject(editingProject.value.id, {
        name: trimmedName,
        platform: form.platform,
        retentionDays: days,
        dailyEventQuota: quota
      });
      toast.success('项目配置已更新');
    } else {
      await api.createProject({
        name: trimmedName,
        platform: form.platform,
        retentionDays: days,
        dailyEventQuota: quota
      });
      toast.success(`项目「${trimmedName}」创建成功`);
    }
    modalOpen.value = false;
    emit('projects-changed');
  } catch (err) {
    toastError(err, '保存项目失败');
  } finally {
    modalSubmitting.value = false;
  }
}

function askRotateKey(project: ProjectInfo) {
  confirmState.mode = 'rotate';
  confirmState.target = project;
  confirmState.open = true;
}

function askDelete(project: ProjectInfo) {
  confirmState.mode = 'delete';
  confirmState.target = project;
  confirmState.open = true;
}

async function executeConfirm() {
  if (!confirmState.target) return;
  const project = confirmState.target;
  confirmState.working = true;
  try {
    if (confirmState.mode === 'rotate') {
      const next = new Set(rotatingIds.value);
      next.add(project.id);
      rotatingIds.value = next;
      await api.rotateProjectKey(project.id);
      revealedKeys[project.id] = true;
      toast.success('API Key 已轮换，请及时更新应用配置');
    } else {
      await api.deleteProject(project.id);
      toast.success(`已删除项目「${project.name}」`);
    }
    confirmState.open = false;
    emit('projects-changed');
  } catch (err) {
    toastError(err, '操作失败');
  } finally {
    const next = new Set(rotatingIds.value);
    next.delete(project.id);
    rotatingIds.value = next;
    confirmState.working = false;
  }
}
</script>

<template>
  <div class="space-y-4">
    <!-- Page Header -->
    <div class="flex flex-wrap items-center justify-between gap-3">
      <div>
        <h2 class="text-lg font-semibold tracking-tight text-foreground">项目管理</h2>
        <p class="mt-0.5 text-xs text-muted-foreground">
          管理接入 SunLog 的业务应用、上报 API Key 密钥与独立数据保留策略
        </p>
      </div>
      <div class="flex items-center gap-2">
        <UiButton variant="outline" size="sm" @click="emit('projects-changed')">
          <RefreshCw class="h-3.5 w-3.5" />
          刷新
        </UiButton>
        <UiButton v-if="isAdmin" size="sm" @click="openCreateModal">
          <Plus class="h-3.5 w-3.5" />
          新建项目
        </UiButton>
      </div>
    </div>

    <!-- Filter & Table Card -->
    <UiCard class="overflow-hidden">
      <div class="flex flex-wrap items-center justify-between gap-3 border-b border-border p-4">
        <div class="flex w-full flex-wrap items-center gap-2 sm:w-auto">
          <UiInput
            v-model="searchQuery"
            placeholder="搜索项目名称、ID 或标识…"
            clearable
            class="w-full sm:w-[260px]"
          >
            <template #prefix><Search class="h-3.5 w-3.5" /></template>
          </UiInput>
          <div class="w-[180px]">
            <UiSelect v-model="platformFilter" :options="platformFilterOptions" aria-label="平台过滤" />
          </div>
        </div>
        <span class="text-xs text-muted-foreground">
          共 <strong class="font-semibold text-foreground">{{ filteredProjects.length }}</strong> 个项目
        </span>
      </div>

      <div class="relative overflow-x-auto">
        <table class="w-full min-w-[820px] border-collapse text-left text-xs">
          <thead>
            <tr class="border-b border-border bg-muted/40 text-[11px] font-medium text-muted-foreground">
              <th class="px-3.5 py-2.5">项目名称</th>
              <th class="px-2.5 py-2.5">项目 ID</th>
              <th class="px-2.5 py-2.5">API Key（上报凭证）</th>
              <th class="px-2.5 py-2.5 whitespace-nowrap">保留</th>
              <th class="hidden 2xl:table-cell px-2.5 py-2.5 whitespace-nowrap">创建时间</th>
              <th class="px-3.5 py-2.5 text-right whitespace-nowrap">操作</th>
            </tr>
          </thead>
          <tbody class="divide-y divide-border/70">
            <tr v-if="filteredProjects.length === 0">
              <td colspan="6" class="py-14 text-center text-muted-foreground">暂无匹配项目</td>
            </tr>
            <tr v-for="proj in filteredProjects" :key="proj.id" class="transition-colors hover:bg-muted/35">
              <td class="max-w-[220px] px-3.5 py-3">
                <div class="flex items-center gap-2">
                  <div class="flex h-7 w-7 shrink-0 items-center justify-center rounded-lg border border-primary/20 bg-primary/10 text-primary">
                    <FolderKanban class="h-3.5 w-3.5" />
                  </div>
                  <div class="min-w-0">
                    <div class="flex items-center gap-1.5">
                      <span class="truncate font-medium text-foreground">{{ proj.name }}</span>
                      <UiBadge :variant="platformVariant(proj.platform)" class="shrink-0">{{ proj.platform }}</UiBadge>
                    </div>
                    <div class="truncate font-mono text-[11px] text-muted-foreground">slug: {{ proj.slug }}</div>
                  </div>
                </div>
              </td>

              <td class="px-2.5 py-3 whitespace-nowrap">
                <div class="flex items-center gap-1">
                  <code class="max-w-[120px] truncate rounded bg-muted px-1.5 py-0.5 font-mono text-[11px] text-foreground" :title="proj.id">{{ proj.id }}</code>
                  <UiButton variant="ghost" size="icon-sm" title="复制项目 ID" @click="copyWithToast(proj.id, '项目 ID')">
                    <Copy class="h-3.5 w-3.5 text-muted-foreground" />
                  </UiButton>
                </div>
              </td>

              <td class="px-2.5 py-3 whitespace-nowrap">
                <div v-if="isMaskedKey(proj.apiKey)">
                  <UiBadge variant="muted">只读权限已隐藏密钥</UiBadge>
                </div>
                <div v-else class="flex items-center gap-0.5">
                  <code
                    class="rounded bg-muted px-1.5 py-0.5 font-mono text-[11px] text-foreground"
                    :class="revealedKeys[proj.id] ? 'max-w-[165px] overflow-x-auto select-all' : 'max-w-[135px] truncate'"
                    :title="revealedKeys[proj.id] ? proj.apiKey : '点击右侧眼睛图标查看完整密钥'"
                  >
                    {{ displayKey(proj) }}
                  </code>
                  <UiButton
                    variant="ghost"
                    size="icon-sm"
                    :title="revealedKeys[proj.id] ? '隐藏密钥' : '显示明文'"
                    @click="revealedKeys[proj.id] = !revealedKeys[proj.id]"
                  >
                    <EyeOff v-if="revealedKeys[proj.id]" class="h-3.5 w-3.5 text-muted-foreground" />
                    <Eye v-else class="h-3.5 w-3.5 text-muted-foreground" />
                  </UiButton>
                  <UiButton variant="ghost" size="icon-sm" title="复制 API Key" @click="copyWithToast(proj.apiKey, 'API Key')">
                    <Copy class="h-3.5 w-3.5 text-muted-foreground" />
                  </UiButton>
                  <UiButton
                    v-if="isAdmin"
                    variant="ghost"
                    size="icon-sm"
                    title="轮换 API Key"
                    :loading="rotatingIds.has(proj.id)"
                    @click="askRotateKey(proj)"
                  >
                    <KeyRound v-if="!rotatingIds.has(proj.id)" class="h-3.5 w-3.5 text-muted-foreground" />
                  </UiButton>
                </div>
              </td>

              <td class="px-2.5 py-3 whitespace-nowrap">
                <div class="flex flex-col items-start gap-1">
                  <UiBadge variant="blue">{{ proj.retentionDays }} 天</UiBadge>
                  <span v-if="(proj.dailyEventQuota ?? 0) > 0" class="font-mono text-[10px] text-amber-600 dark:text-amber-400">
                    日限 {{ (proj.dailyEventQuota ?? 0).toLocaleString() }}
                  </span>
                </div>
              </td>

              <td class="hidden 2xl:table-cell px-2.5 py-3 whitespace-nowrap font-mono text-[11px] text-muted-foreground">
                {{ formatDateTime(proj.createdAt) }}
              </td>

              <td class="px-3.5 py-3 text-right whitespace-nowrap">
                <div class="inline-flex items-center gap-1">
                  <UiButton variant="outline" size="xs" @click="openOnboarding(proj)">
                    <BookOpen class="h-3 w-3" /> 接入指南
                  </UiButton>
                  <template v-if="isAdmin">
                    <UiButton variant="ghost" size="xs" @click="openEditModal(proj)">
                      <Pencil class="h-3 w-3" /> 编辑
                    </UiButton>
                    <UiButton
                      variant="ghost"
                      size="xs"
                      class="text-destructive hover:bg-destructive/10 hover:text-destructive"
                      :disabled="proj.id === 'proj-default'"
                      :title="proj.id === 'proj-default' ? '默认项目不可删除' : '删除项目'"
                      @click="askDelete(proj)"
                    >
                      <Trash2 class="h-3 w-3" /> 删除
                    </UiButton>
                  </template>
                </div>
              </td>
            </tr>
          </tbody>
        </table>
      </div>
    </UiCard>

    <!-- Create / Edit Project Dialog -->
    <UiDialog
      v-model:open="modalOpen"
      :title="editingProject ? '编辑项目配置' : '新建项目'"
      description="配置项目名称、技术栈标识与独立的日志保留周期。"
    >
      <form id="project-form" class="space-y-4" @submit.prevent="handleSave">
        <div class="space-y-1.5">
          <label class="text-xs font-medium text-foreground">项目名称 <span class="text-destructive">*</span></label>
          <UiInput v-model="form.name" placeholder="例如：订单中心 API、管理后台前端" :maxlength="64" />
        </div>
        <div class="space-y-1.5">
          <label class="text-xs font-medium text-foreground">技术栈 / 平台 <span class="text-destructive">*</span></label>
          <UiSelect v-model="form.platform" :options="platformOptions" aria-label="技术栈平台" />
        </div>
        <div class="space-y-1.5">
          <label class="text-xs font-medium text-foreground">日志保留天数 <span class="text-destructive">*</span></label>
          <UiInput
            v-model="form.retentionDays"
            type="number"
            :min="1"
            :max="3650"
          >
            <template #suffix><span class="text-xs text-muted-foreground">天</span></template>
          </UiInput>
          <p class="text-[11px] text-muted-foreground">每个项目的过期清理任务将按此天数独立执行（1 ~ 3650 天）</p>
        </div>
        <div class="space-y-1.5">
          <label class="text-xs font-medium text-foreground">每日事件配额（0 为不限制）</label>
          <UiInput
            v-model="form.dailyEventQuota"
            type="number"
            :min="0"
            :max="1000000000"
          >
            <template #suffix><span class="text-xs text-muted-foreground">条/日</span></template>
          </UiInput>
          <p class="text-[11px] text-muted-foreground">按 UTC 自然日统计，超额后返回 HTTP 429 保护磁盘与其他生产项目</p>
        </div>
      </form>
      <template #footer>
        <UiButton variant="outline" size="sm" @click="modalOpen = false">取消</UiButton>
        <UiButton type="submit" form="project-form" size="sm" :loading="modalSubmitting">保存</UiButton>
      </template>
    </UiDialog>

    <!-- Rotate / Delete Confirm Dialog -->
    <UiConfirmDialog
      v-model:open="confirmState.open"
      :title="confirmState.mode === 'rotate' ? '确认轮换该项目的 API Key？' : `确认删除项目「${confirmState.target?.name || ''}」？`"
      :description="
        confirmState.mode === 'rotate'
          ? '轮换后旧密钥将立即失效，使用该密钥上报的应用需同步更新配置。'
          : '删除后该项目下所有日志事件、异常聚合、告警规则及成员授权将被永久清除，且无法恢复。'
      "
      :confirm-text="confirmState.mode === 'rotate' ? '确认轮换' : '确认删除'"
      :destructive="confirmState.mode === 'delete'"
      :loading="confirmState.working"
      @confirm="executeConfirm"
    />

    <!-- Interactive Onboarding Guide Sheet -->
    <ProjectOnboardingSheet
      v-model:open="onboardingOpen"
      :project="onboardingProject"
      :can-write="canWrite"
      @jump-trace="emit('jump-trace', $event)"
    />
  </div>
</template>
