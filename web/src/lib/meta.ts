import { toast } from 'vue-sonner';
import { isUnauthorizedError, type UserRole } from '@/api';
import { copyTextToClipboard } from '@/lib/utils';

export type BadgeVariant = 'blue' | 'cyan' | 'emerald' | 'amber' | 'rose' | 'violet' | 'muted';

export function statusMeta(s: string): { text: string; variant: 'violet' | 'emerald' | 'muted' | 'rose' } {
  switch (s) {
    case 'regressed': return { text: '已回归', variant: 'violet' };
    case 'fixed': return { text: '已修复', variant: 'emerald' };
    case 'ignored': return { text: '已忽略', variant: 'muted' };
    default: return { text: '待处理', variant: 'rose' };
  }
}

export function levelBadgeVariant(level: string): 'violet' | 'rose' | 'amber' | 'blue' | 'muted' {
  switch (level) {
    case 'fatal': return 'violet';
    case 'error': return 'rose';
    case 'warning': return 'amber';
    case 'info': return 'blue';
    default: return 'muted';
  }
}

export const roleMeta: Record<UserRole, { text: string; variant: 'blue' | 'cyan' | 'muted' }> = {
  admin: { text: '超级管理员', variant: 'blue' },
  developer: { text: '研发成员', variant: 'cyan' },
  viewer: { text: '只读成员', variant: 'muted' }
};

export function toastError(err: unknown, fallback: string, prefix?: string) {
  if (isUnauthorizedError(err)) return;
  const msg = err instanceof Error ? err.message : fallback;
  toast.error(prefix ? `${prefix}: ${msg}` : msg);
}

export async function copyWithToast(text: string, label: string): Promise<boolean> {
  const ok = await copyTextToClipboard(text);
  if (ok) toast.success(`已复制${label}`);
  else toast.warning('当前浏览器环境不支持自动复制');
  return ok;
}
