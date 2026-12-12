<script setup lang="ts">
import { computed, onMounted, reactive, ref, watch } from 'vue';
import { toast } from 'vue-sonner';
import {
  Bell,
  CheckCircle2,
  Clock,
  Loader2,
  Pencil,
  Plus,
  RefreshCw,
  Send,
  Trash2
} from 'lucide-vue-next';
import {
  api,
  formatRelativeTime,
  isUnauthorizedError,
  type AlertRule,
  type AlertTriggerType,
  type ProjectInfo
} from '@/api';
import UiCard from '@/components/ui/UiCard.vue';
import UiButton from '@/components/ui/UiButton.vue';
import UiBadge from '@/components/ui/UiBadge.vue';
import UiInput from '@/components/ui/UiInput.vue';
import UiSelect from '@/components/ui/UiSelect.vue';
import UiSwitch from '@/components/ui/UiSwitch.vue';
import UiDialog from '@/components/ui/UiDialog.vue';
import UiConfirmDialog from '@/components/ui/UiConfirmDialog.vue';

const props = defineProps<{
  projects: ProjectInfo[];
  selectedProjectId?: string;
  isAdmin: boolean;
  canWrite: boolean;
}>();

const loading = ref(false);
const rules = ref<AlertRule[]>([]);
const projectFilter = ref(props.selectedProjectId || '');
const testingId = ref<string | null>(null);
const togglingId = ref<string | null>(null);

// Create / Edit Dialog
const modalOpen = ref(false);
const modalSubmitting = ref(false);
const editingId = ref<string | null>(null);

const form = reactive<{
  name: string;
  projectId: string;
  triggerType: AlertTriggerType;
  windowMinutes: string | number;
  threshold: string | number;
  cooldownMinutes: string | number;
  channelType: string;
  webhookUrl: string;
  enabled: boolean;
}>({
  name: '',
  projectId: '*',
  triggerType: 'firstSeen',
  windowMinutes: 5,
  threshold: 20,
  cooldownMinutes: 15,
  channelType: 'feishu',
  webhookUrl: '',
  enabled: true
});

// Delete Confirm
const deleteDialog = reactive<{ open: boolean; target: AlertRule | null; working: boolean }>({
  open: false,
  target: null,
  working: false
});

const triggerOptions = [
  { label: '新异常首次出现（First Seen）', value: 'firstSeen' },
  { label: '已修复异常回归（Regression）', value: 'regression' },
  { label: '窗口内错误突增（Spike Rate）', value: 'spikeRate' }
];

const channelOptions = [
  { label: '飞书机器人（Feishu）', value: 'feishu' },
  { label: '钉钉机器人（DingTalk）', value: 'dingtalk' },
  { label: '企业微信（WeCom）', value: 'wecom' },
  { label: 'Slack Incoming Webhook', value: 'slack' },
  { label: '通用 JSON Webhook', value: 'webhook' }
];

const channelMeta: Record<string, { label: string; variant: 'blue' | 'cyan' | 'emerald' | 'violet' | 'muted' }> = {
  feishu: { label: '飞书', variant: 'blue' },
  dingtalk: { label: '钉钉', variant: 'cyan' },
  wecom: { label: '企业微信', variant: 'emerald' },
  slack: { label: 'Slack', variant: 'violet' },
  webhook: { label: 'Webhook', variant: 'muted' }
};

const triggerMeta: Record<AlertTriggerType, { label: string; variant: 'blue' | 'amber' | 'rose' }> = {
  firstSeen: { label: '首次出现', variant: 'blue' },
  regression: { label: '异常回归', variant: 'amber' },
  spikeRate: { label: '错误突增', variant: 'rose' }
};

const projectMap = computed(() => {
  const m: Record<string, string> = {};
  for (const p of props.projects) m[p.id] = p.name;
  return m;
});

const hasGlobalRules = computed(() => props.isAdmin || rules.value.some((r) => r.projectId === '*'));

const filterProjectOptions = computed(() => [
  { label: '全部项目规则', value: '' },
  ...(hasGlobalRules.value ? [{ label: '仅全局生效 (*)', value: '*' }] : []),
  ...props.projects.map((p) => ({ label: p.name, value: p.id }))
]);

const formProjectOptions = computed(() => [
  ...(props.isAdmin ? [{ label: '全部项目（全局生效）', value: '*' }] : []),
  ...props.projects.map((p) => ({ label: p.name, value: p.id }))
]);

