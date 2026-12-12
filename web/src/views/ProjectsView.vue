<script setup lang="ts">
import { computed, onMounted, reactive, ref } from 'vue';
import { toast } from 'vue-sonner';
import {
  Copy,
  Eye,
  EyeOff,
  FolderKanban,
  KeyRound,
  Loader2,
  Pencil,
  Plus,
  RefreshCw,
  Search,
  Trash2
} from 'lucide-vue-next';
import { api, formatDateTime, isUnauthorizedError, type ProjectInfo, type SourceMapArtifact } from '@/api';
import { copyTextToClipboard } from '@/lib/utils';
import UiCard from '@/components/ui/UiCard.vue';
import UiButton from '@/components/ui/UiButton.vue';
import UiBadge from '@/components/ui/UiBadge.vue';
import UiInput from '@/components/ui/UiInput.vue';
import UiSelect from '@/components/ui/UiSelect.vue';
import UiDialog from '@/components/ui/UiDialog.vue';
import UiConfirmDialog from '@/components/ui/UiConfirmDialog.vue';

const props = defineProps<{
  isAdmin: boolean;
}>();

const emit = defineEmits<{
  (e: 'projects-changed'): void;
}>();

const loading = ref(false);
const projects = ref<ProjectInfo[]>([]);
const sourceMaps = ref<SourceMapArtifact[]>([]);
const searchQuery = ref('');
const platformFilter = ref('');
const revealedKeys = reactive<Record<string, boolean>>({});
const rotatingId = ref<string | null>(null);

