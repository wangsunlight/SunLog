export type SunLogLevel = 'trace' | 'debug' | 'info' | 'warning' | 'error' | 'fatal';

export interface SunLogBrowserOptions {
  /** SunLog server base URL, e.g. "http://localhost:5100" */
  serverUrl: string;
  /** Project API key from SunLog Console */
  apiKey: string;
  /** Frontend application / service name */
  serviceName?: string;
  /** Environment name: production | staging | development */
  environment?: string;
  /** App release version for regression tracking */
  release?: string;
  /** Maximum breadcrumbs retained per error (default 25) */
  maxBreadcrumbs?: number;
  /** Flush batch threshold (default 15) */
  batchSize?: number;
  /** Flush timer interval ms (default 2500) */
  flushIntervalMs?: number;
  /** Automatically intercept window.onerror, unhandledrejection, clicks & fetch errors (default true) */
  autoInstrument?: boolean;
  /** Static tags attached to all events */
  tags?: Record<string, string>;
}

export interface SunLogBreadcrumb {
  timestamp: string;
  category: string;
  message: string;
  level: string;
  data?: Record<string, string>;
}

export interface SunLogFrontendEvent {
  id: string;
  timestamp: string;
  level: SunLogLevel;
  eventType: 'frontend' | 'error' | 'log' | 'trace';
  serviceName: string;
  environment: string;
  release: string;
  traceId?: string;
  durationMs?: number;
  userId?: string;
  userEmail?: string;
  message: string;
  exceptionType?: string;
  stackTrace?: string;
  breadcrumbs: SunLogBreadcrumb[];
  http?: {
    method?: string;
    url?: string;
    statusCode?: number;
    userAgent?: string;
  };
  tags: Record<string, string>;
  properties: Record<string, unknown>;
}

function randomId(): string {
  if (typeof crypto !== 'undefined' && typeof crypto.randomUUID === 'function') {
    return crypto.randomUUID().replace(/-/g, '');
  }
  return `${Date.now().toString(16)}${Math.random().toString(16).slice(2, 14)}`;
}

function safeStringify(value: unknown): string {
  const ancestors: object[] = [];
  try {
    return JSON.stringify(value, function (this: unknown, _key: string, val: unknown) {
      if (typeof val === 'bigint') return val.toString();
      if (typeof val === 'object' && val !== null) {
        while (ancestors.length > 0 && ancestors[ancestors.length - 1] !== this) {
          ancestors.pop();
        }
        if (ancestors.includes(val)) {
          return '[Circular]';
        }
        ancestors.push(val);
      }
      return val;
    });
  } catch {
    return String(value);
  }
}

/**
 * Zero-dependency browser & SPA observability SDK for SunLog.
 * Captures JS exceptions, unhandled promise rejections, failed fetch calls,
 * click/navigation breadcrumbs, and flushes via CORS-safe sendBeacon + fetch.
 */
export class SunLogBrowser {
  private readonly options: Required<Pick<SunLogBrowserOptions, 'serverUrl' | 'apiKey' | 'serviceName' | 'environment' | 'release' | 'maxBreadcrumbs' | 'batchSize' | 'flushIntervalMs' | 'autoInstrument'>> & {
    tags: Record<string, string>;
  };

  private readonly ingestUrl: string;
  private queue: SunLogFrontendEvent[] = [];
  private breadcrumbs: SunLogBreadcrumb[] = [];
  private user: { id?: string; email?: string } = {};
  private flushTimer: ReturnType<typeof setInterval> | null = null;
  private installed = false;
  private cleanups: Array<() => void> = [];

  constructor(options: SunLogBrowserOptions) {
    this.options = {
      serverUrl: options.serverUrl.replace(/\/+$/, ''),
      apiKey: options.apiKey,
      serviceName: options.serviceName ?? 'web-app',
      environment: options.environment ?? 'production',
      release: options.release ?? '1.0.0',
      maxBreadcrumbs: options.maxBreadcrumbs ?? 25,
      batchSize: options.batchSize ?? 15,
      flushIntervalMs: options.flushIntervalMs ?? 2500,
      autoInstrument: options.autoInstrument ?? true,
      tags: options.tags ?? {}
    };
    this.ingestUrl = `${this.options.serverUrl}/api/v1/ingest`;

    if (typeof window !== 'undefined') {
      this.startTimer();
      if (this.options.autoInstrument) {
        this.installAutoInstrumentation();
      }
    }
  }

  public setUser(id?: string, email?: string): void {
    this.user = { id, email };
  }

  public addBreadcrumb(category: string, message: string, level = 'info', data?: Record<string, string>): void {
    this.breadcrumbs.push({
      timestamp: new Date().toISOString(),
      category,
      message,
      level,
      data
    });
    if (this.breadcrumbs.length > this.options.maxBreadcrumbs) {
      this.breadcrumbs.splice(0, this.breadcrumbs.length - this.options.maxBreadcrumbs);
    }
  }

