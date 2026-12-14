export type LogEventLevel = 'trace' | 'debug' | 'info' | 'warning' | 'error' | 'fatal';
type LogEventType = 'log' | 'error' | 'frontend' | 'trace';
export type IssueStatus = 'open' | 'fixed' | 'ignored';
export type AlertTriggerType = 'firstSeen' | 'spikeRate';
export type UserRole = 'viewer' | 'developer' | 'admin';

export interface IssueStatusOptions {
  snoozeHours?: number;
}

export interface EventFilterParams {
  projectId?: string;
  minLevel?: string;
  level?: string;
  eventType?: string;
  serviceName?: string;
  environment?: string;
  userId?: string;
  release?: string;
  minDurationMs?: number;
  stackHash?: string;
  traceId?: string;
  search?: string;
  fromUtc?: string;
  toUtc?: string;
}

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
  mustChangePassword?: boolean;
}

export interface McpTokenSummary {
  hasToken: boolean;
  id?: string | null;
  name?: string | null;
  tokenPrefix?: string | null;
  createdAt?: string | null;
  lastUsedAt?: string | null;
}

interface CreateMcpTokenResponse {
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
  dailyEventQuota?: number;
  createdAt: string;
}

export interface StackFrameInfo {
  function: string;
  fileName?: string;
  lineNumber?: number;
  columnNumber?: number;
  inApp: boolean;
}

interface BreadcrumbInfo {
  timestamp: string;
  category: string;
  message: string;
  level: string;
  data?: Record<string, string>;
}

