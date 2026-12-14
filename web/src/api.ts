export type LogEventLevel = 'trace' | 'debug' | 'info' | 'warning' | 'error' | 'fatal';
export type LogEventType = 'log' | 'error' | 'frontend' | 'trace';
export type IssueStatus = 'open' | 'fixed' | 'ignored' | 'regressed';
export type AlertTriggerType = 'firstSeen' | 'regression' | 'spikeRate';
export type UserRole = 'viewer' | 'developer' | 'admin';

export interface UserProfile {
  id: string;
  username: string;
  displayName: string;
  email?: string;
  role: UserRole;
  enabled: boolean;
  projectIds: string[];
  createdAt: string;
  lastLoginAt?: string;
  hasMcpToken?: boolean;
}

export interface McpTokenSummary {
  hasToken: boolean;
  id?: string | null;
  name?: string | null;
  tokenPrefix?: string | null;
  createdAt?: string | null;
  lastUsedAt?: string | null;
}

export interface CreateMcpTokenResponse {
  token: string;
  credential: McpTokenSummary;
}

export interface ProjectInfo {
  id: string;
  name: string;
  slug: string;
  platform: string;
  apiKey: string;
  retentionDays: number;
  createdAt: string;
}

export interface StackFrameInfo {
  function: string;
  fileName?: string;
  lineNumber?: number;
  columnNumber?: number;
  inApp: boolean;
  originalFileName?: string;
  originalLineNumber?: number;
  originalColumnNumber?: number;
  sourceContext?: string;
}

export interface BreadcrumbInfo {
  timestamp: string;
  category: string;
  message: string;
  level: string;
  data?: Record<string, string>;
}

export interface HttpContextInfo {
  method?: string;
  url?: string;
  statusCode?: number;
  clientIp?: string;
  userAgent?: string;
  requestBody?: string;
  headers?: Record<string, string>;
}

export interface LogEvent {
  id: string;
  timestamp: string;
  projectId: string;
  level: LogEventLevel;
  eventType: LogEventType;
  serviceName: string;
  environment: string;
  release: string;
  stackHash: string;
  traceId?: string;
  spanId?: string;
  durationMs: number;
  userId?: string;
  userEmail?: string;
  message: string;
  exceptionType?: string;
  stackTrace?: string;
  stackFrames: StackFrameInfo[];
  breadcrumbs: BreadcrumbInfo[];
  http?: HttpContextInfo;
  tags: Record<string, string>;
  properties: Record<string, unknown>;
}

export interface IssueStack {
  id: string;
  projectId: string;
  stackHash: string;
  title: string;
  exceptionType?: string;
  culprit: string;
  serviceName: string;
  environment: string;
  status: IssueStatus;
  level: LogEventLevel;
  firstSeenAt: string;
  lastSeenAt: string;
  firstRelease: string;
  lastRelease: string;
  fixedInRelease?: string;
  totalOccurrences: number;
  affectedUsers: number;
  sampleEventId?: string;
}

export interface IssueDetailResponse {
  issue: IssueStack;
  sampleEvent?: LogEvent;
  recentEvents: LogEvent[];
  traceEvents: LogEvent[];
}

export interface PagedResult<T> {
  items: T[];
  totalCount: number;
  page: number;
  pageSize: number;
}

export interface HistogramBucket {
  bucketStartUtc: string;
  totalCount: number;
  errorCount: number;
  warningCount: number;
}

export interface DashboardStats {
  totalEvents24h: number;
  errorEvents24h: number;
  openIssuesCount: number;
  regressedIssuesCount: number;
  affectedUsers24h: number;
  totalProjects: number;
  errorRatePercent: number;
  queuedInPipeline: number;
  totalIngestedSinceBoot: number;
}

export interface AlertRule {
  id: string;
  projectId: string;
  name: string;
  triggerType: AlertTriggerType;
  windowMinutes: number;
  threshold: number;
  cooldownMinutes: number;
  channelType: string;
  webhookUrl: string;
  enabled: boolean;
  lastTriggeredAt?: string;
}

export interface SourceMapArtifact {
  projectId: string;
  release: string;
  fileName: string;
  sizeBytes: number;
  uploadedAt: string;
}

export class UnauthorizedError extends Error {
  constructor(message = '登录会话已过期，请重新登录') {
    super(message);
    this.name = 'UnauthorizedError';
  }
}

export function isUnauthorizedError(err: unknown): boolean {
  return err instanceof UnauthorizedError;
}

let unauthorizedHandler: (() => void) | null = null;
export function setUnauthorizedHandler(fn: () => void) {
  unauthorizedHandler = fn;
}

export function triggerUnauthorized() {
  unauthorizedHandler?.();
}

const PUBLIC_AUTH_PATHS = new Set(['/api/auth/login', '/api/auth/logout', '/api/auth/status']);

