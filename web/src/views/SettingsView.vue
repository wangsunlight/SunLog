<script setup lang="ts">
import { computed, onMounted, ref } from 'vue';
import {
  Bell,
  Database,
  Plus,
  Trash2,
  Send,
  ShieldCheck,
  Cpu,
  HardDrive,
  ArrowRight,
  Copy,
  Check,
  Layers,
  Power,
  Pencil
} from 'lucide-vue-next';
import { api, type AlertRule, type AlertTriggerType, type StorageSystemInfo } from '@/api';
import { useToast } from '@/composables/useToast';

const toast = useToast();
const rules = ref<AlertRule[]>([]);
const storageInfo = ref<StorageSystemInfo | null>(null);
const selectedDriverId = ref<string>('sqlite');
const copiedCmd = ref(false);
const showForm = ref(false);
const editingRuleId = ref<string>('');
const formError = ref('');

const form = ref({
  name: '',
  triggerType: 'firstSeen' as AlertTriggerType,
  channelType: 'feishu',
  webhookUrl: '',
  windowMinutes: 5,
  threshold: 10,
  cooldownMinutes: 15
});

const driverDeployRecipes: Record<string, { title: string; command: string; envHint: string }> = {
  sqlite: {
    title: 'SQLite 3 默认零配置部署（单容器内置 WAL + FTS5）',
    command: 'docker compose up -d',
    envHint: 'SUNLOG_STORAGE_PROVIDER=sqlite'
  },
  mysql: {
    title: 'MySQL 8+ 一键编排（InnoDB + FULLTEXT 全文索引）',
    command: 'docker compose -f docker-compose.databases.yml --profile mysql up -d',
    envHint: 'SUNLOG_STORAGE_PROVIDER=mysql | SUNLOG_STORAGE_CONNECTION="Server=mysql;Database=sunlog;..."'
  },
  postgres: {
    title: 'PostgreSQL 15+ 一键编排（Binary COPY + JSONB + GIN 索引）',
    command: 'docker compose -f docker-compose.databases.yml --profile postgres up -d',
    envHint: 'SUNLOG_STORAGE_PROVIDER=postgres | SUNLOG_STORAGE_CONNECTION="Host=postgres;Database=sunlog;..."'
  },
  clickhouse: {
    title: 'PostgreSQL 元数据 + ClickHouse 海量 OLAP 混合部署（亿级/天）',
    command: 'docker compose -f docker-compose.databases.yml --profile clickhouse up -d',
    envHint: 'SUNLOG_STORAGE_PROVIDER=postgres | SUNLOG_EVENT_PROVIDER=clickhouse'
  },
  doris: {
    title: 'MySQL 元数据 + Apache Doris 实时分析数仓部署（HTTP Stream Load + 倒排索引）',
    command: 'docker compose -f docker-compose.databases.yml --profile doris up -d',
    envHint: 'SUNLOG_STORAGE_PROVIDER=mysql | SUNLOG_EVENT_PROVIDER=doris | SUNLOG_DORIS_STREAM_LOAD_URL=http://doris:8030'
  }
};

const activeRecipe = computed(() => driverDeployRecipes[selectedDriverId.value] ?? driverDeployRecipes.sqlite);

async function loadAll() {
  try {
    const [a, s] = await Promise.all([api.getAlerts(), api.getStorageInfo()]);
    rules.value = a;
    storageInfo.value = s;
    selectedDriverId.value = s.topology.eventProvider || 'sqlite';
  } catch (err) {
    toast.error(`加载系统配置失败: ${err instanceof Error ? err.message : String(err)}`);
  }
}

async function copyDeployCmd() {
  try {
    await navigator.clipboard.writeText(activeRecipe.value.command);
    copiedCmd.value = true;
    toast.success('Docker 启动命令已复制');
    setTimeout(() => (copiedCmd.value = false), 1800);
  } catch {
    toast.error('复制失败');
  }
}

function startCreateRule() {
  editingRuleId.value = '';
  form.value = {
    name: '',
    triggerType: 'firstSeen',
    channelType: 'feishu',
    webhookUrl: '',
    windowMinutes: 5,
    threshold: 10,
    cooldownMinutes: 15
  };
  formError.value = '';
  showForm.value = !showForm.value;
}

function startEditRule(r: AlertRule) {
  editingRuleId.value = r.id;
  form.value = {
    name: r.name,
    triggerType: r.triggerType,
    channelType: r.channelType,
    webhookUrl: r.webhookUrl,
    windowMinutes: r.windowMinutes,
    threshold: r.threshold,
    cooldownMinutes: r.cooldownMinutes
  };
  formError.value = '';
  showForm.value = true;
}

