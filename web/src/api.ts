export type LogEventLevel = 'trace' | 'debug' | 'info' | 'warning' | 'error' | 'fatal';
export type LogEventType = 'log' | 'error' | 'frontend' | 'trace';
export type IssueStatus = 'open' | 'fixed' | 'ignored' | 'regressed';
export type AlertTriggerType = 'firstSeen' | 'regression' | 'spikeRate';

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
  metadataProvider: string;
  eventProvider: string;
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

export interface StorageDriverDescriptor {
  id: string;
  name: string;
  category: string;
  supportsMetadata: boolean;
  supportsEvents: boolean;
  recommendedScale: string;
  highlights: string;
}

export interface StorageSystemInfo {
  topology: {
    metadataProvider: string;
    eventProvider: string;
    isHybridMode: boolean;
    supportedDrivers: StorageDriverDescriptor[];
  };
  pipeline: {
    channelCapacity: number;
    batchSize: number;
    flushIntervalMs: number;
    infoSampleRate: number;
    enableDiskWal: boolean;
    enablePiiScrubbing: boolean;
  };
  security?: {
    adminAuthEnabled: boolean;
    requireApiKey: boolean;
    ingestRateLimitPerMinute: number;
  };
  mcp?: {
    enabled: boolean;
    endpoint: string;
    tools: string[];
  };
}

export interface SourceMapArtifact {
  projectId: string;
  release: string;
  fileName: string;
  sizeBytes: number;
  uploadedAt: string;
}

async function req<T>(url: string, init?: RequestInit): Promise<T> {
  const resp = await fetch(url, {
    credentials: 'same-origin',
    headers: { 'Content-Type': 'application/json', ...(init?.headers ?? {}) },
    ...init
  });
  if (!resp.ok) {
    const text = await resp.text();
    throw new Error(text || `HTTP ${resp.status}`);
  }
  if (resp.status === 204) return undefined as T;
  return resp.json() as Promise<T>;
}

function qs(params: Record<string, string | number | undefined | null>): string {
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
  getAuthStatus: () => req<{ authRequired: boolean; authenticated: boolean }>('/api/auth/status'),
  login: (password: string) =>
    req<{ authenticated: boolean; token?: string }>('/api/auth/login', {
      method: 'POST',
      body: JSON.stringify({ password })
    }),
  logout: () => req<{ authenticated: boolean }>('/api/auth/logout', { method: 'POST' }),

  getDashboard: (projectId?: string, hours = 24) =>
    req<DashboardStats>(`/api/dashboard${qs({ projectId, hours })}`),

  getHistogram: (projectId?: string, hours = 24, bucketMinutes?: number) =>
    req<HistogramBucket[]>(`/api/histogram${qs({ projectId, hours, bucketMinutes })}`),

  getIssues: (params: {
    projectId?: string;
    status?: string;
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

  getEvents: (params: {
    projectId?: string;
    minLevel?: string;
    level?: string;
    eventType?: string;
    serviceName?: string;
    traceId?: string;
    stackHash?: string;
    search?: string;
    page?: number;
    pageSize?: number;
  }) => req<PagedResult<LogEvent>>(`/api/events${qs(params)}`),

  getExportEventsUrl: (
    format: 'csv' | 'json',
    params: {
      projectId?: string;
      minLevel?: string;
      eventType?: string;
      traceId?: string;
      search?: string;
    }
  ) => `/api/events/export${qs({ format, ...params })}`,

  getProjects: () => req<ProjectInfo[]>('/api/projects'),

  createProject: (payload: { name: string; platform: string; retentionDays: number }) =>
    req<ProjectInfo>('/api/projects', {
      method: 'POST',
      body: JSON.stringify(payload)
    }),

  updateProject: (id: string, payload: { name?: string; platform?: string; retentionDays?: number }) =>
    req<ProjectInfo>(`/api/projects/${encodeURIComponent(id)}`, {
      method: 'PATCH',
      body: JSON.stringify(payload)
    }),

  rotateProjectKey: (id: string) =>
    req<ProjectInfo>(`/api/projects/${encodeURIComponent(id)}/rotate-key`, { method: 'POST' }),

  deleteProject: (id: string) =>
    req<void>(`/api/projects/${encodeURIComponent(id)}`, { method: 'DELETE' }),

  getSourceMaps: (projectId?: string) => req<SourceMapArtifact[]>(`/api/sourcemaps${qs({ projectId })}`),

  getAlerts: (projectId?: string) => req<AlertRule[]>(`/api/alerts${qs({ projectId })}`),

  saveAlert: (rule: Partial<AlertRule>) =>
    req<AlertRule>('/api/alerts', {
      method: 'POST',
      body: JSON.stringify(rule)
    }),

  toggleAlert: (id: string) =>
    req<AlertRule>(`/api/alerts/${encodeURIComponent(id)}/toggle`, { method: 'PATCH' }),

  deleteAlert: (id: string) =>
    req<void>(`/api/alerts/${encodeURIComponent(id)}`, { method: 'DELETE' }),

  testAlert: (id: string) =>
    req<{ success: boolean; statusCode: number; message: string }>(`/api/alerts/${encodeURIComponent(id)}/test`, {
      method: 'POST'
    }),

  getStorageInfo: () => req<StorageSystemInfo>('/api/system/storage'),

  simulateDemoTraffic: (projectId?: string, count = 36) =>
    req<{ simulated: number; projectId: string }>(`/api/demo/simulate${qs({ projectId, count })}`, {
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