const filteredRules = computed(() => {
  if (!projectFilter.value) return rules.value;
  if (projectFilter.value === '*') return rules.value.filter((r) => r.projectId === '*');
  // Include global '*' rules when filtering by a specific project since they also apply to that project
  return rules.value.filter((r) => r.projectId === projectFilter.value || r.projectId === '*');
});

const enabledCount = computed(() => filteredRules.value.filter((r) => r.enabled).length);
const latestTriggered = computed(() => {
  const triggered = filteredRules.value
    .map((r) => r.lastTriggeredAt)
    .filter((t): t is string => Boolean(t))
    .sort((a, b) => new Date(b).getTime() - new Date(a).getTime());
  return triggered.length ? formatRelativeTime(triggered[0]) : '暂无触发记录';
});

const canCreateRule = computed(() => props.canWrite && (props.isAdmin || props.projects.length > 0));

function canEditRule(rule: AlertRule): boolean {
  if (!props.canWrite) return false;
  return props.isAdmin || rule.projectId !== '*';
}

async function loadRules() {
  loading.value = true;
  try {
    rules.value = await api.getAlerts();
  } catch (err) {
    if (!isUnauthorizedError(err)) {
      toast.error(err instanceof Error ? err.message : '加载告警规则失败');
    }
  } finally {
    loading.value = false;
  }
}

function openCreateModal() {
  if (!canCreateRule.value) return;
  editingId.value = null;
  form.name = '';
  form.projectId = props.isAdmin
    ? (props.selectedProjectId || '*')
    : (props.selectedProjectId || props.projects[0]?.id || '');
  form.triggerType = 'firstSeen';
  form.windowMinutes = 5;
  form.threshold = 20;
  form.cooldownMinutes = 15;
  form.channelType = 'feishu';
  form.webhookUrl = '';
  form.enabled = true;
  modalOpen.value = true;
}

function openEditModal(rule: AlertRule) {
  editingId.value = rule.id;
  form.name = rule.name;
  form.projectId = rule.projectId;
  form.triggerType = rule.triggerType;
  form.windowMinutes = rule.windowMinutes;
  form.threshold = rule.threshold;
  form.cooldownMinutes = rule.cooldownMinutes;
  form.channelType = rule.channelType;
  form.webhookUrl = rule.webhookUrl;
  form.enabled = rule.enabled;
  modalOpen.value = true;
}

async function handleSave() {
  if (!form.name.trim()) {
    toast.warning('请输入规则名称');
    return;
  }
  if (!form.projectId) {
    toast.warning('请选择作用项目');
    return;
  }
  if (!form.webhookUrl.trim() || !/^https?:\/\//i.test(form.webhookUrl.trim())) {
    toast.warning('请输入有效的 http(s) Webhook 地址');
    return;
  }
  const cooldown = Number(String(form.cooldownMinutes ?? '').trim());
  if (!Number.isFinite(cooldown) || cooldown < 1 || cooldown > 1440) {
    toast.warning('冷却时间需在 1 ~ 1440 分钟之间');
    return;
  }
  let winMin = 5;
  let thresh = 20;
  if (form.triggerType === 'spikeRate') {
    winMin = Number(String(form.windowMinutes ?? '').trim());
    thresh = Number(String(form.threshold ?? '').trim());
    if (!Number.isFinite(winMin) || winMin < 1 || winMin > 1440) {
      toast.warning('统计窗口需在 1 ~ 1440 分钟之间');
      return;
    }
    if (!Number.isFinite(thresh) || thresh < 1 || thresh > 100000) {
      toast.warning('触发阈值需在 1 ~ 100000 之间');
      return;
    }
  }
  modalSubmitting.value = true;
  try {
    await api.saveAlert({
      id: editingId.value || undefined,
      name: form.name.trim(),
      projectId: form.projectId,
      triggerType: form.triggerType,
      windowMinutes: Math.round(winMin),
      threshold: Math.round(thresh),
      cooldownMinutes: Math.round(cooldown),
      channelType: form.channelType,
      webhookUrl: form.webhookUrl.trim(),
      enabled: form.enabled
    });
    toast.success(editingId.value ? '告警规则已更新' : '告警规则创建成功');
    modalOpen.value = false;
    await loadRules();
  } catch (err) {
    if (!isUnauthorizedError(err)) {
      toast.error(err instanceof Error ? err.message : '保存告警规则失败');
    }
  } finally {
    modalSubmitting.value = false;
  }
}

