<script setup lang="ts">
import { computed, onMounted, ref, watch } from 'vue';
import { toast } from 'vue-sonner';
import {
  Activity,
  AlertTriangle,
  CheckCircle2,
  Copy,
  Database,
  Globe,
  HardDrive,
  History,
  Loader2,
  RefreshCw,
  ShieldAlert,
  ShieldCheck,
  Trash2
} from 'lucide-vue-next';
import {
  api,
  formatDateTime,
  type AuditLogRecord,
  type SystemStorageInfo
} from '@/api';
import { getOrigin } from '@/lib/format';
import { copyWithToast, toastError, type BadgeVariant } from '@/lib/meta';
import UiCard from '@/components/ui/UiCard.vue';
import UiButton from '@/components/ui/UiButton.vue';
import UiBadge from '@/components/ui/UiBadge.vue';
import UiInput from '@/components/ui/UiInput.vue';
import UiSelect from '@/components/ui/UiSelect.vue';
import UiConfirmDialog from '@/components/ui/UiConfirmDialog.vue';
import UiTabs from '@/components/ui/UiTabs.vue';
import UiLoadingOverlay from '@/components/ui/UiLoadingOverlay.vue';
import UiPagination from '@/components/ui/UiPagination.vue';

const activeTab = ref<'status' | 'audit'>('status');
const tabOptions = [
  { value: 'status', label: '运行状态与配置' },
  { value: 'audit', label: '操作审计日志' }
];
const loading = ref(false);
const savingSettings = ref(false);
const purging = ref(false);
const purgeConfirmOpen = ref(false);
const info = ref<SystemStorageInfo | null>(null);
const publicBaseUrl = ref('');
let infoSeq = 0;
let auditSeq = 0;

// Audit logs tab state
const auditLoading = ref(false);
const auditLogs = ref<AuditLogRecord[]>([]);
const auditTotal = ref(0);
const auditPage = ref(1);
const auditPageSize = 25;
const auditActionFilter = ref('');
const auditActorFilter = ref('');

const auditActionOptions = [
  { label: '全部操作类型', value: '' },
  { label: '项目创建 (project.create)', value: 'project.create' },
  { label: '项目更新 (project.update)', value: 'project.update' },
  { label: '轮换 Key (project.rotate_key)', value: 'project.rotate_key' },
  { label: '项目删除 (project.delete)', value: 'project.delete' },
  { label: '用户创建 (user.create)', value: 'user.create' },
  { label: '用户更新 (user.update)', value: 'user.update' },
  { label: '密码重置 (user.reset_password)', value: 'user.reset_password' },
  { label: '密码修改 (auth.change_password)', value: 'auth.change_password' },
  { label: '用户删除 (user.delete)', value: 'user.delete' },
  { label: '吊销 MCP (user.revoke_mcp_token)', value: 'user.revoke_mcp_token' },
  { label: '告警新增 (alert.create)', value: 'alert.create' },
  { label: '告警更新 (alert.update)', value: 'alert.update' },
  { label: '告警启停 (alert.toggle)', value: 'alert.toggle' },
  { label: '告警删除 (alert.delete)', value: 'alert.delete' },
  { label: '日志导出 (logs.export)', value: 'logs.export' },
  { label: '系统设置 (system.settings_update)', value: 'system.settings_update' },
  { label: '过期清理 (system.retention_purge)', value: 'system.retention_purge' }
];

const metricsEndpointUrl = computed(() => `${getOrigin()}/metrics`);

async function loadInfo() {
  const seq = ++infoSeq;
  loading.value = true;
  try {
    const res = await api.getSystemStorage();
    if (seq !== infoSeq) return;
    info.value = res;
    publicBaseUrl.value = res.settings.publicBaseUrl ?? '';
  } catch (err) {
    if (seq !== infoSeq) return;
    toastError(err, '加载系统运维状态失败');
  } finally {
    if (seq === infoSeq) loading.value = false;
  }
}

async function loadAuditLogs(resetPage = false) {
  if (resetPage) auditPage.value = 1;
  const seq = ++auditSeq;
  auditLoading.value = true;
  try {
    const res = await api.getAuditLogs({
      action: auditActionFilter.value || undefined,
      actor: auditActorFilter.value.trim() || undefined,
      page: auditPage.value,
      pageSize: auditPageSize
    });
    if (seq !== auditSeq) return;
    auditLogs.value = res.items;
    auditTotal.value = res.totalCount;
  } catch (err) {
    if (seq !== auditSeq) return;
    toastError(err, '加载审计日志失败');
  } finally {
    if (seq === auditSeq) auditLoading.value = false;
  }
}