async function createRule() {
  if (!form.value.name.trim() || !form.value.webhookUrl.trim()) {
    formError.value = '请完整填写规则名称与目标 Webhook 地址';
    return;
  }
  formError.value = '';
  try {
    const existing = rules.value.find((r) => r.id === editingRuleId.value);
    const saved = await api.saveAlert({
      ...(editingRuleId.value ? { id: editingRuleId.value } : {}),
      ...form.value,
      projectId: existing?.projectId ?? '*',
      enabled: existing?.enabled ?? true
    });
    if (editingRuleId.value) {
      rules.value = rules.value.map((r) => (r.id === saved.id ? saved : r));
      toast.success('告警规则已更新');
    } else {
      rules.value.unshift(saved);
      toast.success('告警规则已保存并启用');
    }
    editingRuleId.value = '';
    showForm.value = false;
    form.value.name = '';
    form.value.webhookUrl = '';
  } catch (err) {
    toast.error(`保存告警规则失败: ${err instanceof Error ? err.message : String(err)}`);
  }
}

async function toggleRule(r: AlertRule) {
  try {
    const updated = await api.toggleAlert(r.id);
    rules.value = rules.value.map((x) => (x.id === updated.id ? updated : x));
    toast.info(updated.enabled ? `已启用规则「${updated.name}」` : `已暂停规则「${updated.name}」`);
  } catch (err) {
    toast.error(`切换状态失败: ${err instanceof Error ? err.message : String(err)}`);
  }
}

async function removeRule(id: string) {
  try {
    await api.deleteAlert(id);
    rules.value = rules.value.filter((r) => r.id !== id);
    toast.success('已删除告警规则');
  } catch (err) {
    toast.error(`删除失败: ${err instanceof Error ? err.message : String(err)}`);
  }
}

async function testRule(id: string) {
  try {
    const res = await api.testAlert(id);
    if (res.success) toast.success(res.message);
    else toast.error(res.message);
  } catch (err) {
    toast.error(`测试发送失败: ${err instanceof Error ? err.message : String(err)}`);
  }
}

function triggerLabel(t: string) {
  switch (t) {
    case 'firstSeen': return '首次出现新异常';
    case 'regression': return '已修复异常回归';
    case 'spikeRate': return '短时突发激增';
    default: return t;
  }
}

function channelLabel(c: string) {
  switch (c) {
    case 'feishu': return '飞书机器人';
    case 'dingtalk': return '钉钉机器人';
    case 'wecom': return '企业微信';
    case 'slack': return 'Slack';
    default: return '通用 Webhook';
  }
}

onMounted(loadAll);
</script>