// Create / Edit Dialog
const modalOpen = ref(false);
const modalSubmitting = ref(false);
const editingProject = ref<ProjectInfo | null>(null);
const form = reactive<{
  name: string;
  platform: string;
  retentionDays: string | number;
}>({
  name: '',
  platform: 'dotnet',
  retentionDays: 30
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

function platformVariant(p: string): 'blue' | 'amber' | 'emerald' | 'cyan' | 'violet' | 'muted' {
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

const sourceMapCountByProject = computed(() => {
  const counts: Record<string, number> = {};
  for (const sm of sourceMaps.value) {
    counts[sm.projectId] = (counts[sm.projectId] || 0) + 1;
  }
  return counts;
});

const filteredProjects = computed(() => {
  const q = searchQuery.value.trim().toLowerCase();
  return projects.value.filter((p) => {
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

async function loadData() {
  loading.value = true;
  try {
    const [pList, smList] = await Promise.all([api.getProjects(), api.getSourceMaps().catch(() => [])]);
    projects.value = pList;
    sourceMaps.value = smList;
  } catch (err) {
    if (!isUnauthorizedError(err)) {
      toast.error(err instanceof Error ? err.message : '加载项目列表失败');
    }
  } finally {
    loading.value = false;
  }
}

function isMaskedKey(key: string): boolean {
  return !key || key.includes('***') || key.includes('•••');
}

function displayKey(project: ProjectInfo): string {
  if (isMaskedKey(project.apiKey)) return project.apiKey || '已隐藏';
  if (revealedKeys[project.id]) return project.apiKey;
  return `${project.apiKey.slice(0, 8)}••••••••••••${project.apiKey.slice(-4)}`;
}

async function copyText(text: string, label: string) {
  const ok = await copyTextToClipboard(text);
  if (ok) toast.success(`已复制${label}`);
  else toast.warning('当前浏览器环境不支持自动复制');
}

function openCreateModal() {
  editingProject.value = null;
  form.name = '';
  form.platform = 'dotnet';
  form.retentionDays = 30;
  modalOpen.value = true;
}

function openEditModal(project: ProjectInfo) {
  editingProject.value = project;
  form.name = project.name;
  form.platform = project.platform;
  form.retentionDays = project.retentionDays;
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
  modalSubmitting.value = true;
  try {
    if (editingProject.value) {
      await api.updateProject(editingProject.value.id, {
        name: trimmedName,
        platform: form.platform,
        retentionDays: days
      });
      toast.success('项目配置已更新');
    } else {
      await api.createProject({
        name: trimmedName,
        platform: form.platform,
        retentionDays: days
      });
      toast.success(`项目「${trimmedName}」创建成功`);
    }
    modalOpen.value = false;
    await loadData();
    emit('projects-changed');
  } catch (err) {
    if (!isUnauthorizedError(err)) {
      toast.error(err instanceof Error ? err.message : '保存项目失败');
    }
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
      rotatingId.value = project.id;
      const updated = await api.rotateProjectKey(project.id);
      const idx = projects.value.findIndex((p) => p.id === project.id);
      if (idx >= 0) projects.value[idx] = updated;
      revealedKeys[project.id] = true;
      toast.success('API Key 已轮换，请及时更新应用配置');
    } else {
      await api.deleteProject(project.id);
      toast.success(`已删除项目「${project.name}」`);
      await loadData();
    }
    confirmState.open = false;
    emit('projects-changed');
  } catch (err) {
    if (!isUnauthorizedError(err)) {
      toast.error(err instanceof Error ? err.message : '操作失败');
    }
  } finally {
    rotatingId.value = null;
    confirmState.working = false;
  }
}

onMounted(loadData);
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
        <UiButton variant="outline" size="sm" :loading="loading" @click="loadData">
          <RefreshCw v-if="!loading" class="h-3.5 w-3.5" />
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
        <div v-if="loading" class="absolute inset-0 z-10 flex items-center justify-center bg-card/60 backdrop-blur-[1px]">
          <Loader2 class="h-5 w-5 animate-spin text-primary" />
        </div>

        <table class="w-full min-w-[960px] border-collapse text-left text-xs">
          <thead>
            <tr class="border-b border-border bg-muted/40 text-[11px] font-medium text-muted-foreground">
              <th class="w-[240px] px-4 py-2.5">项目名称</th>
              <th class="w-[170px] px-3 py-2.5">项目 ID</th>
              <th class="w-[330px] px-3 py-2.5">API Key（上报凭证）</th>
              <th class="w-[115px] px-3 py-2.5">日志保留</th>
              <th class="w-[105px] px-3 py-2.5">SourceMap</th>
              <th class="w-[155px] px-3 py-2.5">创建时间</th>
              <th v-if="isAdmin" class="w-[135px] px-4 py-2.5 text-right">操作</th>
            </tr>
          </thead>
          <tbody class="divide-y divide-border/70">
            <tr v-if="filteredProjects.length === 0 && !loading">
              <td :colspan="isAdmin ? 7 : 6" class="py-14 text-center text-muted-foreground">暂无匹配项目</td>
            </tr>
            <tr v-for="proj in filteredProjects" :key="proj.id" class="transition-colors hover:bg-muted/35">
              <td class="px-4 py-3">
                <div class="flex items-center gap-2.5">
                  <div class="flex h-8 w-8 shrink-0 items-center justify-center rounded-lg border border-primary/20 bg-primary/10 text-primary">
                    <FolderKanban class="h-4 w-4" />
                  </div>
                  <div class="min-w-0">
                    <div class="flex items-center gap-1.5">
                      <span class="truncate font-medium text-foreground">{{ proj.name }}</span>
                      <UiBadge :variant="platformVariant(proj.platform)">{{ proj.platform }}</UiBadge>
                    </div>
                    <div class="truncate font-mono text-[11px] text-muted-foreground">slug: {{ proj.slug }}</div>
                  </div>
                </div>
              </td>

              <td class="px-3 py-3">
                <div class="flex items-center gap-1">
                  <code class="rounded bg-muted px-1.5 py-0.5 font-mono text-[11px] text-foreground">{{ proj.id }}</code>
                  <UiButton variant="ghost" size="icon-sm" title="复制项目 ID" @click="copyText(proj.id, '项目 ID')">
                    <Copy class="h-3.5 w-3.5 text-muted-foreground" />
                  </UiButton>
                </div>
              </td>

              <td class="px-3 py-3">
                <div v-if="isMaskedKey(proj.apiKey)">
                  <UiBadge variant="muted">只读权限已隐藏密钥</UiBadge>
                </div>
                <div v-else class="flex items-center gap-1">
                  <code
                    class="rounded bg-muted px-2 py-0.5 font-mono text-[11px] text-foreground"
                    :class="revealedKeys[proj.id] ? 'select-all' : 'max-w-[195px] truncate'"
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
                  <UiButton variant="ghost" size="icon-sm" title="复制 API Key" @click="copyText(proj.apiKey, 'API Key')">
                    <Copy class="h-3.5 w-3.5 text-muted-foreground" />
                  </UiButton>
                  <UiButton
                    v-if="isAdmin"
                    variant="ghost"
                    size="icon-sm"
                    title="轮换 API Key"
                    :loading="rotatingId === proj.id"
                    @click="askRotateKey(proj)"
                  >
                    <KeyRound v-if="rotatingId !== proj.id" class="h-3.5 w-3.5 text-muted-foreground" />
                  </UiButton>
                </div>
              </td>

              <td class="px-3 py-3">
                <UiBadge variant="blue">{{ proj.retentionDays }} 天</UiBadge>
              </td>

              <td class="px-3 py-3">
                <UiBadge :variant="(sourceMapCountByProject[proj.id] || 0) > 0 ? 'emerald' : 'muted'">
                  {{ sourceMapCountByProject[proj.id] || 0 }} 份
                </UiBadge>
              </td>

              <td class="px-3 py-3 font-mono text-[11px] text-muted-foreground">
                {{ formatDateTime(proj.createdAt) }}
              </td>

              <td v-if="isAdmin" class="px-4 py-3 text-right">
                <div class="inline-flex items-center gap-1">
                  <UiButton variant="ghost" size="xs" @click="openEditModal(proj)">
                    <Pencil class="h-3 w-3" /> 编辑
                  </UiButton>
                  <UiButton
                    variant="ghost"
                    size="xs"
                    class="text-destructive hover:bg-destructive/10 hover:text-destructive"
                    :disabled="proj.id === 'proj-default' || proj.id === 'default'"
                    :title="proj.id === 'proj-default' ? '默认项目不可删除' : '删除项目'"
                    @click="askDelete(proj)"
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
          : '删除后该项目配置与关联成员授权将被移除，且无法恢复。'
      "
      :confirm-text="confirmState.mode === 'rotate' ? '确认轮换' : '确认删除'"
      :destructive="confirmState.mode === 'delete'"
      :loading="confirmState.working"
      @confirm="executeConfirm"
    />
  </div>
</template>
