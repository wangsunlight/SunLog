<script setup lang="ts">
import { computed, reactive, ref, watch } from 'vue';
import { toast } from 'vue-sonner';
import { Check, Copy, KeyRound, Loader2, Plug, RefreshCw, ShieldCheck, Trash2 } from 'lucide-vue-next';
import {
  api,
  formatDateTime,
  formatRelativeTime,
  isUnauthorizedError,
  type McpTokenSummary,
  type UserProfile
} from '@/api';
import { toastError } from '@/lib/meta';
import { getOrigin } from '@/lib/format';
import { useCopyFeedback } from '@/composables/useCopyFeedback';
import UiDialog from '@/components/ui/UiDialog.vue';
import UiConfirmDialog from '@/components/ui/UiConfirmDialog.vue';
import UiButton from '@/components/ui/UiButton.vue';
import UiBadge from '@/components/ui/UiBadge.vue';
import UiInput from '@/components/ui/UiInput.vue';

const props = defineProps<{
  open: boolean;
  user: UserProfile | null;
}>();

const emit = defineEmits<{
  (e: 'update:open', value: boolean): void;
  (e: 'changed', hasToken: boolean): void;
}>();

const mcpTools = [
  'list_projects',
  'get_dashboard_summary',
  'list_issues',
  'get_issue_detail',
  'search_logs',
  'get_surrounding_logs',
  'get_trace_timeline',
  'list_alerts',
  'resolve_issue',
  'add_issue_comment'
];

const loading = ref(false);
const loadError = ref('');
const creating = ref(false);
const summary = ref<McpTokenSummary | null>(null);
const tokenName = ref('');
const revealedToken = ref('');
const { copiedKey: copiedField, copy: copyWithFeedback } = useCopyFeedback();
let loadSeq = 0;

const confirmState = reactive<{
  open: boolean;
  mode: 'rotate' | 'revoke';
  working: boolean;
}>({
  open: false,
  mode: 'revoke',
  working: false
});

const roleText = computed(() => {
  switch (props.user?.role) {
    case 'admin':
      return '超级管理员（全部项目 · 可读写）';
    case 'developer':
      return `研发成员（${props.user.projectIds.length} 个授权项目 · 可读写）`;
    default:
      return `只读成员（${props.user?.projectIds.length ?? 0} 个授权项目 · 仅查询）`;
  }
});

const mcpEndpointUrl = computed(() => `${getOrigin()}/mcp`);

const mcpConfigJson = computed(() => {
  const bearer = revealedToken.value || '<替换为你的_sl_mcp_个人凭证>';
  return JSON.stringify(
    {
      mcpServers: {
        sunlog: {
          url: mcpEndpointUrl.value,
          transport: 'streamable-http',
          headers: {
            Authorization: `Bearer ${bearer}`
          }
        }
      }
    },
    null,
    2
  );
});

async function loadStatus() {
  const seq = ++loadSeq;
  loading.value = true;
  loadError.value = '';
  try {
    const res = await api.getMcpToken();
    if (seq !== loadSeq) return;
    summary.value = res;
    if (res.hasToken && res.name) {
      tokenName.value = res.name;
    } else if (!tokenName.value) {
      tokenName.value = props.user ? `${props.user.username} 的 MCP 凭证` : '个人 MCP 凭证';
    }
  } catch (err) {
    if (seq !== loadSeq) return;
    if (!isUnauthorizedError(err)) {
      loadError.value = err instanceof Error ? err.message : '加载 MCP 凭证状态失败';
    }
    toastError(err, '加载 MCP 凭证状态失败');
  } finally {
    if (seq === loadSeq) loading.value = false;
  }
}

async function generateToken() {
  creating.value = true;
  try {
    const res = await api.createMcpToken(tokenName.value);
    summary.value = res.credential;
    revealedToken.value = res.token;
    emit('changed', true);
    toast.success('个人 MCP 凭证已生成，请及时复制保存');
  } catch (err) {
    toastError(err, '生成 MCP 凭证失败');
  } finally {
    creating.value = false;
  }
}

function askRotate() {
  confirmState.mode = 'rotate';
  confirmState.open = true;
}

function askRevoke() {
  confirmState.mode = 'revoke';
  confirmState.open = true;
}

