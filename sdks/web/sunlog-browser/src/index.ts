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

/**
 * Zero-dependency browser & SPA observability SDK for SunLog.
 * Captures JS exceptions, unhandled promise rejections, failed fetch calls,
 * click/navigation breadcrumbs, and flushes via keepalive fetch + sendBeacon.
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

  public captureException(error: unknown, extra?: { component?: string; info?: string; tags?: Record<string, string>; properties?: Record<string, unknown> }): void {
    const err = error instanceof Error ? error : new Error(typeof error === 'string' ? error : JSON.stringify(error));
    const event = this.createEvent('error', 'frontend', err.message || String(error), {
      exceptionType: err.name || 'Error',
      stackTrace: err.stack,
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

  public log(level: SunLogLevel, message: string, properties?: Record<string, unknown>, tags?: Record<string, string>): void {
    const eventType = level === 'error' || level === 'fatal' ? 'frontend' : 'log';
    const event = this.createEvent(level, eventType, message, { tags, properties });
    this.enqueue(event);
  }

  public flush(useBeacon = false): void {
    if (this.queue.length === 0) return;
    const batch = this.queue.splice(0, this.queue.length);
    const body = JSON.stringify(batch);

    if (useBeacon && typeof navigator !== 'undefined' && typeof navigator.sendBeacon === 'function') {
      const urlWithKey = `${this.ingestUrl}?apiKey=${encodeURIComponent(this.options.apiKey)}`;
      const blob = new Blob([body], { type: 'application/json' });
      navigator.sendBeacon(urlWithKey, blob);
      return;
    }

    if (typeof fetch === 'function') {
      fetch(this.ingestUrl, {
        method: 'POST',
        keepalive: true,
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
  }

  private createEvent(
    level: SunLogLevel,
    eventType: SunLogFrontendEvent['eventType'],
    message: string,
    extra?: {
      exceptionType?: string;
      stackTrace?: string;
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
      durationMs: extra?.durationMs,
      userId: this.user.id,
      userEmail: this.user.email,
      message,
      exceptionType: extra?.exceptionType,
      stackTrace: extra?.stackTrace,
      breadcrumbs: [...this.breadcrumbs],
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

    window.addEventListener('error', (event: ErrorEvent) => {
      if (event.error) {
        this.captureException(event.error);
      } else {
        this.captureException(new Error(event.message || 'Script error'), {
          properties: { filename: event.filename, lineno: event.lineno, colno: event.colno }
        });
      }
    });

    window.addEventListener('unhandledrejection', (event: PromiseRejectionEvent) => {
      this.captureException(event.reason ?? new Error('Unhandled Promise Rejection'), {
        tags: { source: 'unhandledrejection' }
      });
    });

    // Click breadcrumbs
    window.addEventListener(
      'click',
      (ev: MouseEvent) => {
        const target = ev.target as HTMLElement | null;
        if (!target) return;
        const tag = target.tagName.toLowerCase();
        const id = target.id ? `#${target.id}` : '';
        const text = (target.innerText || '').trim().slice(0, 40);
        this.addBreadcrumb('ui.click', `点击 <${tag}${id}> ${text}`.trim());
      },
      { capture: true, passive: true }
    );

    // SPA route navigation breadcrumbs
    const origPushState = window.history.pushState.bind(window.history);
    window.history.pushState = (...args: Parameters<History['pushState']>) => {
      const from = window.location.pathname;
      origPushState(...args);
      this.addBreadcrumb('navigation', `路由切换 ${from} -> ${window.location.pathname}`);
    };
    window.addEventListener('popstate', () => {
      this.addBreadcrumb('navigation', `浏览器回退/前进 -> ${window.location.pathname}`);
    });

    // Wrap fetch to record breadcrumbs & report 5xx/network failures (skipping SunLog ingest itself)
    if (typeof window.fetch === 'function') {
      const origFetch = window.fetch.bind(window);
      window.fetch = async (input: RequestInfo | URL, init?: RequestInit): Promise<Response> => {
        const url = typeof input === 'string' ? input : input instanceof URL ? input.toString() : input.url;
        if (url.startsWith(this.options.serverUrl)) {
          return origFetch(input, init);
        }

        const method = (init?.method ?? 'GET').toUpperCase();
        const started = performance.now();
        try {
          const resp = await origFetch(input, init);
          const durationMs = Math.round(performance.now() - started);
          this.addBreadcrumb('fetch', `${method} ${url} -> ${resp.status} (${durationMs}ms)`, resp.ok ? 'info' : 'warning');

          if (resp.status >= 500) {
            this.enqueue(
              this.createEvent('error', 'frontend', `HTTP ${resp.status} on ${method} ${url}`, {
                exceptionType: 'HttpFetchError',
                method,
                url,
                statusCode: resp.status,
                durationMs
              })
            );
          }
          return resp;
        } catch (err) {
          const durationMs = Math.round(performance.now() - started);
          this.addBreadcrumb('fetch', `${method} ${url} -> NetworkError (${durationMs}ms)`, 'error');
          this.captureException(err, { properties: { method, url, durationMs } });
          throw err;
        }
      };
    }

    // Flush reliably when user hides or leaves the tab
    document.addEventListener('visibilitychange', () => {
      if (document.visibilityState === 'hidden') {
        this.flush(true);
      }
    });
    window.addEventListener('pagehide', () => this.flush(true));
  }
}

let defaultClient: SunLogBrowser | null = null;

export function initSunLog(options: SunLogBrowserOptions): SunLogBrowser {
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
        errorHandler?: (err: unknown, instance: unknown, info: string) => void;
        globalProperties?: Record<string, unknown>;
      };
    },
    options: SunLogBrowserOptions
  ): void {
    const client = initSunLog(options);
    if (app.config.globalProperties) {
      app.config.globalProperties.$sunlog = client;
    }

    const prevHandler = app.config.errorHandler;
    app.config.errorHandler = (err: unknown, instance: unknown, info: string) => {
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