async function handleToggle(rule: AlertRule) {
  togglingId.value = rule.id;
  try {
    const updated = await api.toggleAlert(rule.id);
    const idx = rules.value.findIndex((r) => r.id === rule.id);
    if (idx >= 0) rules.value[idx] = updated;
    toast.success(updated.enabled ? '已启用告警规则' : '已停用告警规则');
  } catch (err) {
    if (!isUnauthorizedError(err)) {
      toast.error(err instanceof Error ? err.message : '切换状态失败');
    }
  } finally {
    togglingId.value = null;
  }
}

async function handleTest(rule: AlertRule) {
  testingId.value = rule.id;
  try {
    const res = await api.testAlert(rule.id);
    if (res.success) {
      toast.success(`测试通知已送达 (HTTP ${res.statusCode})`);
    } else {
      toast.warning(`测试推送失败 (HTTP ${res.statusCode}): ${res.message}`);
    }
  } catch (err) {
    if (!isUnauthorizedError(err)) {
      toast.error(err instanceof Error ? err.message : '测试推送失败');
    }
  } finally {
    testingId.value = null;
  }
}

function askDelete(rule: AlertRule) {
  deleteDialog.target = rule;
  deleteDialog.open = true;
}

async function confirmDelete() {
  if (!deleteDialog.target) return;
  deleteDialog.working = true;
  try {
    await api.deleteAlert(deleteDialog.target.id);
    toast.success(`已删除告警规则「${deleteDialog.target.name}」`);
    deleteDialog.open = false;
    await loadRules();
  } catch (err) {
    if (!isUnauthorizedError(err)) {
      toast.error(err instanceof Error ? err.message : '删除失败');
    }
  } finally {
    deleteDialog.working = false;
  }
}

watch(
  () => props.selectedProjectId,
  (val) => {
    projectFilter.value = val || '';
  }
);

onMounted(loadRules);
</script>