<template>
  <div class="sun-enter space-y-5">
    <!-- Multi-Database Architecture & Visual Dataflow -->
    <div v-if="storageInfo" class="sun-panel p-5 space-y-5">
      <div class="flex flex-wrap items-center justify-between gap-3">
        <div class="flex items-center gap-2.5">
          <div
            class="flex h-8 w-8 shrink-0 items-center justify-center rounded-lg"
            style="background: var(--brand-soft); color: var(--brand-primary)"
          >
            <Database class="h-4 w-4" aria-hidden="true" />
          </div>
          <div>
            <h2 class="text-sm font-bold" style="color: var(--text-primary)">可插拔五引擎存储拓扑</h2>
            <p class="text-xs" style="color: var(--text-muted)">
              默认 SQLite 单容器零配置运行；点击下方任意数据库卡片即可获取对应 Docker 一键切换命令
            </p>
          </div>
        </div>

        <div class="flex flex-wrap items-center gap-2">
          <span
            v-if="storageInfo.security"
            class="sun-badge font-mono"
            style="background: var(--bg-inset); color: var(--text-secondary); border-color: var(--border-subtle)"
          >
            限流 {{ storageInfo.security.ingestRateLimitPerMinute }}/分 ·
            {{ storageInfo.security.adminAuthEnabled ? '管理门禁已开启' : '免密本地模式' }}
          </span>
          <span
            class="sun-badge font-mono"
            style="background: var(--brand-soft); color: var(--brand-primary); border-color: var(--brand-border)"
          >
            {{ storageInfo.topology.isHybridMode ? '混合 OLAP 模式' : '单库一体化模式' }}：
            {{ storageInfo.topology.metadataProvider }} / {{ storageInfo.topology.eventProvider }}
          </span>
        </div>
      </div>

      <!-- Visual 3-Stage Dataflow Pipeline Schematic -->
      <div class="grid grid-cols-1 items-stretch gap-3 lg:grid-cols-11">
        <div class="sun-inset flex items-center gap-3 p-3.5 lg:col-span-3">
          <Layers class="h-4 w-4 shrink-0" style="color: var(--status-info)" aria-hidden="true" />
          <div class="min-w-0 text-xs">
            <div class="font-semibold" style="color: var(--text-primary)">1. 多协议接入层</div>
            <div class="mt-0.5 truncate font-mono text-[11px]" style="color: var(--text-muted)">
              .NET · Vue · OTLP · CLEF
            </div>
          </div>
        </div>

        <div class="hidden items-center justify-center lg:flex lg:col-span-1" style="color: var(--text-subtle)">
          <ArrowRight class="h-4 w-4" aria-hidden="true" />
        </div>

        <div class="sun-inset flex items-center gap-3 p-3.5 lg:col-span-3">
          <HardDrive class="h-4 w-4 shrink-0" style="color: var(--brand-primary)" aria-hidden="true" />
          <div class="min-w-0 text-xs">
            <div class="font-semibold" style="color: var(--text-primary)">2. 有界缓冲 & 磁盘 WAL</div>
            <div class="mt-0.5 truncate font-mono text-[11px]" style="color: var(--text-muted)">
              {{ storageInfo.pipeline.channelCapacity.toLocaleString() }} 队列 · 批 {{ storageInfo.pipeline.batchSize }} · PII 脱敏
            </div>
          </div>
        </div>

        <div class="hidden items-center justify-center lg:flex lg:col-span-1" style="color: var(--text-subtle)">
          <ArrowRight class="h-4 w-4" aria-hidden="true" />
        </div>

        <div class="sun-inset flex items-center gap-3 p-3.5 lg:col-span-3">
          <ShieldCheck class="h-4 w-4 shrink-0" style="color: var(--status-live)" aria-hidden="true" />
          <div class="min-w-0 text-xs">
            <div class="font-semibold" style="color: var(--text-primary)">3. 活跃引擎 & MCP 协议</div>
            <div class="mt-0.5 truncate font-mono text-[11px]" style="color: var(--text-muted)">
              {{ storageInfo.topology.eventProvider }} · {{ storageInfo.mcp?.endpoint ?? '/mcp' }} 就绪
            </div>
          </div>
        </div>
      </div>

      <!-- 5 Interactive Storage Driver Cards -->
      <div class="grid grid-cols-1 gap-3 sm:grid-cols-2 xl:grid-cols-5">
        <button
          v-for="drv in storageInfo.topology.supportedDrivers"
          :key="drv.id"
          type="button"
          class="flex flex-col justify-between rounded-xl border p-3.5 text-left transition"
          :style="
            selectedDriverId === drv.id
              ? { background: 'var(--brand-soft)', borderColor: 'var(--brand-border)' }
              : { background: 'var(--bg-inset)', borderColor: 'var(--border-subtle)' }
          "
          @click="selectedDriverId = drv.id"
        >
          <div class="space-y-2">
            <div class="flex items-center justify-between gap-2">
              <span class="text-xs font-bold" style="color: var(--text-primary)">{{ drv.name }}</span>
              <span
                v-if="drv.id === storageInfo.topology.eventProvider || drv.id === storageInfo.topology.metadataProvider"
                class="sun-badge"
                style="background: var(--status-live-soft); color: var(--status-live); border-color: var(--status-live-border)"
              >
                当前运行
              </span>
            </div>
            <div class="font-mono text-[11px] font-semibold" style="color: var(--status-info)">
              {{ drv.recommendedScale }}
            </div>
            <p class="text-[11px] leading-relaxed" style="color: var(--text-muted)">{{ drv.highlights }}</p>
          </div>
        </button>
      </div>

      <!-- Selected Engine One-Click Docker Command Drawer -->
      <div
        class="rounded-xl border p-4 space-y-2"
        style="background: var(--bg-inset); border-color: var(--border-default)"
      >
        <div class="flex flex-wrap items-center justify-between gap-2">
          <div class="flex items-center gap-2 text-xs font-semibold" style="color: var(--text-primary)">
            <Cpu class="h-3.5 w-3.5" style="color: var(--brand-primary)" aria-hidden="true" />
            <span>{{ activeRecipe.title }}</span>
          </div>
          <button
            type="button"
            class="sun-btn-secondary inline-flex items-center gap-1.5 px-2.5 py-1 text-[11px]"
            @click="copyDeployCmd"
          >
            <Check v-if="copiedCmd" class="h-3 w-3" style="color: var(--status-live)" aria-hidden="true" />
            <Copy v-else class="h-3 w-3" aria-hidden="true" />
            <span>{{ copiedCmd ? '已复制命令' : '复制部署命令' }}</span>
          </button>
        </div>
        <pre class="overflow-x-auto font-mono text-xs font-medium" style="color: var(--brand-primary)">$ {{ activeRecipe.command }}</pre>
        <div class="font-mono text-[11px]" style="color: var(--text-muted)">
          环境变量：{{ activeRecipe.envHint }}
        </div>
      </div>
    </div>

    <!-- Alert Rules Management -->
    <div class="sun-panel p-5 space-y-4">
      <div class="flex flex-wrap items-center justify-between gap-3">
        <div class="flex items-center gap-2.5">
          <div
            class="flex h-8 w-8 shrink-0 items-center justify-center rounded-lg"
            style="background: var(--status-error-soft); color: var(--status-error)"
          >
            <Bell class="h-4 w-4" aria-hidden="true" />
          </div>
          <div>
            <h2 class="text-sm font-bold" style="color: var(--text-primary)">
              智能告警路由（飞书 / 钉钉 / 企业微信 / Slack / Webhook）
            </h2>
            <p class="text-xs" style="color: var(--text-muted)">
              支持新异常首次触发、已修复版本回归与滑动窗口突发激增检测，内置冷却静默防告警风暴
            </p>
          </div>
        </div>
        <button
          type="button"
          class="sun-btn-primary inline-flex items-center gap-1.5 px-3.5 py-2 text-xs"
          @click="startCreateRule"
        >
          <Plus class="h-3.5 w-3.5" aria-hidden="true" />
          新增告警规则
        </button>
      </div>

      <!-- Accessible Labeled Alert Form -->
      <div v-if="showForm" class="sun-inset p-4 space-y-3">
        <div class="grid grid-cols-1 gap-3 md:grid-cols-6">
          <div class="space-y-1 md:col-span-2">
            <label for="alert-name" class="block text-[11px] font-medium" style="color: var(--text-secondary)">
              规则名称 <span style="color: var(--status-error)">*</span>
            </label>
            <input
              id="alert-name"
              v-model="form.name"
              type="text"
              placeholder="例如：生产核心异常飞书告警"
              class="sun-input w-full px-3 py-2 text-xs"
              @input="formError = ''"
            />
          </div>

          <div class="space-y-1">
            <label for="alert-trigger" class="block text-[11px] font-medium" style="color: var(--text-secondary)">
              触发条件
            </label>
            <select id="alert-trigger" v-model="form.triggerType" class="sun-input w-full px-2.5 py-2 text-xs">
              <option value="firstSeen">首次出现新异常</option>
              <option value="regression">已修复异常回归</option>
              <option value="spikeRate">短时突发激增</option>
            </select>
          </div>

          <div class="space-y-1">
            <label for="alert-channel" class="block text-[11px] font-medium" style="color: var(--text-secondary)">
              通知渠道
            </label>
            <select id="alert-channel" v-model="form.channelType" class="sun-input w-full px-2.5 py-2 text-xs">
              <option value="feishu">飞书机器人</option>
              <option value="dingtalk">钉钉机器人</option>
              <option value="wecom">企业微信</option>
              <option value="slack">Slack</option>
              <option value="webhook">通用 Webhook</option>
            </select>
          </div>

          <div class="space-y-1 md:col-span-2">
            <label for="alert-url" class="block text-[11px] font-medium" style="color: var(--text-secondary)">
              Webhook URL <span style="color: var(--status-error)">*</span>
            </label>
            <input
              id="alert-url"
              v-model="form.webhookUrl"
              type="url"
              placeholder="https://open.feishu.cn/open-apis/bot/v2/hook/..."
              class="sun-input w-full px-3 py-2 text-xs"
              @input="formError = ''"
            />
          </div>
        </div>

        <div class="flex flex-wrap items-center justify-between gap-3 pt-1">
          <div class="flex flex-wrap items-center gap-3 text-xs" style="color: var(--text-muted)">
            <label class="flex items-center gap-1.5">
              <span>统计窗口(分)</span>
              <input v-model.number="form.windowMinutes" type="number" min="1" class="sun-input w-16 px-2 py-1 font-mono text-xs" />
            </label>
            <label class="flex items-center gap-1.5">
              <span>突增阈值(次)</span>
              <input v-model.number="form.threshold" type="number" min="1" class="sun-input w-16 px-2 py-1 font-mono text-xs" />
            </label>
            <label class="flex items-center gap-1.5">
              <span>静默冷却(分)</span>
              <input v-model.number="form.cooldownMinutes" type="number" min="1" class="sun-input w-16 px-2 py-1 font-mono text-xs" />
            </label>
          </div>

          <button type="button" class="sun-btn-primary px-4 py-1.5 text-xs" @click="createRule">
            {{ editingRuleId ? '保存修改' : '保存并启用规则' }}
          </button>
        </div>
        <p v-if="formError" class="text-xs font-medium" style="color: var(--status-error)">{{ formError }}</p>
      </div>

      <!-- Alert Rules Empty / List -->
      <div
        v-if="rules.length === 0"
        class="rounded-xl border border-dashed p-10 text-center text-xs"
        style="border-color: var(--border-default); color: var(--text-muted)"
      >
        暂未配置告警通道。点击右上角「新增告警规则」即可绑定飞书、钉钉、企业微信、Slack 或自定义 Webhook。
      </div>

      <div v-else class="sun-inset divide-y" style="border-color: var(--border-subtle)">
        <div
          v-for="r in rules"
          :key="r.id"
          class="flex flex-wrap items-center justify-between gap-3 px-4 py-3.5 text-xs"
          style="border-color: var(--border-subtle)"
        >
          <div class="min-w-0 space-y-1">
            <div class="flex flex-wrap items-center gap-2">
              <span class="font-bold" :style="{ color: r.enabled ? 'var(--text-primary)' : 'var(--text-subtle)' }">{{ r.name }}</span>
              <span
                class="sun-badge"
                :style="
                  r.enabled
                    ? { background: 'var(--status-live-soft)', color: 'var(--status-live)', borderColor: 'var(--status-live-border)' }
                    : { background: 'var(--bg-surface)', color: 'var(--text-subtle)', borderColor: 'var(--border-subtle)' }
                "
              >
                {{ r.enabled ? '已启用' : '已暂停' }}
              </span>
              <span
                class="sun-badge"
                style="background: var(--brand-soft); color: var(--brand-primary); border-color: var(--brand-border)"
              >
                {{ triggerLabel(r.triggerType) }}
              </span>
              <span
                class="sun-badge"
                style="background: var(--bg-surface); color: var(--text-secondary); border-color: var(--border-subtle)"
              >
                {{ channelLabel(r.channelType) }}
              </span>
            </div>
            <div class="truncate font-mono text-[11px]" style="color: var(--text-muted)">
              {{ r.webhookUrl }} · 静默 {{ r.cooldownMinutes }}m
            </div>
          </div>

          <div class="flex shrink-0 items-center gap-2">
            <button
              type="button"
              class="sun-btn-secondary inline-flex items-center gap-1 px-2.5 py-1.5 text-xs"
              :aria-label="r.enabled ? '暂停告警规则' : '启用告警规则'"
              @click="toggleRule(r)"
            >
              <Power class="h-3 w-3" :style="{ color: r.enabled ? 'var(--status-live)' : 'var(--text-subtle)' }" aria-hidden="true" />
              {{ r.enabled ? '暂停' : '启用' }}
            </button>
            <button
              type="button"
              class="sun-btn-secondary inline-flex items-center gap-1 px-2.5 py-1.5 text-xs"
              aria-label="编辑告警规则"
              @click="startEditRule(r)"
            >
              <Pencil class="h-3 w-3" aria-hidden="true" />
              编辑
            </button>
            <button
              type="button"
              class="sun-btn-secondary inline-flex items-center gap-1 px-2.5 py-1.5 text-xs"
              @click="testRule(r.id)"
            >
              <Send class="h-3 w-3" aria-hidden="true" />
              测试推送
            </button>
            <button
              type="button"
              class="rounded-lg p-1.5 transition"
              style="color: var(--text-muted)"
              aria-label="删除告警规则"
              @click="removeRule(r.id)"
            >
              <Trash2 class="h-3.5 w-3.5" aria-hidden="true" />
            </button>
          </div>
        </div>
      </div>
    </div>
  </div>
</template>