async function req<T>(url: string, init?: RequestInit): Promise<T> {
  const resp = await fetch(url, {
    credentials: 'same-origin',
    headers: { 'Content-Type': 'application/json', ...(init?.headers ?? {}) },
    ...init
  });
  const pathOnly = url.split('?')[0];
  if (resp.status === 401 && !PUBLIC_AUTH_PATHS.has(pathOnly)) {
    unauthorizedHandler?.();
    throw new UnauthorizedError();
  }
  if (!resp.ok) {
    let errMsg = `HTTP ${resp.status}`;
    try {
      const text = await resp.text();
      if (text) {
        try {
          const parsed = JSON.parse(text) as { error?: string; message?: string };
          errMsg = parsed.error || parsed.message || text;
        } catch {
          errMsg = text;
        }
      }
    } catch {
      // ignore
    }
    throw new Error(errMsg);
  }
  if (resp.status === 204) return undefined as T;
  return resp.json() as Promise<T>;
}

function qs(params: Record<string, string | number | boolean | undefined | null>): string {
  const sp = new URLSearchParams();
  for (const [k, v] of Object.entries(params)) {
    if (v !== undefined && v !== null && String(v).trim() !== '') {
      sp.set(k, String(v));
    }
  }
  const s = sp.toString();
  return s ? `?${s}` : '';
}

export const api = {
  // Auth & Current User
  getAuthStatus: () =>
    req<{ authRequired: boolean; authenticated: boolean; usingDefaultPassword?: boolean; user?: UserProfile }>('/api/auth/status'),
  login: (username: string, password: string) =>
    req<{ authenticated: boolean; token: string; usingDefaultPassword?: boolean; user: UserProfile }>('/api/auth/login', {
      method: 'POST',
      body: JSON.stringify({ username, password })
    }),
  logout: () => req<{ authenticated: boolean }>('/api/auth/logout', { method: 'POST' }),
  changePassword: (oldPassword: string, newPassword: string) =>
    req<{ ok: boolean; token?: string }>('/api/auth/change-password', {
      method: 'POST',
      body: JSON.stringify({ oldPassword, newPassword })
    }),
  getMcpToken: () => req<McpTokenSummary>('/api/auth/mcp-token'),
  createMcpToken: (name?: string) =>
    req<CreateMcpTokenResponse>('/api/auth/mcp-token', {
      method: 'POST',
      body: JSON.stringify({ name: name?.trim() || undefined })
    }),
  revokeMcpToken: () => req<void>('/api/auth/mcp-token', { method: 'DELETE' }),

  // Users & RBAC (Admin Only)
  getUsers: () => req<UserProfile[]>('/api/users'),
  createUser: (payload: {
    username: string;
    password: string;
    displayName?: string;
    email?: string;
    role: UserRole;
    enabled?: boolean;
    projectIds?: string[];
  }) =>
    req<UserProfile>('/api/users', {
      method: 'POST',
      body: JSON.stringify(payload)
    }),
  updateUser: (
    id: string,
    payload: {
      displayName?: string;
      email?: string;
      role?: UserRole;
      enabled?: boolean;
      projectIds?: string[];
    }
  ) =>
    req<UserProfile>(`/api/users/${encodeURIComponent(id)}`, {
      method: 'PATCH',
      body: JSON.stringify(payload)
    }),
  resetUserPassword: (id: string, newPassword: string) =>
    req<{ ok: boolean }>(`/api/users/${encodeURIComponent(id)}/reset-password`, {
      method: 'POST',
      body: JSON.stringify({ newPassword })
    }),
  deleteUser: (id: string) => req<void>(`/api/users/${encodeURIComponent(id)}`, { method: 'DELETE' }),
  revokeUserMcpToken: (id: string) =>
    req<void>(`/api/users/${encodeURIComponent(id)}/mcp-token`, { method: 'DELETE' }),

  // Dashboard & Telemetry
  getDashboard: (projectId?: string, hours = 24) =>
    req<DashboardStats>(`/api/dashboard${qs({ projectId, hours })}`),
  getHistogram: (projectId?: string, hours = 24, bucketMinutes?: number) =>
    req<HistogramBucket[]>(`/api/histogram${qs({ projectId, hours, bucketMinutes })}`),

  // Issues
  getIssues: (params: {
    projectId?: string;
    status?: string;
    activeOnly?: boolean;
    serviceName?: string;
    search?: string;
    sortBy?: string;
    page?: number;
    pageSize?: number;
  }) => req<PagedResult<IssueStack>>(`/api/issues${qs(params)}`),
  getIssueDetail: (id: string, projectId?: string) =>
    req<IssueDetailResponse>(`/api/issues/${encodeURIComponent(id)}${qs({ projectId })}`),
  updateIssueStatus: (id: string, status: IssueStatus, fixedInRelease?: string, projectId?: string) =>
    req<IssueStack>(`/api/issues/${encodeURIComponent(id)}/status${qs({ projectId })}`, {
      method: 'PATCH',
      body: JSON.stringify({ status, fixedInRelease })
    }),
  bulkUpdateIssues: (ids: string[], status: IssueStatus, fixedInRelease?: string, projectId?: string) =>
    req<{ updated: number; status: IssueStatus }>('/api/issues/bulk-status', {
      method: 'POST',
      body: JSON.stringify({ ids, status, fixedInRelease, projectId: projectId || null })
    }),

  // Events & Export
  getEvents: (params: {
    projectId?: string;
    minLevel?: string;
    level?: string;
    eventType?: string;
    serviceName?: string;
    traceId?: string;
    stackHash?: string;
    search?: string;
    fromUtc?: string;
    toUtc?: string;
    page?: number;
    pageSize?: number;
  }) => req<PagedResult<LogEvent>>(`/api/events${qs(params)}`),
  getEventDetail: (id: string, projectId?: string) =>
    req<LogEvent>(`/api/events/${encodeURIComponent(id)}${qs({ projectId })}`),
  getExportEventsUrl: (
    format: 'csv' | 'json',
    params: {
      projectId?: string;
      minLevel?: string;
      level?: string;
      eventType?: string;
      serviceName?: string;
      environment?: string;
      stackHash?: string;
      traceId?: string;
      search?: string;
      fromUtc?: string;
      toUtc?: string;
    }
  ) => `/api/events/export${qs({ format, ...params })}`,

  // Projects
  getProjects: () => req<ProjectInfo[]>('/api/projects'),
  createProject: (payload: { name: string; platform: string; retentionDays: number }) =>
    req<ProjectInfo>('/api/projects', { method: 'POST', body: JSON.stringify(payload) }),
  updateProject: (id: string, payload: { name?: string; platform?: string; retentionDays?: number }) =>
    req<ProjectInfo>(`/api/projects/${encodeURIComponent(id)}`, { method: 'PATCH', body: JSON.stringify(payload) }),
  rotateProjectKey: (id: string) =>
    req<ProjectInfo>(`/api/projects/${encodeURIComponent(id)}/rotate-key`, { method: 'POST' }),
  deleteProject: (id: string) => req<void>(`/api/projects/${encodeURIComponent(id)}`, { method: 'DELETE' }),
  getSourceMaps: (projectId?: string) => req<SourceMapArtifact[]>(`/api/sourcemaps${qs({ projectId })}`),

  // Alerts
  getAlerts: (projectId?: string) => req<AlertRule[]>(`/api/alerts${qs({ projectId })}`),
  saveAlert: (rule: Partial<AlertRule>) =>
    req<AlertRule>('/api/alerts', { method: 'POST', body: JSON.stringify(rule) }),
  toggleAlert: (id: string) => req<AlertRule>(`/api/alerts/${encodeURIComponent(id)}/toggle`, { method: 'PATCH' }),
  deleteAlert: (id: string) => req<void>(`/api/alerts/${encodeURIComponent(id)}`, { method: 'DELETE' }),
  testAlert: (id: string) =>
    req<{ success: boolean; statusCode: number; message: string }>(`/api/alerts/${encodeURIComponent(id)}/test`, {
      method: 'POST'
    })
};