interface HttpContextInfo {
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

export interface IssueActivity {
  id: string;
  projectId: string;
  issueId: string;
  activityType: 'comment' | 'ai_note' | 'status_change' | 'snooze_expired' | string;
  actorUserId?: string | null;
  actorName: string;
  content: string;
  createdAt: string;
}

export interface SavedLogView {
  id: string;
  userId: string;
  projectId?: string | null;
  name: string;
  queryJson: string;
  isShared: boolean;
  createdAt: string;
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
  snoozeUntil?: string | null;
  totalOccurrences: number;
  affectedUsers: number;
  sampleEventId?: string;
}

export interface IssueDetailResponse {
  issue: IssueStack;
  sampleEvent?: LogEvent;
  recentEvents: LogEvent[];
  traceEvents: LogEvent[];
  activities?: IssueActivity[];
}

interface PagedResult<T> {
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
  affectedUsers24h: number;
  totalProjects: number;
  errorRatePercent: number;
  previousTotalEvents?: number;
  previousErrorEvents?: number;
  previousAffectedUsers?: number;
  totalEventsChangePercent?: number | null;
  errorEventsChangePercent?: number | null;
  environment?: string | null;
  queuedInPipeline: number;
  totalIngestedSinceBoot: number;
}

export interface ServiceHotspotItem {
  serviceName: string;
  totalEvents: number;
  errorEvents: number;
  warningEvents: number;
  distinctIssues: number;
  hasFatal: boolean;
}

export interface AuditLogRecord {
  id: string;
  actorUserId?: string | null;
  actorUsername: string;
  action: string;
  targetType: string;
  targetId?: string | null;
  projectId?: string | null;
  summary: string;
  clientIp?: string | null;
  createdAt: string;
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
  webhookSecret?: string | null;
  environment?: string | null;
  minLevel?: LogEventLevel | null;
  serviceName?: string | null;
  enabled: boolean;
  lastTriggeredAt?: string;
}

export interface AlertDeliveryRecord {
  id: string;
  ruleId: string;
  ruleName: string;
  projectId: string;
  issueId?: string | null;
  issueTitle?: string | null;
  channelType: string;
  triggerReason: string;
  success: boolean;
  statusCode: number;
  message: string;
  sentAt: string;
}

interface SurroundingEventsResponse {
  anchorEventId: string;
  projectId: string;
  serviceName: string;
  windowSeconds: number;
  items: LogEvent[];
}

export interface SystemStorageInfo {
  topology: {
    metadataProvider: string;
    eventProvider: string;
    isHybridMode: boolean;
  };
  health: {
    status: string;
    metadataHealthy: boolean;
    eventStoreHealthy: boolean;
    utcTime: string;
  };
  runtime: {
    queued: number;
    ingested: number;
    dropped: number;
    quotaDropped?: number;
    duplicatesSkipped: number;
    poisonQuarantined: number;
    liveTailSubscribers?: number;
  };
  pipeline: {
    channelCapacity: number;
    batchSize: number;
    flushIntervalMs: number;
    infoSampleRate: number;
    enableDiskWal: boolean;
  };
  security: {
    authEnabled: boolean;
    requireApiKey: boolean;
    ingestRateLimitPerMinute: number;
    allowPrivateAlertWebhooks: boolean;
    metricsTokenConfigured?: boolean;
    allowAnonymousMetrics?: boolean;
  };
  settings: {
    publicBaseUrl?: string | null;
  };
  mcp: {
    enabled: boolean;
    endpoint: string;
  };
}

class UnauthorizedError extends Error {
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

function qs(params: object): string {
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
    req<{ ok: boolean; token?: string; user?: UserProfile }>('/api/auth/change-password', {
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
    mustChangePassword?: boolean;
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
      mustChangePassword?: boolean;
    }
  ) =>
    req<UserProfile>(`/api/users/${encodeURIComponent(id)}`, {
      method: 'PATCH',
      body: JSON.stringify(payload)
    }),
  resetUserPassword: (id: string, newPassword: string, mustChangePassword?: boolean) =>
    req<{ ok: boolean; mustChangePassword?: boolean }>(`/api/users/${encodeURIComponent(id)}/reset-password`, {
      method: 'POST',
      body: JSON.stringify({ newPassword, mustChangePassword })
    }),
  deleteUser: (id: string) => req<void>(`/api/users/${encodeURIComponent(id)}`, { method: 'DELETE' }),
  revokeUserMcpToken: (id: string) =>
    req<void>(`/api/users/${encodeURIComponent(id)}/mcp-token`, { method: 'DELETE' }),

  // Dashboard & Telemetry
  getDashboard: (projectId?: string, hours = 24, environment?: string) =>
    req<DashboardStats>(`/api/dashboard${qs({ projectId, hours, environment })}`),
  getHistogram: (projectId?: string, hours = 24, bucketMinutes?: number, environment?: string) =>
    req<HistogramBucket[]>(`/api/histogram${qs({ projectId, hours, bucketMinutes, environment })}`),
  getServiceHotspots: (projectId?: string, hours = 24, environment?: string, limit = 10) =>
    req<ServiceHotspotItem[]>(`/api/analytics/services${qs({ projectId, hours, environment, limit })}`),
  getEnvironments: (projectId?: string) =>
    req<string[]>(`/api/analytics/environments${qs({ projectId })}`),

  // Issues
  getIssues: (params: {
    projectId?: string;
    status?: string;
    activeOnly?: boolean;
    serviceName?: string;
    environment?: string;
    search?: string;
    sortBy?: string;
    page?: number;
    pageSize?: number;
  }) => req<PagedResult<IssueStack>>(`/api/issues${qs(params)}`),
  getIssueDetail: (id: string, projectId?: string) =>
    req<IssueDetailResponse>(`/api/issues/${encodeURIComponent(id)}${qs({ projectId })}`),
  getIssueHistogram: (id: string, hours = 24, projectId?: string) =>
    req<HistogramBucket[]>(`/api/issues/${encodeURIComponent(id)}/histogram${qs({ hours, projectId })}`),
  updateIssueStatus: (id: string, status: IssueStatus, options?: IssueStatusOptions, projectId?: string) =>
    req<IssueStack>(`/api/issues/${encodeURIComponent(id)}/status${qs({ projectId })}`, {
      method: 'PATCH',
      body: JSON.stringify({ status, ...(options ?? {}) })
    }),
  bulkUpdateIssues: (ids: string[], status: IssueStatus, options?: IssueStatusOptions, projectId?: string) =>
    req<{ updated: number; status: IssueStatus }>('/api/issues/bulk-status', {
      method: 'POST',
      body: JSON.stringify({ ids, status, ...(options ?? {}), projectId: projectId || null })
    }),
  getIssueActivities: (id: string, projectId?: string) =>
    req<IssueActivity[]>(`/api/issues/${encodeURIComponent(id)}/activities${qs({ projectId })}`),
  addIssueComment: (id: string, content: string, projectId?: string) =>
    req<IssueActivity>(`/api/issues/${encodeURIComponent(id)}/comments${qs({ projectId })}`, {
      method: 'POST',
      body: JSON.stringify({ content })
    }),
  deleteIssueComment: (id: string, activityId: string) =>
    req<{ deleted: boolean }>(`/api/issues/${encodeURIComponent(id)}/comments/${encodeURIComponent(activityId)}`, {
      method: 'DELETE'
    }),

  // Saved Log Views
  getSavedViews: (projectId?: string) => req<SavedLogView[]>(`/api/saved-views${qs({ projectId })}`),
  saveSavedView: (payload: {
    id?: string;
    projectId?: string | null;
    name: string;
    queryJson: string;
    isShared?: boolean;
  }) =>
    req<SavedLogView>('/api/saved-views', {
      method: 'POST',
      body: JSON.stringify(payload)
    }),
  deleteSavedView: (id: string) =>
    req<{ deleted: boolean }>(`/api/saved-views/${encodeURIComponent(id)}`, { method: 'DELETE' }),

  // Events & Export
  getEvents: (params: EventFilterParams & { page?: number; pageSize?: number }) =>
    req<PagedResult<LogEvent>>(`/api/events${qs(params)}`),
  getSurroundingEvents: (id: string, windowSeconds = 30, limit = 15, projectId?: string) =>
    req<SurroundingEventsResponse>(`/api/events/${encodeURIComponent(id)}/surrounding${qs({ windowSeconds, limit, projectId })}`),
  getExportEventsUrl: (format: 'csv' | 'json', params: EventFilterParams) =>
    `/api/events/export${qs({ format, ...params })}`,

  // Projects
  getProjects: () => req<ProjectInfo[]>('/api/projects'),
  createProject: (payload: { name: string; platform: string; retentionDays: number; dailyEventQuota?: number }) =>
    req<ProjectInfo>('/api/projects', { method: 'POST', body: JSON.stringify(payload) }),
  updateProject: (id: string, payload: { name?: string; platform?: string; retentionDays?: number; dailyEventQuota?: number }) =>
    req<ProjectInfo>(`/api/projects/${encodeURIComponent(id)}`, { method: 'PATCH', body: JSON.stringify(payload) }),
  rotateProjectKey: (id: string) =>
    req<ProjectInfo>(`/api/projects/${encodeURIComponent(id)}/rotate-key`, { method: 'POST' }),
  deleteProject: (id: string) => req<void>(`/api/projects/${encodeURIComponent(id)}`, { method: 'DELETE' }),
  sendProjectTestEvent: (id: string) =>
    req<{ ok: boolean; eventId: string; traceId: string; projectId: string; message: string }>(
      `/api/projects/${encodeURIComponent(id)}/test-event`,
      { method: 'POST' }
    ),

  // Alerts
  getAlerts: (projectId?: string) => req<AlertRule[]>(`/api/alerts${qs({ projectId })}`),
  getAlertDeliveries: (params: { projectId?: string; ruleId?: string; success?: boolean; page?: number; pageSize?: number }) =>
    req<PagedResult<AlertDeliveryRecord>>(`/api/alerts/deliveries${qs(params)}`),
  saveAlert: (rule: Partial<AlertRule> & { clearWebhookSecret?: boolean }) =>
    req<AlertRule>('/api/alerts', { method: 'POST', body: JSON.stringify(rule) }),
  toggleAlert: (id: string) => req<AlertRule>(`/api/alerts/${encodeURIComponent(id)}/toggle`, { method: 'PATCH' }),
  deleteAlert: (id: string) => req<void>(`/api/alerts/${encodeURIComponent(id)}`, { method: 'DELETE' }),
  testAlert: (id: string) =>
    req<{ success: boolean; statusCode: number; message: string }>(`/api/alerts/${encodeURIComponent(id)}/test`, {
      method: 'POST'
    }),

  // System Operations (Admin Only)
  getSystemStorage: () => req<SystemStorageInfo>('/api/system/storage'),
  updateSystemSettings: (payload: { publicBaseUrl?: string }) =>
    req<{ publicBaseUrl?: string | null }>('/api/system/settings', {
      method: 'PUT',
      body: JSON.stringify(payload)
    }),
  triggerRetentionPurge: () =>
    req<{ ok: boolean; purgedEvents: number; executedAtUtc: string }>('/api/system/purge', {
      method: 'POST'
    }),
  getAuditLogs: (params: { action?: string; actor?: string; projectId?: string; page?: number; pageSize?: number }) =>
    req<PagedResult<AuditLogRecord>>(`/api/system/audit-logs${qs(params)}`)
};

export { formatRelativeTime, formatTimestamp, formatDateTime } from '@/lib/format';