  public captureException(
    error: unknown,
    extra?: {
      component?: string;
      info?: string;
      traceId?: string;
      method?: string;
      url?: string;
      statusCode?: number;
      durationMs?: number;
      tags?: Record<string, string>;
      properties?: Record<string, unknown>;
    }
  ): void {
    const err = error instanceof Error ? error : new Error(typeof error === 'string' ? error : safeStringify(error));
    const event = this.createEvent('error', 'frontend', err.message || String(error), {
      exceptionType: err.name || 'Error',
      stackTrace: err.stack,
      traceId: extra?.traceId,
      method: extra?.method,
      url: extra?.url,
      statusCode: extra?.statusCode,
      durationMs: extra?.durationMs,
      tags: {
        ...(extra?.component ? { component: extra.component } : {}),
        ...(extra?.tags ?? {})
      },
      properties: {
        ...(extra?.info ? { lifecycleInfo: extra.info } : {}),
        ...(extra?.properties ?? {})
      }
    });
    this.enqueue(event);
  }

  public log(
    level: SunLogLevel,
    message: string,
    properties?: Record<string, unknown>,
    tags?: Record<string, string>,
    traceId?: string
  ): void {
    const eventType = level === 'error' || level === 'fatal' ? 'frontend' : 'log';
    const event = this.createEvent(level, eventType, message, { tags, properties, traceId });
    this.enqueue(event);
  }

  public flush(useBeacon = false): void {
    if (this.queue.length === 0) return;
    const batch = this.queue.splice(0, this.queue.length);
    for (const chunk of this.splitForTransport(batch, useBeacon)) {
      this.sendPayload(chunk.body, chunk.byteSize, useBeacon);
    }
  }

  private splitForTransport(batch: SunLogFrontendEvent[], useBeacon: boolean): Array<{ body: string; byteSize: number }> {
    const body = safeStringify(batch);
    const byteSize = this.measureUtf8Bytes(body);
    const maxBeaconBytes = 55_000;
    if (!useBeacon || byteSize <= maxBeaconBytes || batch.length <= 1) {
      return [{ body, byteSize }];
    }

    // Split oversized unload batches into <55 KiB beacon-safe chunks so browsers don't abort unload flush
    const chunks: Array<{ body: string; byteSize: number }> = [];
    let current: SunLogFrontendEvent[] = [];
    let currentBytes = 2; // "[]"
    for (const ev of batch) {
      const evJson = safeStringify(ev);
      const evBytes = this.measureUtf8Bytes(evJson) + 1;
      if (current.length > 0 && currentBytes + evBytes > maxBeaconBytes) {
        const chunkBody = safeStringify(current);
        chunks.push({ body: chunkBody, byteSize: this.measureUtf8Bytes(chunkBody) });
        current = [];
        currentBytes = 2;
      }
      current.push(ev);
      currentBytes += evBytes;
    }
    if (current.length > 0) {
      const chunkBody = safeStringify(current);
      chunks.push({ body: chunkBody, byteSize: this.measureUtf8Bytes(chunkBody) });
    }
    return chunks;
  }

  private measureUtf8Bytes(text: string): number {
    if (typeof Blob !== 'undefined') return new Blob([text]).size;
    return text.length * 3;
  }

  private sendPayload(body: string, byteSize: number, useBeacon: boolean): void {
    const fitsBeaconOrKeepalive = byteSize < 60_000;
    if (useBeacon && fitsBeaconOrKeepalive && typeof Blob !== 'undefined' && typeof navigator !== 'undefined' && typeof navigator.sendBeacon === 'function') {
      const blob = new Blob([body], { type: 'text/plain;charset=UTF-8' });
      const urlWithKey = `${this.ingestUrl}?apiKey=${encodeURIComponent(this.options.apiKey)}`;
      // Use CORS-safelisted text/plain MIME so cross-origin unload beacons never fail preflight
      if (navigator.sendBeacon(urlWithKey, blob)) return;
    }

    if (typeof fetch === 'function') {
      fetch(this.ingestUrl, {
        method: 'POST',
        keepalive: fitsBeaconOrKeepalive,
        headers: {
          'Content-Type': 'application/json',
          'X-SunLog-Key': this.options.apiKey
        },
        body
      }).catch(() => {
        // Never cascade SDK transport errors into user code
      });
    }
  }

  public destroy(): void {
    if (this.flushTimer !== null) {
      clearInterval(this.flushTimer);
      this.flushTimer = null;
    }
    this.flush(true);
    for (const cleanup of this.cleanups.splice(0)) {
      try {
        cleanup();
      } catch {
        // ignore
      }
    }
    this.installed = false;
  }