export function formatRelativeTime(iso?: string): string {
  if (!iso) return '-';
  const diffSec = Math.max(0, Math.floor((Date.now() - new Date(iso).getTime()) / 1000));
  if (diffSec < 10) return '刚刚';
  if (diffSec < 60) return `${diffSec} 秒前`;
  const diffMin = Math.floor(diffSec / 60);
  if (diffMin < 60) return `${diffMin} 分钟前`;
  const diffHr = Math.floor(diffMin / 60);
  if (diffHr < 24) return `${diffHr} 小时前`;
  const diffDay = Math.floor(diffHr / 24);
  return `${diffDay} 天前`;
}

export function formatTimestamp(iso?: string): string {
  if (!iso) return '-';
  const d = new Date(iso);
  const pad = (n: number, len = 2) => String(n).padStart(len, '0');
  return `${pad(d.getMonth() + 1)}-${pad(d.getDate())} ${pad(d.getHours())}:${pad(d.getMinutes())}:${pad(d.getSeconds())}.${pad(d.getMilliseconds(), 3)}`;
}

export function formatDateTime(iso?: string): string {
  if (!iso) return '-';
  const d = new Date(iso);
  const pad = (n: number) => String(n).padStart(2, '0');
  return `${d.getFullYear()}-${pad(d.getMonth() + 1)}-${pad(d.getDate())} ${pad(d.getHours())}:${pad(d.getMinutes())}`;
}