function useCurrentOrigin() {
  publicBaseUrl.value = getOrigin();
}

async function saveSettings() {
  if (savingSettings.value) return;
  savingSettings.value = true;
  try {
    const res = await api.updateSystemSettings({ publicBaseUrl: publicBaseUrl.value.trim() });
    publicBaseUrl.value = res.publicBaseUrl ?? '';
    if (info.value) {
      info.value = { ...info.value, settings: { ...info.value.settings, publicBaseUrl: res.publicBaseUrl ?? null } };
    }
    toast.success('控制台公开访问地址已保存，告警通知将附带详情深链');
  } catch (err) {
    toastError(err, '保存系统设置失败');
  } finally {
    savingSettings.value = false;
  }
}

async function runPurge() {
  purging.value = true;
  try {
    const res = await api.triggerRetentionPurge();
    toast.success(`过期清理完成，共回收 ${res.purgedEvents.toLocaleString()} 条过期日志事件`);
    purgeConfirmOpen.value = false;
    await loadInfo();
    if (activeTab.value === 'audit') await loadAuditLogs(true);
  } catch (err) {
    toastError(err, '执行数据清理失败');
  } finally {
    purging.value = false;
  }
}

function actionVariant(action: string): BadgeVariant {
  if (action.includes('delete') || action.includes('revoke') || action.includes('purge')) return 'rose';
  if (action.includes('rotate') || action.includes('reset') || action.includes('export')) return 'amber';
  if (action.includes('create')) return 'emerald';
  if (action.includes('settings')) return 'violet';
  return 'blue';
}

watch(activeTab, (tab) => {
  if (tab === 'audit') loadAuditLogs(true);
});
watch(auditActionFilter, () => {
  if (activeTab.value === 'audit') loadAuditLogs(true);
});
onMounted(loadInfo);
</script>