  private createEvent(
    level: SunLogLevel,
    eventType: SunLogFrontendEvent['eventType'],
    message: string,
    extra?: {
      exceptionType?: string;
      stackTrace?: string;
      traceId?: string;
      statusCode?: number;
      method?: string;
      url?: string;
      durationMs?: number;
      tags?: Record<string, string>;
      properties?: Record<string, unknown>;
    }
  ): SunLogFrontendEvent {
    const currentUrl = extra?.url ?? (typeof window !== 'undefined' ? window.location.href : undefined);
    return {
      id: randomId(),
      timestamp: new Date().toISOString(),
      level,
      eventType,
      serviceName: this.options.serviceName,
      environment: this.options.environment,
      release: this.options.release,
      traceId: extra?.traceId,
      durationMs: extra?.durationMs,
      userId: this.user.id,
      userEmail: this.user.email,
      message,
      exceptionType: extra?.exceptionType,
      stackTrace: extra?.stackTrace,
      breadcrumbs: this.breadcrumbs.map((b) => ({
        ...b,
        data: b.data ? { ...b.data } : undefined
      })),
      http: {
        method: extra?.method ?? 'GET',
        url: currentUrl,
        statusCode: extra?.statusCode,
        userAgent: typeof navigator !== 'undefined' ? navigator.userAgent : undefined
      },
      tags: {
        sdk: '@sunlog/browser/1.0.0',
        ...this.options.tags,
        ...(extra?.tags ?? {})
      },
      properties: extra?.properties ?? {}
    };
  }

  private enqueue(ev: SunLogFrontendEvent): void {
    const maxQueueSize = Math.max(200, this.options.batchSize * 10);
    if (this.queue.length >= maxQueueSize) {
      this.queue.shift();
    }
    this.queue.push(ev);
    if (this.queue.length >= this.options.batchSize || ev.level === 'error' || ev.level === 'fatal') {
      this.flush(false);
    }
  }

  private startTimer(): void {
    this.flushTimer = setInterval(() => this.flush(false), Math.max(500, this.options.flushIntervalMs));
  }