<template>
  <div class="space-y-4">
    <!-- Page Header -->
    <div class="flex flex-wrap items-center justify-between gap-3">
      <div>
        <h2 class="text-lg font-semibold tracking-tight text-foreground">告警规则</h2>
        <p class="mt-0.5 text-xs text-muted-foreground">
          配置异常首次发现、已修复回归与错误突增策略，自动推送至飞书、钉钉、企微或 Webhook
        </p>
      </div>
      <div class="flex items-center gap-2">
        <UiButton variant="outline" size="sm" :loading="loading" @click="loadRules">
          <RefreshCw v-if="!loading" class="h-3.5 w-3.5" />
          刷新
        </UiButton>
        <UiButton v-if="canCreateRule" size="sm" @click="openCreateModal">
          <Plus class="h-3.5 w-3.5" />
          新建告警规则
        </UiButton>
      </div>
    </div>

    <!-- Summary KPI Strip -->
    <div class="grid grid-cols-1 gap-4 sm:grid-cols-3">
      <UiCard class="p-4">
        <div class="flex items-center justify-between text-xs text-muted-foreground">
          <span>告警规则总数</span>
          <Bell class="h-4 w-4 text-primary" />
        </div>
        <div class="mt-2 font-mono text-2xl font-bold tabular-nums text-foreground">{{ filteredRules.length }}</div>
      </UiCard>

      <UiCard class="p-4">
        <div class="flex items-center justify-between text-xs text-muted-foreground">
          <span>已启用规则</span>
          <CheckCircle2 class="h-4 w-4 text-emerald-500" />
        </div>
        <div class="mt-2 font-mono text-2xl font-bold tabular-nums text-emerald-600 dark:text-emerald-400">
          {{ enabledCount }}
        </div>
      </UiCard>

      <UiCard class="p-4">
        <div class="flex items-center justify-between text-xs text-muted-foreground">
          <span>最近告警触发</span>
          <Clock class="h-4 w-4 text-amber-500" />
        </div>
        <div class="mt-2 text-lg font-semibold text-foreground">{{ latestTriggered }}</div>
      </UiCard>
    </div>

    <!-- Rules Table Card -->
    <UiCard class="overflow-hidden">
      <div class="flex flex-wrap items-center justify-between gap-3 border-b border-border p-4">
        <div class="w-[220px]">
          <UiSelect v-model="projectFilter" :options="filterProjectOptions" aria-label="按项目筛选规则" />
        </div>
        <span class="text-xs text-muted-foreground">
          共 <strong class="font-semibold text-foreground">{{ filteredRules.length }}</strong> 条规则
        </span>
      </div>

      <div class="relative overflow-x-auto">
        <div v-if="loading" class="absolute inset-0 z-10 flex items-center justify-center bg-card/60 backdrop-blur-[1px]">
          <Loader2 class="h-5 w-5 animate-spin text-primary" />
        </div>

        <table class="w-full min-w-[920px] border-collapse text-left text-xs">
          <thead>
            <tr class="border-b border-border bg-muted/40 text-[11px] font-medium text-muted-foreground">
              <th class="w-[240px] px-4 py-2.5">规则名称</th>
              <th class="w-[140px] px-3 py-2.5">作用项目</th>
              <th class="w-[230px] px-3 py-2.5">触发条件与冷却</th>
              <th class="w-[115px] px-3 py-2.5">通知渠道</th>
              <th class="w-[115px] px-3 py-2.5">最近触发</th>
              <th class="w-[90px] px-3 py-2.5">启用状态</th>
              <th v-if="canWrite" class="w-[185px] px-4 py-2.5 text-right">操作</th>
            </tr>
          </thead>
          <tbody class="divide-y divide-border/70">
            <tr v-if="filteredRules.length === 0 && !loading">
              <td :colspan="canWrite ? 7 : 6" class="py-14 text-center text-muted-foreground">
                {{ canCreateRule ? '暂无告警规则，点击右上角「新建告警规则」添加通知策略' : '暂无匹配的告警规则' }}
              </td>
            </tr>
            <tr
              v-for="rule in filteredRules"
              :key="rule.id"
              v-memo="[rule.id, rule.name, rule.projectId, rule.triggerType, rule.windowMinutes, rule.threshold, rule.cooldownMinutes, rule.channelType, rule.webhookUrl, rule.enabled, rule.lastTriggeredAt, testingId === rule.id, togglingId === rule.id]"
              class="transition-colors hover:bg-muted/35"
            >
              <td class="px-4 py-3">
                <div class="max-w-[220px] truncate font-medium text-foreground">{{ rule.name }}</div>
                <div class="mt-0.5 max-w-[220px] truncate font-mono text-[11px] text-muted-foreground" :title="rule.webhookUrl">
                  {{ rule.webhookUrl }}
                </div>
              </td>
              <td class="px-3 py-3">
                <UiBadge v-if="rule.projectId === '*'" variant="violet">全部项目</UiBadge>
                <UiBadge v-else variant="blue">{{ projectMap[rule.projectId] || rule.projectId }}</UiBadge>
              </td>
              <td class="px-3 py-3">
                <div class="flex flex-wrap items-center gap-1.5">
                  <UiBadge :variant="triggerMeta[rule.triggerType]?.variant || 'muted'">
                    {{ triggerMeta[rule.triggerType]?.label || rule.triggerType }}
                  </UiBadge>
                  <span v-if="rule.triggerType === 'spikeRate'" class="text-muted-foreground">
                    {{ rule.windowMinutes }} 分钟内 ≥ {{ rule.threshold }} 次
                  </span>
                </div>
                <div class="mt-0.5 text-[11px] text-muted-foreground">冷却窗口：{{ rule.cooldownMinutes }} 分钟</div>
              </td>
              <td class="px-3 py-3">
                <UiBadge :variant="channelMeta[rule.channelType]?.variant || 'muted'">
                  {{ channelMeta[rule.channelType]?.label || rule.channelType }}
                </UiBadge>
              </td>
              <td class="px-3 py-3 text-muted-foreground">
                {{ rule.lastTriggeredAt ? formatRelativeTime(rule.lastTriggeredAt) : '尚未触发' }}
              </td>
              <td class="px-3 py-3">
                <UiSwitch
                  :model-value="rule.enabled"
                  :disabled="!canEditRule(rule) || togglingId === rule.id"
                  size="sm"
                  :aria-label="`切换规则 ${rule.name}`"
                  @change="handleToggle(rule)"
                />
              </td>
              <td v-if="canWrite" class="px-4 py-3 text-right">
                <div class="inline-flex items-center gap-1">
                  <UiButton v-if="canEditRule(rule)" variant="ghost" size="xs" :loading="testingId === rule.id" @click="handleTest(rule)">
                    <Send v-if="testingId !== rule.id" class="h-3 w-3" /> 测试
                  </UiButton>
                  <UiButton v-if="canEditRule(rule)" variant="ghost" size="xs" @click="openEditModal(rule)">
                    <Pencil class="h-3 w-3" /> 编辑
                  </UiButton>
                  <UiButton
                    v-if="canEditRule(rule)"
                    variant="ghost"
                    size="xs"
                    class="text-destructive hover:bg-destructive/10 hover:text-destructive"
                    @click="askDelete(rule)"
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

    <!-- Create / Edit Rule Dialog -->
    <UiDialog
      v-model:open="modalOpen"
      :title="editingId ? '编辑告警规则' : '新建告警规则'"
      description="规则触发后将自动执行原子冷却去重并推送告警卡片。"
      max-width="max-w-xl"
    >
      <form id="alert-form" class="space-y-4" @submit.prevent="handleSave">
        <div class="space-y-1.5">
          <label class="text-xs font-medium text-foreground">规则名称 <span class="text-destructive">*</span></label>
          <UiInput v-model="form.name" placeholder="例如：核心交易新异常飞书播报" />
        </div>

        <div class="grid grid-cols-1 gap-3 sm:grid-cols-2">
          <div class="space-y-1.5">
            <label class="text-xs font-medium text-foreground">作用项目 <span class="text-destructive">*</span></label>
            <UiSelect v-model="form.projectId" :options="formProjectOptions" aria-label="作用项目" />
          </div>
          <div class="space-y-1.5">
            <label class="text-xs font-medium text-foreground">触发条件 <span class="text-destructive">*</span></label>
            <UiSelect
              :model-value="form.triggerType"
              :options="triggerOptions"
              aria-label="触发条件"
              @update:model-value="form.triggerType = String($event) as AlertTriggerType"
            />
          </div>
        </div>

        <div v-if="form.triggerType === 'spikeRate'" class="grid grid-cols-1 gap-3 sm:grid-cols-2">
          <div class="space-y-1.5">
            <label class="text-xs font-medium text-foreground">统计窗口（分钟） <span class="text-destructive">*</span></label>
            <UiInput
              v-model="form.windowMinutes"
              type="number"
              :min="1"
              :max="1440"
            />
          </div>
          <div class="space-y-1.5">
            <label class="text-xs font-medium text-foreground">触发阈值（异常次数） <span class="text-destructive">*</span></label>
            <UiInput
              v-model="form.threshold"
              type="number"
              :min="1"
              :max="100000"
            />
          </div>
        </div>

        <div class="grid grid-cols-1 gap-3 sm:grid-cols-2">
          <div class="space-y-1.5">
            <label class="text-xs font-medium text-foreground">通知渠道 <span class="text-destructive">*</span></label>
            <UiSelect v-model="form.channelType" :options="channelOptions" aria-label="通知渠道" />
          </div>
          <div class="space-y-1.5">
            <label class="text-xs font-medium text-foreground">冷却时间（分钟） <span class="text-destructive">*</span></label>
            <UiInput
              v-model="form.cooldownMinutes"
              type="number"
              :min="1"
              :max="1440"
            />
          </div>
        </div>

        <div class="space-y-1.5">
          <label class="text-xs font-medium text-foreground">Webhook 回调地址 <span class="text-destructive">*</span></label>
          <UiInput v-model="form.webhookUrl" placeholder="https://open.feishu.cn/open-apis/bot/v2/hook/..." />
        </div>

        <div class="flex items-center justify-between rounded-lg border border-border bg-muted/30 px-3.5 py-2.5">
          <div>
            <div class="text-xs font-medium text-foreground">启用该告警规则</div>
            <div class="text-[11px] text-muted-foreground">关闭后保留配置但暂停自动推送</div>
          </div>
          <UiSwitch v-model="form.enabled" aria-label="启用规则" />
        </div>
      </form>
      <template #footer>
        <UiButton variant="outline" size="sm" @click="modalOpen = false">取消</UiButton>
        <UiButton type="submit" form="alert-form" size="sm" :loading="modalSubmitting">保存规则</UiButton>
      </template>
    </UiDialog>

    <!-- Delete Confirm Dialog -->
    <UiConfirmDialog
      v-model:open="deleteDialog.open"
      :title="`确认删除告警规则「${deleteDialog.target?.name || ''}」？`"
      description="删除后该规则将立即停止监听与通知推送。"
      confirm-text="确认删除"
      destructive
      :loading="deleteDialog.working"
      @confirm="confirmDelete"
    />
  </div>
</template>