async function executeConfirm() {
  confirmState.working = true;
  try {
    if (confirmState.mode === 'rotate') {
      const res = await api.createMcpToken(tokenName.value);
      summary.value = res.credential;
      revealedToken.value = res.token;
      emit('changed', true);
      toast.success('已重新生成 MCP 凭证，旧凭证已立即失效');
    } else {
      await api.revokeMcpToken();
      summary.value = { hasToken: false };
      revealedToken.value = '';
      emit('changed', false);
      toast.success('已吊销你的个人 MCP 凭证');
    }
    confirmState.open = false;
  } catch (err) {
    toastError(err, '操作失败');
  } finally {
    confirmState.working = false;
  }
}

async function copyText(text: string, field: 'token' | 'config', label: string) {
  await copyWithFeedback(text, field, label);
}

watch(
  () => props.user?.id,
  () => {
    summary.value = null;
    tokenName.value = '';
    revealedToken.value = '';
    loadError.value = '';
  }
);

watch(
  () => props.open,
  (isOpen) => {
    if (isOpen) {
      revealedToken.value = '';
      copiedField.value = null;
      loadStatus();
    } else {
      revealedToken.value = '';
    }
  }
);
</script>

<template>
  <UiDialog
    :open="open"
    title="MCP 个人凭证"
    description="每个账号可创建专属的 MCP 访问凭证，用于在 Cursor、Claude Code 或 Antigravity 中直连 SunLog。"
    max-width="max-w-xl"
    @update:open="emit('update:open', $event)"
  >
    <div class="space-y-4">
      <!-- Permission Inheritance Callout -->
      <div class="flex items-start gap-2.5 rounded-lg border border-primary/20 bg-primary/[0.05] px-3.5 py-2.5 text-xs">
        <ShieldCheck class="mt-0.5 h-4 w-4 shrink-0 text-primary" />
        <div class="space-y-0.5 leading-relaxed text-muted-foreground">
          <div class="flex flex-wrap items-center gap-1.5 text-foreground">
            <span class="font-medium">当前身份：@{{ user?.username }}</span>
            <UiBadge variant="blue">{{ roleText }}</UiBadge>
          </div>
          <p>
            个人凭证仅限调用 <code class="rounded bg-muted px-1 font-mono text-[11px] text-foreground">/mcp</code>
            协议接口，自动继承您的角色与项目隔离权限，无法用于控制台管理接口；账号停用或删除时凭证同步失效。
          </p>
        </div>
      </div>

      <!-- Loading / Error -->
      <div v-if="loading" class="flex items-center justify-center py-8 text-xs text-muted-foreground">
        <Loader2 class="mr-2 h-4 w-4 animate-spin text-primary" />
        正在加载凭证状态…
      </div>

      <div
        v-else-if="loadError"
        class="flex items-center justify-between gap-3 rounded-lg border border-destructive/30 bg-destructive/5 px-3.5 py-3 text-xs text-destructive"
      >
        <span>加载失败：{{ loadError }}</span>
        <UiButton variant="outline" size="xs" @click="loadStatus">重试</UiButton>
      </div>

      <template v-else>
        <!-- Newly Generated Plaintext Token Banner (shown once) -->
        <div
          v-if="revealedToken"
          class="space-y-2 rounded-lg border border-emerald-500/35 bg-emerald-500/[0.08] p-3.5"
        >
          <div class="flex items-center justify-between gap-2">
            <span class="inline-flex items-center gap-1.5 text-xs font-semibold text-emerald-700 dark:text-emerald-400">
              <KeyRound class="h-3.5 w-3.5" />
              新凭证已生成（仅本次完整展示）
            </span>
            <UiButton
              variant="outline"
              size="xs"
              @click="copyText(revealedToken, 'token', '个人 MCP 凭证')"
            >
              <Check v-if="copiedField === 'token'" class="h-3 w-3 text-emerald-600" />
              <Copy v-else class="h-3 w-3" />
              {{ copiedField === 'token' ? '已复制' : '复制凭证' }}
            </UiButton>
          </div>
          <code class="block break-all rounded-md border border-emerald-500/20 bg-card px-3 py-2 font-mono text-xs text-foreground select-all">
            {{ revealedToken }}
          </code>
          <p class="text-[11px] text-muted-foreground">
            系统仅保存该凭证的 SHA-256 哈希摘要，关闭弹窗后无法再次查看明文；如遗失请点击「重新生成」。
          </p>
        </div>

        <!-- Existing Credential Summary OR Create Form -->
        <div v-if="summary?.hasToken" class="rounded-lg border border-border bg-muted/25 p-3.5">
          <div class="flex flex-wrap items-start justify-between gap-3">
            <div class="min-w-0 space-y-1">
              <div class="flex flex-wrap items-center gap-2">
                <span class="text-xs font-semibold text-foreground">{{ summary.name || '个人 MCP 凭证' }}</span>
                <UiBadge variant="emerald">生效中</UiBadge>
              </div>
              <div class="font-mono text-xs text-muted-foreground">
                凭证前缀：<code class="rounded bg-muted px-1.5 py-0.5 text-foreground">{{ summary.tokenPrefix }}</code>
              </div>
              <div class="flex flex-wrap gap-x-4 gap-y-0.5 text-[11px] text-muted-foreground">
                <span v-if="summary.createdAt">创建时间：{{ formatDateTime(summary.createdAt) }}</span>
                <span>最近使用：{{ summary.lastUsedAt ? formatRelativeTime(summary.lastUsedAt) : '尚未调用' }}</span>
              </div>
            </div>
            <div class="flex items-center gap-1.5">
              <UiButton variant="outline" size="xs" @click="askRotate">
                <RefreshCw class="h-3 w-3" /> 重新生成
              </UiButton>
              <UiButton
                variant="outline"
                size="xs"
                class="text-destructive hover:bg-destructive/10 hover:text-destructive"
                @click="askRevoke"
              >
                <Trash2 class="h-3 w-3" /> 吊销
              </UiButton>
            </div>
          </div>
        </div>

        <form v-else class="space-y-3 rounded-lg border border-dashed border-border p-4" @submit.prevent="generateToken">
          <div class="space-y-1.5">
            <label class="text-xs font-medium text-foreground">凭证备注名称</label>
            <UiInput v-model="tokenName" placeholder="例如：本地 Cursor / Antigravity" :maxlength="64" />
          </div>
          <div class="flex items-center justify-between gap-3">
            <span class="text-[11px] text-muted-foreground">当前账号尚未创建 MCP 凭证</span>
            <UiButton type="submit" size="sm" :loading="creating">
              <Plug class="h-3.5 w-3.5" />
              创建我的 MCP 凭证
            </UiButton>
          </div>
        </form>

        <!-- Ready-to-paste IDE MCP JSON Config -->
        <div class="space-y-2">
          <div class="flex items-center justify-between gap-2">
            <span class="text-xs font-semibold text-foreground">IDE MCP 客户端配置（Streamable HTTP）</span>
            <UiButton
              variant="outline"
              size="xs"
              @click="copyText(mcpConfigJson, 'config', 'MCP 客户端配置')"
            >
              <Check v-if="copiedField === 'config'" class="h-3 w-3 text-emerald-600" />
              <Copy v-else class="h-3 w-3" />
              {{ copiedField === 'config' ? '已复制' : '复制配置' }}
            </UiButton>
          </div>
          <pre
            class="overflow-x-auto rounded-lg border border-border bg-terminal p-3 font-mono text-[11.5px] leading-relaxed text-slate-200"
          >{{ mcpConfigJson }}</pre>
        </div>

        <!-- Built-in MCP 2.0 Tool Capabilities -->
        <div class="space-y-2">
          <div class="text-xs font-semibold text-foreground">内置 10 项 AI 排障工具（直连本地 IDE · 日志不出内网）</div>
          <div class="flex flex-wrap gap-1.5">
            <UiBadge v-for="tool in mcpTools" :key="tool" variant="muted" class="font-mono text-[11px]">
              {{ tool }}
            </UiBadge>
          </div>
        </div>
      </template>
    </div>

    <template #footer>
      <UiButton variant="outline" size="sm" @click="emit('update:open', false)">关闭</UiButton>
    </template>
  </UiDialog>

  <UiConfirmDialog
    v-model:open="confirmState.open"
    :title="confirmState.mode === 'rotate' ? '确认重新生成个人 MCP 凭证？' : '确认吊销个人 MCP 凭证？'"
    :description="
      confirmState.mode === 'rotate'
        ? '重新生成后旧凭证将立即失效，已在 IDE 中配置的令牌需同步替换为新凭证。'
        : '吊销后当前凭证立即失效，所有使用该凭证的 MCP 客户端将无法继续访问 SunLog。'
    "
    :confirm-text="confirmState.mode === 'rotate' ? '确认重新生成' : '确认吊销'"
    :destructive="confirmState.mode === 'revoke'"
    :loading="confirmState.working"
    @confirm="executeConfirm"
  />
</template>