  private installAutoInstrumentation(): void {
    if (this.installed || typeof window === 'undefined') return;
    this.installed = true;

    const onError = (event: ErrorEvent) => {
      if (event.error) {
        this.captureException(event.error);
      } else {
        this.captureException(new Error(event.message || 'Script error'), {
          properties: { filename: event.filename, lineno: event.lineno, colno: event.colno }
        });
      }
    };
    window.addEventListener('error', onError);
    this.cleanups.push(() => window.removeEventListener('error', onError));

    const onRejection = (event: PromiseRejectionEvent) => {
      this.captureException(event.reason ?? new Error('Unhandled Promise Rejection'), {
        tags: { source: 'unhandledrejection' }
      });
    };
    window.addEventListener('unhandledrejection', onRejection);
    this.cleanups.push(() => window.removeEventListener('unhandledrejection', onRejection));

    const onClick = (ev: MouseEvent) => {
      const rawTarget = ev.target as HTMLElement | null;
      if (!rawTarget || typeof rawTarget.tagName !== 'string') return;
      const target = (rawTarget.closest?.('button,a,[role="button"],input,select') as HTMLElement | null) ?? rawTarget;
      const tag = target.tagName.toLowerCase();
      const id = target.id ? `#${target.id}` : '';
      const text = (target.innerText || '').trim().slice(0, 40);
      this.addBreadcrumb('ui.click', `点击 <${tag}${id}> ${text}`.trim());
    };
    window.addEventListener('click', onClick, { capture: true, passive: true });
    this.cleanups.push(() => window.removeEventListener('click', onClick, { capture: true }));

    // SPA route navigation breadcrumbs (pushState + replaceState + popstate)
    const origPushState = window.history.pushState;
    const boundPushState = origPushState.bind(window.history);
    window.history.pushState = (...args: Parameters<History['pushState']>) => {
      const from = window.location.pathname;
      boundPushState(...args);
      this.addBreadcrumb('navigation', `路由切换 ${from} -> ${window.location.pathname}`);
    };
    const origReplaceState = window.history.replaceState;
    const boundReplaceState = origReplaceState.bind(window.history);
    window.history.replaceState = (...args: Parameters<History['replaceState']>) => {
      const from = window.location.pathname;
      boundReplaceState(...args);
      if (from !== window.location.pathname) {
        this.addBreadcrumb('navigation', `路由替换 ${from} -> ${window.location.pathname}`);
      }
    };
    this.cleanups.push(() => {
      window.history.pushState = origPushState;
      window.history.replaceState = origReplaceState;
    });

    const onPopState = () => {
      this.addBreadcrumb('navigation', `浏览器回退/前进 -> ${window.location.pathname}`);
    };
    window.addEventListener('popstate', onPopState);
    this.cleanups.push(() => window.removeEventListener('popstate', onPopState));

    // Wrap fetch to record breadcrumbs & report 5xx/network failures (skipping SunLog ingest itself)
    if (typeof window.fetch === 'function') {
      const origFetch = window.fetch;
      const boundFetch = origFetch.bind(window);
      const resolvedIngestUrl = new URL(this.ingestUrl, window.location.origin).href;
      window.fetch = async (input: RequestInfo | URL, init?: RequestInit): Promise<Response> => {
        const rawUrl = typeof input === 'string' ? input : input instanceof URL ? input.toString() : input.url;
        let resolvedUrl = rawUrl;
        try {
          resolvedUrl = new URL(rawUrl, window.location.origin).href;
        } catch {
          // keep rawUrl
        }
        if (resolvedUrl.startsWith(resolvedIngestUrl)) {
          return boundFetch(input, init);
        }

        const method = (init?.method ?? (input instanceof Request ? input.method : 'GET')).toUpperCase();
        const started = performance.now();
        try {
          const resp = await boundFetch(input, init);
          const durationMs = Math.round(performance.now() - started);
          this.addBreadcrumb('fetch', `${method} ${rawUrl} -> ${resp.status} (${durationMs}ms)`, resp.ok ? 'info' : 'warning');

          if (resp.status >= 500) {
            const cleanUrl = rawUrl.split(/[?#]/)[0];
            this.enqueue(
              this.createEvent('error', 'frontend', `HTTP ${resp.status} on ${method} ${cleanUrl}`, {
                exceptionType: 'HttpFetchError',
                method,
                url: rawUrl,
                statusCode: resp.status,
                durationMs
              })
            );
          }
          return resp;
        } catch (err) {
          // Ignore intentional request cancellations (AbortController)
          if (init?.signal?.aborted || (err as { name?: string } | null)?.name === 'AbortError') {
            throw err;
          }
          const durationMs = Math.round(performance.now() - started);
          this.addBreadcrumb('fetch', `${method} ${rawUrl} -> NetworkError (${durationMs}ms)`, 'error');
          this.captureException(err, {
            method,
            url: rawUrl,
            durationMs,
            properties: { method, url: rawUrl, durationMs }
          });
          throw err;
        }
      };
      this.cleanups.push(() => {
        window.fetch = origFetch;
      });
    }

    const onVisibilityChange = () => {
      if (document.visibilityState === 'hidden') {
        this.flush(true);
      }
    };
    document.addEventListener('visibilitychange', onVisibilityChange);
    this.cleanups.push(() => document.removeEventListener('visibilitychange', onVisibilityChange));

    const onPageHide = () => this.flush(true);
    window.addEventListener('pagehide', onPageHide);
    this.cleanups.push(() => window.removeEventListener('pagehide', onPageHide));
  }
}

let defaultClient: SunLogBrowser | null = null;

export function initSunLog(options: SunLogBrowserOptions): SunLogBrowser {
  if (defaultClient) {
    defaultClient.destroy();
  }
  defaultClient = new SunLogBrowser(options);
  return defaultClient;
}

export function getSunLog(): SunLogBrowser | null {
  return defaultClient;
}

/**
 * Vue 3 Plugin (zero runtime dependency on vue package):
 * Usage: `app.use(SunLogVuePlugin, { serverUrl: 'http://localhost:5100', apiKey: '...' })`
 */
export const SunLogVuePlugin = {
  install(
    app: {
      config: {
        // eslint-disable-next-line @typescript-eslint/no-explicit-any
        errorHandler?: (err: unknown, instance: any, info: string) => void;
        // eslint-disable-next-line @typescript-eslint/no-explicit-any
        globalProperties?: Record<string, any>;
      };
    },
    options: SunLogBrowserOptions
  ): void {
    const client = initSunLog(options);
    if (app.config.globalProperties) {
      app.config.globalProperties.$sunlog = client;
    }

    const prevHandler = app.config.errorHandler;
    // eslint-disable-next-line @typescript-eslint/no-explicit-any
    app.config.errorHandler = (err: unknown, instance: any, info: string) => {
      const compName =
        (instance as { $options?: { name?: string; __name?: string } } | null)?.$options?.name ??
        (instance as { $options?: { __name?: string } } | null)?.$options?.__name ??
        'AnonymousComponent';

      client.captureException(err, {
        component: compName,
        info,
        tags: { framework: 'vue3' }
      });

      if (typeof prevHandler === 'function') {
        prevHandler(err, instance, info);
      }
    };
  }
};