<template>
  <div class="space-y-4">
    <!-- Header -->
    <div class="flex flex-wrap items-center justify-between gap-3">
      <div>
        <h2 class="text-lg font-semibold tracking-tight text-foreground">系统运维</h2>
        <p class="mt-0.5 text-xs text-muted-foreground">
          监控存储拓扑与管线健康度、查看 Prometheus 指标、配置告警深链与操作审计日志
        </p>
      </div>
      <div class="flex items-center gap-2">
        <UiButton
          variant="outline"
          size="sm"
          :loading="activeTab === 'status' ? loading : auditLoading"
          @click="activeTab === 'status' ? loadInfo() : loadAuditLogs(false)"
        >
          <RefreshCw v-if="!(activeTab === 'status' ? loading : auditLoading)" class="h-3.5 w-3.5" /> 刷新
        </UiButton>
        <UiButton variant="outline" size="sm" @click="purgeConfirmOpen = true">
          <Trash2 class="h-3.5 w-3.5" /> 立即执行过期清理
        </UiButton>
      </div>
    </div>

    <UiTabs
      :model-value="activeTab"
      :options="tabOptions"
      @update:model-value="activeTab = $event as 'status' | 'audit'"
    >
      <template #icon="{ value }">
        <Activity v-if="value === 'status'" class="h-3.5 w-3.5" />
        <History v-else class="h-3.5 w-3.5" />
      </template>
    </UiTabs>

    <!-- Tab 1: System Health, Storage, PII Compliance & Runtime Settings -->
    <div v-if="activeTab === 'status'" class="space-y-4">
        <div v-if="loading && !info" class="flex items-center justify-center py-20 text-xs text-muted-foreground">
          <Loader2 class="mr-2 h-5 w-5 animate-spin text-primary" /> 正在获取系统运行状态…
        </div>

        <template v-else-if="info">
          <!-- Security Posture Warning Banner -->
          <div
            v-if="!info.security.requireApiKey || info.runtime.dropped > 0 || info.runtime.poisonQuarantined > 0"
            class="space-y-2"
          >
            <div
              v-if="!info.security.requireApiKey"
              class="flex items-start gap-2.5 rounded-xl border border-amber-500/35 bg-amber-500/[0.08] px-4 py-3 text-xs text-amber-800 dark:text-amber-300"
            >
              <ShieldAlert class="mt-0.5 h-4 w-4 shrink-0" />
              <div>
                <strong>匿名上报提醒：</strong>当前 <code class="rounded bg-amber-500/15 px-1 font-mono">SUNLOG_REQUIRE_API_KEY</code> 未开启（默认关闭），未携带 API Key 的上报请求将归入首个项目。正式生产部署建议在环境变量中设为 <code class="rounded bg-amber-500/15 px-1 font-mono">true</code>。
              </div>
            </div>
            <div
              v-if="info.runtime.dropped > 0 || info.runtime.poisonQuarantined > 0"
              class="flex items-start gap-2.5 rounded-xl border border-rose-500/35 bg-rose-500/[0.08] px-4 py-3 text-xs text-rose-700 dark:text-rose-300"
            >
              <AlertTriangle class="mt-0.5 h-4 w-4 shrink-0" />
              <div>
                <strong>管线异常计数：</strong>自启动以来已丢弃 <strong>{{ info.runtime.dropped }}</strong> 条事件、隔离毒丸 <strong>{{ info.runtime.poisonQuarantined }}</strong> 条，请检查队列容量或上游上报格式。
              </div>
            </div>
          </div>

          <!-- KPI Strip: Runtime Pipeline Telemetry -->
          <div class="grid grid-cols-2 gap-4 lg:grid-cols-5">
            <UiCard class="p-4">
              <div class="text-xs text-muted-foreground">服务健康状态</div>
              <div class="mt-2 flex items-center gap-2">
                <CheckCircle2 v-if="info.health.status === 'healthy'" class="h-5 w-5 text-emerald-500" />
                <AlertTriangle v-else class="h-5 w-5 text-rose-500" />
                <span class="font-mono text-lg font-bold uppercase text-foreground">{{ info.health.status }}</span>
              </div>
            </UiCard>

            <UiCard class="p-4">
              <div class="text-xs text-muted-foreground">累计入库事件</div>
              <div class="mt-2 text-2xl font-bold tabular-nums text-foreground">
                {{ info.runtime.ingested.toLocaleString() }}
              </div>
            </UiCard>

            <UiCard class="p-4">
              <div class="text-xs text-muted-foreground">内存队列 / Live Tail</div>
              <div class="mt-2 text-2xl font-bold tabular-nums text-primary">
                {{ info.runtime.queued.toLocaleString() }} <span class="text-sm font-normal text-muted-foreground">/ {{ info.runtime.liveTailSubscribers ?? 0 }}</span>
              </div>
            </UiCard>

            <UiCard class="p-4">
              <div class="text-xs text-muted-foreground">去重跳过 / 配额拦截</div>
              <div class="mt-2 text-2xl font-bold tabular-nums text-foreground">
                {{ info.runtime.duplicatesSkipped.toLocaleString() }} <span class="text-sm font-normal text-muted-foreground">/ {{ (info.runtime.quotaDropped ?? 0).toLocaleString() }}</span>
              </div>
            </UiCard>

            <UiCard class="p-4">
              <div class="text-xs text-muted-foreground">丢弃 / 隔离毒丸</div>
              <div
                class="mt-2 text-2xl font-bold tabular-nums"
                :class="info.runtime.dropped + info.runtime.poisonQuarantined > 0 ? 'text-rose-500' : 'text-emerald-600 dark:text-emerald-400'"
              >
                {{ info.runtime.dropped }} / {{ info.runtime.poisonQuarantined }}
              </div>
            </UiCard>
          </div>

          <!-- Storage Topology & Pipeline Configuration -->
          <div class="grid grid-cols-1 gap-4 lg:grid-cols-2">
            <UiCard class="p-5 space-y-4">
              <div class="flex items-center justify-between">
                <div class="flex items-center gap-2 text-sm font-semibold text-foreground">
                  <Database class="h-4 w-4 text-primary" /> 存储引擎拓扑与运维端点
                </div>
                <UiBadge :variant="info.topology.isHybridMode ? 'violet' : 'blue'">
                  {{ info.topology.isHybridMode ? '混合 OLAP 架构' : '单库一体化架构' }}
                </UiBadge>
              </div>
              <div class="divide-y divide-border rounded-lg border border-border text-xs">
                <div class="flex items-center justify-between px-3.5 py-2.5">
                  <span class="text-muted-foreground">元数据与异常存储（Metadata）</span>
                  <div class="flex items-center gap-2">
                    <UiBadge variant="blue" class="font-mono uppercase">{{ info.topology.metadataProvider }}</UiBadge>
                    <UiBadge :variant="info.health.metadataHealthy ? 'emerald' : 'rose'">
                      {{ info.health.metadataHealthy ? '正常' : '异常' }}
                    </UiBadge>
                  </div>
                </div>
                <div class="flex items-center justify-between px-3.5 py-2.5">
                  <span class="text-muted-foreground">事件与日志存储（Events）</span>
                  <div class="flex items-center gap-2">
                    <UiBadge variant="cyan" class="font-mono uppercase">{{ info.topology.eventProvider }}</UiBadge>
                    <UiBadge :variant="info.health.eventStoreHealthy ? 'emerald' : 'rose'">
                      {{ info.health.eventStoreHealthy ? '正常' : '异常' }}
                    </UiBadge>
                  </div>
                </div>
                <div class="flex items-center justify-between px-3.5 py-2.5">
                  <span class="text-muted-foreground">内置 MCP Server 端点</span>
                  <code class="rounded bg-muted px-2 py-0.5 font-mono text-foreground">{{ info.mcp.endpoint }}</code>
                </div>
                <div class="flex items-center justify-between gap-2 px-3.5 py-2.5">
                  <span class="text-muted-foreground">Prometheus 指标端点</span>
                  <div class="flex items-center gap-1.5">
                    <code class="rounded bg-muted px-2 py-0.5 font-mono text-foreground">/metrics</code>
                    <UiBadge :variant="info.security.allowAnonymousMetrics ? 'amber' : 'emerald'">
                      {{ info.security.allowAnonymousMetrics ? '匿名开放' : info.security.metricsTokenConfigured ? 'Token / Admin' : '仅 Admin' }}
                    </UiBadge>
                    <UiButton variant="ghost" size="icon-sm" title="复制 /metrics 地址" @click="copyWithToast(metricsEndpointUrl, 'Prometheus 指标地址')">
                      <Copy class="h-3 w-3 text-muted-foreground" />
                    </UiButton>
                  </div>
                </div>
                <div class="flex items-center justify-between px-3.5 py-2.5">
                  <span class="text-muted-foreground">探针采样时间</span>
                  <span class="font-mono text-muted-foreground">{{ formatDateTime(info.health.utcTime) }}</span>
                </div>
              </div>
            </UiCard>

            <UiCard class="p-5 space-y-4">
              <div class="flex items-center gap-2 text-sm font-semibold text-foreground">
                <HardDrive class="h-4 w-4 text-primary" /> 摄取管线与安全基线
              </div>
              <div class="divide-y divide-border rounded-lg border border-border text-xs">
                <div class="flex items-center justify-between px-3.5 py-2.5">
                  <span class="text-muted-foreground">队列上限 / 批大小 / 刷盘间隔</span>
                  <span class="font-mono text-foreground">
                    {{ info.pipeline.channelCapacity.toLocaleString() }} / {{ info.pipeline.batchSize }} / {{ info.pipeline.flushIntervalMs }}ms
                  </span>
                </div>
                <div class="flex items-center justify-between px-3.5 py-2.5">
                  <span class="text-muted-foreground">本地磁盘 WAL 抗宕机缓冲</span>
                  <UiBadge :variant="info.pipeline.enableDiskWal ? 'emerald' : 'amber'">
                    {{ info.pipeline.enableDiskWal ? '已启用' : '未启用' }}
                  </UiBadge>
                </div>
                <div class="flex items-center justify-between px-3.5 py-2.5">
                  <span class="text-muted-foreground">常规日志采样率 / 每分钟限流</span>
                  <span class="font-mono text-foreground">
                    {{ Math.round(info.pipeline.infoSampleRate * 100) }}% · {{ info.security.ingestRateLimitPerMinute.toLocaleString() }} req/min
                  </span>
                </div>
                <div class="flex items-center justify-between px-3.5 py-2.5">
                  <span class="text-muted-foreground">认证鉴权 / 强制 API Key</span>
                  <div class="flex items-center gap-1.5">
                    <UiBadge :variant="info.security.authEnabled ? 'emerald' : 'rose'">
                      <ShieldCheck class="mr-0.5 h-3 w-3" /> {{ info.security.authEnabled ? '认证开启' : '认证关闭' }}
                    </UiBadge>
                    <UiBadge :variant="info.security.requireApiKey ? 'emerald' : 'amber'">
                      {{ info.security.requireApiKey ? '强制 Key' : '允许匿名' }}
                    </UiBadge>
                  </div>
                </div>
              </div>
            </UiCard>
          </div>

          <!-- Runtime Settings: PublicBaseUrl -->
          <UiCard class="p-5 space-y-3">
            <div class="flex items-center gap-2 text-sm font-semibold text-foreground">
              <Globe class="h-4 w-4 text-primary" /> 控制台公开访问地址（告警卡片深链）
            </div>
            <p class="text-xs text-muted-foreground">
              配置后，飞书 / 钉钉 / 企业微信 / Slack 与 Webhook 告警通知会自动附带可点击的「查看异常详情」跳转链接。也可通过环境变量 <code class="rounded bg-muted px-1 font-mono">SUNLOG_PUBLIC_BASE_URL</code> 设定默认值。
            </p>
            <form class="flex flex-wrap items-center gap-2" @submit.prevent="saveSettings">
              <UiInput
                v-model="publicBaseUrl"
                placeholder="例如：https://sunlog.internal.company.com"
                clearable
                class="min-w-[260px] flex-1"
                input-class="font-mono text-xs"
              />
              <UiButton type="button" variant="outline" size="sm" @click="useCurrentOrigin">
                填入当前域名
              </UiButton>
              <UiButton type="submit" size="sm" :loading="savingSettings">
                保存地址
              </UiButton>
            </form>
          </UiCard>
        </template>
    </div>

    <!-- Tab 2: Security & Operations Audit Logs -->
    <div v-else class="space-y-4">
        <UiCard class="overflow-hidden">
          <div class="flex flex-wrap items-center justify-between gap-2 border-b border-border p-4">
            <div class="flex flex-wrap items-center gap-2">
              <div class="w-[220px]">
                <UiSelect v-model="auditActionFilter" :options="auditActionOptions" size="sm" aria-label="操作类型筛选" />
              </div>
              <UiInput
                v-model="auditActorFilter"
                placeholder="按操作人用户名…"
                clearable
                class="w-[185px]"
                @enter="loadAuditLogs(true)"
                @clear="loadAuditLogs(true)"
              />
              <UiButton variant="outline" size="sm" @click="loadAuditLogs(true)">查询</UiButton>
            </div>
            <span class="text-xs text-muted-foreground">
              保留最近 90 天 · 共 <strong class="font-semibold text-foreground">{{ auditTotal }}</strong> 条审计记录
            </span>
          </div>

          <div class="relative overflow-x-auto">
            <UiLoadingOverlay :show="auditLoading" />

            <table class="w-full min-w-[780px] border-collapse text-left text-xs">
              <thead>
                <tr class="border-b border-border bg-muted/40 text-[11px] font-medium text-muted-foreground">
                  <th class="w-[150px] px-4 py-2.5">操作时间</th>
                  <th class="w-[120px] px-3 py-2.5">操作人</th>
                  <th class="w-[170px] px-3 py-2.5">动作类型</th>
                  <th class="px-3 py-2.5">操作摘要</th>
                  <th class="w-[120px] px-4 py-2.5 text-right">来源 IP</th>
                </tr>
              </thead>
              <tbody class="divide-y divide-border/70">
                <tr v-if="auditLogs.length === 0 && !auditLoading">
                  <td colspan="5" class="py-14 text-center text-muted-foreground">
                    暂无符合条件的审计日志记录
                  </td>
                </tr>
                <tr v-for="log in auditLogs" :key="log.id" class="hover:bg-muted/35">
                  <td class="px-4 py-2.5 font-mono text-[11px] text-muted-foreground whitespace-nowrap">
                    {{ formatDateTime(log.createdAt) }}
                  </td>
                  <td class="px-3 py-2.5 font-mono font-medium text-foreground whitespace-nowrap">
                    @{{ log.actorUsername }}
                  </td>
                  <td class="px-3 py-2.5 whitespace-nowrap">
                    <UiBadge :variant="actionVariant(log.action)" class="font-mono text-[11px]">
                      {{ log.action }}
                    </UiBadge>
                  </td>
                  <td class="px-3 py-2.5 text-foreground">{{ log.summary }}</td>
                  <td class="px-4 py-2.5 text-right font-mono text-[11px] text-muted-foreground whitespace-nowrap">
                    {{ log.clientIp || '-' }}
                  </td>
                </tr>
              </tbody>
            </table>
          </div>

          <UiPagination
            v-if="auditTotal > auditPageSize"
            :page="auditPage"
            :total="auditTotal"
            :page-size="auditPageSize"
            :loading="auditLoading"
            class="border-t border-border px-4 py-2.5"
            @change="auditPage = $event; loadAuditLogs(false)"
          />
        </UiCard>
    </div>

    <UiConfirmDialog
      v-model:open="purgeConfirmOpen"
      title="确认立即执行过期数据清理？"
      description="系统将按各项目配置的日志保留天数清理过期事件与堆栈去重索引，并清理 30 天前的告警发送历史与 90 天前的审计日志。该操作不可恢复。"
      confirm-text="立即清理"
      destructive
      :loading="purging"
      @confirm="runPurge"
    />
  </div>
</template>
