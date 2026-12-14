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
  /** App release version tag */
  release?: string;
  /** Maximum breadcrumbs retained per error (default 25) */
  maxBreadcrumbs?: number;
  /** Flush batch threshold (default 15) */
  batchSize?: number;
  /** Flush timer interval ms (default 2500) */
  flushIntervalMs?: number;
  /** Automatically intercept window.onerror, unhandledrejection, clicks, fetch & XHR (default true) */
  autoInstrument?: boolean;
  /**
   * URL patterns allowed to receive W3C `traceparent` headers for frontend-to-backend trace correlation.
   * Defaults to same-origin requests only to avoid triggering unexpected CORS preflights on third-party domains.
   * Pass `[]` to disable trace header propagation.
   */
  tracePropagationTargets?: Array<string | RegExp>;
  /** Error message patterns to ignore (appended to sensible browser noise defaults unless disableDefaultIgnoreErrors is true) */
  ignoreErrors?: Array<string | RegExp>;
  /** Disable built-in browser noise filters (e.g. ResizeObserver loop, cross-origin Script error) */
  disableDefaultIgnoreErrors?: boolean;
  /** Sampling rate between 0.0 and 1.0 (default 1.0) */
  sampleRate?: number;
  /** Capture failed <script>, <link>, <img>, <audio>, <video> resource load errors (default false) */
  captureResourceErrors?: boolean;
  /** Hook invoked before enqueueing an event; return null or false to drop, or return/mutate the event */
  beforeSend?: (event: SunLogFrontendEvent) => SunLogFrontendEvent | null | false | void;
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

export interface ReactErrorInfo {
  componentStack?: string | null;
}

const DEFAULT_IGNORE_ERRORS: Array<string | RegExp> = [
  /^ResizeObserver loop (limit exceeded|completed with undelivered notifications)/i,
  /^Script error\.?$/i,
  /^Non-Error promise rejection captured/i
];

const TRACEPARENT_REGEX = /^[\da-f]{2}-([\da-f]{32})-[\da-f]{16}-[\da-f]{2}$/i;

function randomHex(byteLength: number): string {
  const bytes = new Uint8Array(byteLength);
  if (typeof crypto !== 'undefined' && typeof crypto.getRandomValues === 'function') {
    crypto.getRandomValues(bytes);
  } else {
    for (let i = 0; i < byteLength; i++) {
      bytes[i] = Math.floor(Math.random() * 256);
    }
  }
  let allZero = true;
  let out = '';
  for (let i = 0; i < byteLength; i++) {
    if (bytes[i] !== 0) allZero = false;
    out += bytes[i].toString(16).padStart(2, '0');
  }
  if (allZero) {
    return out.slice(0, -2) + '01';
  }
  return out;
}

function randomId(): string {
  if (typeof crypto !== 'undefined' && typeof crypto.randomUUID === 'function') {
    return crypto.randomUUID().replace(/-/g, '');
  }
  return randomHex(16);
}

function createTraceContext(): { traceId: string; spanId: string; traceparent: string } {
  const traceId = randomHex(16);
  const spanId = randomHex(8);
  return {
    traceId,
    spanId,
    traceparent: `00-${traceId}-${spanId}-01`
  };
}

function parseTraceId(traceparent: string | null | undefined): string | undefined {
  if (!traceparent) return undefined;
  const match = TRACEPARENT_REGEX.exec(traceparent.trim());
  if (!match) return undefined;
  const traceId = match[1].toLowerCase();
  return /^0+$/.test(traceId) ? undefined : traceId;
}

function readHeaderCaseInsensitive(headers: HeadersInit | undefined, name: string): string | undefined {
  if (!headers) return undefined;
  const target = name.toLowerCase();
  if (typeof Headers !== 'undefined' && headers instanceof Headers) {
    return headers.get(name) ?? undefined;
  }
  if (Array.isArray(headers)) {
    for (const [k, v] of headers) {
      if (k.toLowerCase() === target) return v;
    }
    return undefined;
  }
  for (const [k, v] of Object.entries(headers)) {
    if (k.toLowerCase() === target) return v;
  }
  return undefined;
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

interface XhrMeta {
  method: string;
  rawUrl: string;
  resolvedUrl: string;
  traceId?: string;
  hasTraceparent: boolean;
  startedAt: number;
  aborted: boolean;
  finished: boolean;
}

/**
 * Zero-dependency browser, Vue 3 & React observability SDK for SunLog.
 * Captures JS exceptions, unhandled promise rejections, failed fetch & XHR calls,
 * click/navigation breadcrumbs, W3C traceparent propagation, and flushes via CORS-safe sendBeacon + fetch.
 */
export class SunLogBrowser {
  private readonly options: Required<
    Pick<
      SunLogBrowserOptions,
      | 'serverUrl'
      | 'apiKey'
      | 'serviceName'
      | 'environment'
      | 'release'
      | 'maxBreadcrumbs'
      | 'batchSize'
      | 'flushIntervalMs'
      | 'autoInstrument'
      | 'disableDefaultIgnoreErrors'
      | 'sampleRate'
      | 'captureResourceErrors'
    >
  > & {
    tags: Record<string, string>;
    tracePropagationTargets?: Array<string | RegExp>;
    ignorePatterns: Array<string | RegExp>;
    beforeSend?: SunLogBrowserOptions['beforeSend'];
  };

  private readonly ingestUrl: string;
  private readonly rawFetch: typeof fetch | null;
  private queue: SunLogFrontendEvent[] = [];
  private breadcrumbs: SunLogBreadcrumb[] = [];
  private user: { id?: string; email?: string } = {};
  private flushTimer: ReturnType<typeof setInterval> | null = null;
  private errorFlushTimer: ReturnType<typeof setTimeout> | null = null;
  private retryTimers = new Set<ReturnType<typeof setTimeout>>();
  private droppedCount = 0;
  private installed = false;
  private destroyed = false;
  private cleanups: Array<() => void> = [];

  constructor(options: SunLogBrowserOptions) {
    const disableDefaults = options.disableDefaultIgnoreErrors ?? false;
    const rawSampleRate = options.sampleRate ?? 1.0;
    const sampleRate = Number.isFinite(rawSampleRate) ? Math.min(1, Math.max(0, rawSampleRate)) : 1.0;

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
      disableDefaultIgnoreErrors: disableDefaults,
      sampleRate,
      captureResourceErrors: options.captureResourceErrors ?? false,
      tracePropagationTargets: options.tracePropagationTargets,
      ignorePatterns: [
        ...(disableDefaults ? [] : DEFAULT_IGNORE_ERRORS),
        ...(options.ignoreErrors ?? [])
      ],
      beforeSend: options.beforeSend,
      tags: options.tags ?? {}
    };
    this.ingestUrl = `${this.options.serverUrl}/api/v1/ingest`;
    this.rawFetch = typeof window !== 'undefined' && typeof window.fetch === 'function'
      ? window.fetch.bind(window)
      : typeof fetch === 'function'
        ? fetch
        : null;

    if (typeof window !== 'undefined') {
      this.startTimer();
      if (this.options.autoInstrument) {
        this.installAutoInstrumentation();
      }
    }
  }

  public getDroppedCount(): number {
    return this.droppedCount;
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
    if (this.errorFlushTimer !== null) {
      clearTimeout(this.errorFlushTimer);
      this.errorFlushTimer = null;
    }
    if (this.queue.length === 0) return;
    const batch = this.queue.splice(0, this.queue.length);
    for (const chunk of this.splitForTransport(batch, useBeacon)) {
      this.sendPayload(chunk.body, chunk.byteSize, chunk.count, useBeacon, 0);
    }
  }

  private splitForTransport(
    batch: SunLogFrontendEvent[],
    useBeacon: boolean
  ): Array<{ body: string; byteSize: number; count: number }> {
    const encoded = batch.map((ev) => safeStringify(ev));
    const fullBody = `[${encoded.join(',')}]`;
    const fullBytes = this.measureUtf8Bytes(fullBody);
    const maxBeaconBytes = 55_000;
    if (!useBeacon || fullBytes <= maxBeaconBytes || batch.length <= 1) {
      return [{ body: fullBody, byteSize: fullBytes, count: batch.length }];
    }

    // Split oversized unload batches into <55 KiB beacon-safe chunks without double-stringifying events
    const chunks: Array<{ body: string; byteSize: number; count: number }> = [];
    let parts: string[] = [];
    let currentBytes = 2; // "[]"
    for (const evJson of encoded) {
      const evBytes = this.measureUtf8Bytes(evJson) + (parts.length > 0 ? 1 : 0);
      if (parts.length > 0 && currentBytes + evBytes > maxBeaconBytes) {
        chunks.push({ body: `[${parts.join(',')}]`, byteSize: currentBytes, count: parts.length });
        parts = [];
        currentBytes = 2;
      }
      parts.push(evJson);
      currentBytes += this.measureUtf8Bytes(evJson) + (parts.length > 1 ? 1 : 0);
    }
    if (parts.length > 0) {
      chunks.push({ body: `[${parts.join(',')}]`, byteSize: currentBytes, count: parts.length });
    }
    return chunks;
  }

  private measureUtf8Bytes(text: string): number {
    if (typeof TextEncoder !== 'undefined') return new TextEncoder().encode(text).length;
    if (typeof Blob !== 'undefined') return new Blob([text]).size;
    return text.length * 3;
  }

  private sendPayload(body: string, byteSize: number, count: number, useBeacon: boolean, attempt: number): void {
    const fitsBeaconOrKeepalive = byteSize < 60_000;
    if (
      useBeacon &&
      fitsBeaconOrKeepalive &&
      typeof Blob !== 'undefined' &&
      typeof navigator !== 'undefined' &&
      typeof navigator.sendBeacon === 'function'
    ) {
      const blob = new Blob([body], { type: 'text/plain;charset=UTF-8' });
      const urlWithKey = `${this.ingestUrl}?apiKey=${encodeURIComponent(this.options.apiKey)}`;
      // Use CORS-safelisted text/plain MIME so cross-origin unload beacons never fail preflight
      if (navigator.sendBeacon(urlWithKey, blob)) return;
    }

    const transportFetch = this.rawFetch;
    if (!transportFetch) {
      this.droppedCount += count;
      return;
    }

    const scheduleRetryOrDrop = () => {
      const maxRetries = 2;
      if (useBeacon || this.destroyed || attempt >= maxRetries) {
        this.droppedCount += count;
        return;
      }
      const delayMs = 300 * Math.pow(2, attempt);
      const timer = setTimeout(() => {
        this.retryTimers.delete(timer);
        if (!this.destroyed) {
          this.sendPayload(body, byteSize, count, false, attempt + 1);
        }
      }, delayMs);
      this.retryTimers.add(timer);
    };

    transportFetch(this.ingestUrl, {
      method: 'POST',
      keepalive: fitsBeaconOrKeepalive,
      headers: {
        'Content-Type': 'application/json',
        'X-SunLog-Key': this.options.apiKey
      },
      body
    })
      .then(async (resp) => {
        if (resp.ok) {
          // Check admission receipt when present: HTTP 202 with accepted === 0 indicates server backpressure
          try {
            const data = (await resp.json()) as { accepted?: number; received?: number; quotaRejected?: number };
            if (typeof data?.accepted === 'number' && data.accepted === 0 && (data.received ?? count) > 0 && !data.quotaRejected) {
              scheduleRetryOrDrop();
            }
          } catch {
            // Non-JSON 2xx receipt treated as delivered
          }
          return;
        }
        // Retry transient 408 / 429 / 5xx; drop permanent 4xx client errors
        if (resp.status === 408 || resp.status === 429 || resp.status >= 500) {
          scheduleRetryOrDrop();
        } else {
          this.droppedCount += count;
        }
      })
      .catch(() => {
        scheduleRetryOrDrop();
      });
  }

  public destroy(): void {
    this.destroyed = true;
    if (this.flushTimer !== null) {
      clearInterval(this.flushTimer);
      this.flushTimer = null;
    }
    if (this.errorFlushTimer !== null) {
      clearTimeout(this.errorFlushTimer);
      this.errorFlushTimer = null;
    }
    for (const timer of this.retryTimers) {
      clearTimeout(timer);
    }
    this.retryTimers.clear();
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

  private resolveAbsoluteUrl(rawUrl: string): string {
    if (typeof window === 'undefined') return rawUrl;
    try {
      return new URL(rawUrl, window.location.origin).href;
    } catch {
      return rawUrl;
    }
  }

  private shouldPropagateTrace(resolvedUrl: string): boolean {
    if (typeof window === 'undefined') return false;
    const targets = this.options.tracePropagationTargets;
    if (targets === undefined) {
      // Safe default: propagate traceparent only to same-origin requests so third-party CORS isn't broken
      try {
        return new URL(resolvedUrl, window.location.origin).origin === window.location.origin;
      } catch {
        return false;
      }
    }
    if (targets.length === 0) return false;
    return targets.some((pattern) =>
      typeof pattern === 'string' ? resolvedUrl.includes(pattern) : pattern.test(resolvedUrl)
    );
  }

  private shouldIgnoreEvent(ev: SunLogFrontendEvent): boolean {
    if (ev.level !== 'error' && ev.level !== 'fatal') return false;
    if (this.options.ignorePatterns.length === 0) return false;
    const msg = ev.message || '';
    const typed = ev.exceptionType ? `${ev.exceptionType}: ${msg}` : msg;
    return this.options.ignorePatterns.some((pattern) =>
      typeof pattern === 'string'
        ? msg.includes(pattern) || typed.includes(pattern)
        : pattern.test(msg) || pattern.test(typed)
    );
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
        sdk: '@sunlog/browser/1.1.0',
        ...this.options.tags,
        ...(extra?.tags ?? {})
      },
      properties: extra?.properties ?? {}
    };
  }

  private enqueue(ev: SunLogFrontendEvent): void {
    if (this.shouldIgnoreEvent(ev)) return;

    if (this.options.sampleRate <= 0) return;
    if (this.options.sampleRate < 1 && Math.random() > this.options.sampleRate) return;

    let finalEvent = ev;
    if (typeof this.options.beforeSend === 'function') {
      try {
        const result = this.options.beforeSend(ev);
        if (result === null || result === false) return;
        if (result && typeof result === 'object') {
          finalEvent = result;
        }
      } catch {
        // Never allow a faulty beforeSend callback to break user code
      }
    }

    const maxQueueSize = Math.max(200, this.options.batchSize * 10);
    if (this.queue.length >= maxQueueSize) {
      this.queue.shift();
      this.droppedCount++;
    }
    this.queue.push(finalEvent);
    if (this.queue.length >= this.options.batchSize) {
      this.flush(false);
    } else if ((finalEvent.level === 'error' || finalEvent.level === 'fatal') && this.errorFlushTimer === null) {
      // Micro-batch rapid error bursts (e.g. render loops) over 50ms instead of firing 1 fetch per error
      this.errorFlushTimer = setTimeout(() => {
        this.errorFlushTimer = null;
        this.flush(false);
      }, 50);
    }
  }

  private startTimer(): void {
    this.flushTimer = setInterval(() => this.flush(false), Math.max(500, this.options.flushIntervalMs));
  }

  private installAutoInstrumentation(): void {
    if (this.installed || typeof window === 'undefined') return;
    this.installed = true;

    const resolvedIngestUrl = this.resolveAbsoluteUrl(this.ingestUrl);

    const onError = (event: Event) => {
      const errEvent = event as ErrorEvent;
      const isRuntimeError =
        (typeof ErrorEvent !== 'undefined' && event instanceof ErrorEvent) ||
        Boolean(errEvent.error) ||
        Boolean(errEvent.message);

      if (isRuntimeError) {
        if (errEvent.error) {
          this.captureException(errEvent.error);
        } else {
          this.captureException(new Error(errEvent.message || 'Script error'), {
            properties: { filename: errEvent.filename, lineno: errEvent.lineno, colno: errEvent.colno }
          });
        }
        return;
      }

      if (!this.options.captureResourceErrors) return;
      const target = event.target as HTMLElement | null;
      if (!target || target === (window as unknown) || typeof target.tagName !== 'string') return;
      const tag = target.tagName.toUpperCase();
      if (!['SCRIPT', 'LINK', 'IMG', 'AUDIO', 'VIDEO'].includes(tag)) return;

      const resourceUrl =
        (target as HTMLScriptElement | HTMLImageElement).src ||
        (target as HTMLLinkElement).href ||
        target.getAttribute('src') ||
        target.getAttribute('href') ||
        'unknown';

      this.addBreadcrumb('resource', `资源加载失败 <${tag.toLowerCase()}> ${resourceUrl}`, 'error');
      this.enqueue(
        this.createEvent('error', 'frontend', `Failed to load <${tag.toLowerCase()}> resource: ${resourceUrl}`, {
          exceptionType: 'ResourceLoadError',
          url: resourceUrl,
          tags: { source: 'resource', resourceTag: tag.toLowerCase() },
          properties: { tagName: tag.toLowerCase(), resourceUrl }
        })
      );
    };
    window.addEventListener('error', onError, true);
    this.cleanups.push(() => window.removeEventListener('error', onError, true));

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
      const text = (target.textContent || '').replace(/\s+/g, ' ').trim().slice(0, 40);
      this.addBreadcrumb('ui.click', `点击 <${tag}${id}> ${text}`.trim());
    };
    window.addEventListener('click', onClick, { capture: true, passive: true });
    this.cleanups.push(() => window.removeEventListener('click', onClick, { capture: true }));

    // SPA route navigation breadcrumbs (pushState + replaceState + popstate)
    const origPushState = window.history.pushState;
    const boundPushState = origPushState.bind(window.history);
    const wrappedPushState: History['pushState'] = (...args) => {
      const from = window.location.pathname;
      boundPushState(...args);
      this.addBreadcrumb('navigation', `路由切换 ${from} -> ${window.location.pathname}`);
    };
    window.history.pushState = wrappedPushState;

    const origReplaceState = window.history.replaceState;
    const boundReplaceState = origReplaceState.bind(window.history);
    const wrappedReplaceState: History['replaceState'] = (...args) => {
      const from = window.location.pathname;
      boundReplaceState(...args);
      if (from !== window.location.pathname) {
        this.addBreadcrumb('navigation', `路由替换 ${from} -> ${window.location.pathname}`);
      }
    };
    window.history.replaceState = wrappedReplaceState;
    this.cleanups.push(() => {
      if (window.history.pushState === wrappedPushState) window.history.pushState = origPushState;
      if (window.history.replaceState === wrappedReplaceState) window.history.replaceState = origReplaceState;
    });

    const onPopState = () => {
      this.addBreadcrumb('navigation', `浏览器回退/前进 -> ${window.location.pathname}`);
    };
    window.addEventListener('popstate', onPopState);
    this.cleanups.push(() => window.removeEventListener('popstate', onPopState));

    const recordHttpResponse = (
      kind: 'fetch' | 'xhr',
      method: string,
      rawUrl: string,
      status: number,
      durationMs: number,
      traceId?: string
    ) => {
      this.addBreadcrumb(
        kind,
        `${method} ${rawUrl} -> ${status} (${durationMs}ms)`,
        status >= 200 && status < 400 ? 'info' : 'warning',
        traceId ? { traceId } : undefined
      );
      if (status >= 500) {
        const cleanUrl = rawUrl.split(/[?#]/)[0];
        this.enqueue(
          this.createEvent('error', 'frontend', `HTTP ${status} on ${method} ${cleanUrl}`, {
            exceptionType: kind === 'fetch' ? 'HttpFetchError' : 'HttpXhrError',
            traceId,
            method,
            url: rawUrl,
            statusCode: status,
            durationMs
          })
        );
      }
    };

    // Wrap fetch: propagate W3C traceparent, record breadcrumbs & capture 5xx/network errors
    if (typeof window.fetch === 'function') {
      const origFetch = window.fetch;
      const boundFetch = origFetch.bind(window);
      const wrappedFetch: typeof window.fetch = async (input: RequestInfo | URL, init?: RequestInit): Promise<Response> => {
        const rawUrl = typeof input === 'string' ? input : input instanceof URL ? input.toString() : input.url;
        const resolvedUrl = this.resolveAbsoluteUrl(rawUrl);
        if (resolvedUrl.startsWith(resolvedIngestUrl)) {
          return boundFetch(input, init);
        }

        const method = (init?.method ?? (input instanceof Request ? input.method : 'GET')).toUpperCase();
        const existingHeader =
          readHeaderCaseInsensitive(init?.headers, 'traceparent') ??
          (input instanceof Request ? input.headers.get('traceparent') ?? undefined : undefined);

        let traceId = parseTraceId(existingHeader);
        let nextInit = init;

        if (!existingHeader && this.shouldPropagateTrace(resolvedUrl) && typeof Headers !== 'undefined') {
          const ctx = createTraceContext();
          traceId = ctx.traceId;
          const headers = new Headers(
            init?.headers ?? (input instanceof Request ? input.headers : undefined)
          );
          headers.set('traceparent', ctx.traceparent);
          nextInit = { ...(init ?? {}), headers };
        }

        const started = performance.now();
        try {
          const resp = await boundFetch(input, nextInit);
          const durationMs = Math.round(performance.now() - started);
          recordHttpResponse('fetch', method, rawUrl, resp.status, durationMs, traceId);
          return resp;
        } catch (err) {
          // Ignore intentional request cancellations (AbortController / AbortSignal.timeout on init or Request)
          const aborted =
            Boolean(init?.signal?.aborted) ||
            (typeof Request !== 'undefined' && input instanceof Request && Boolean(input.signal?.aborted)) ||
            (err as { name?: string } | null)?.name === 'AbortError';
          if (aborted) {
            throw err;
          }
          const durationMs = Math.round(performance.now() - started);
          this.addBreadcrumb(
            'fetch',
            `${method} ${rawUrl} -> NetworkError (${durationMs}ms)`,
            'error',
            traceId ? { traceId } : undefined
          );
          this.captureException(err, {
            traceId,
            method,
            url: rawUrl,
            durationMs,
            properties: { method, url: rawUrl, durationMs }
          });
          throw err;
        }
      };
      window.fetch = wrappedFetch;
      this.cleanups.push(() => {
        if (window.fetch === wrappedFetch) window.fetch = origFetch;
      });
    }

    // Wrap XMLHttpRequest (Axios, legacy clients): propagate W3C traceparent, record breadcrumbs & capture 5xx/network errors
    if (typeof XMLHttpRequest !== 'undefined' && XMLHttpRequest.prototype) {
      const xhrMetaMap = new WeakMap<XMLHttpRequest, XhrMeta>();
      const origOpen = XMLHttpRequest.prototype.open;
      const origSetRequestHeader = XMLHttpRequest.prototype.setRequestHeader;
      const origSend = XMLHttpRequest.prototype.send;
      const self = this;

      const wrappedOpen = function (
        this: XMLHttpRequest,
        method: string,
        url: string | URL,
        asyncFlag?: boolean,
        username?: string | null,
        password?: string | null
      ) {
        const rawUrl = typeof url === 'string' ? url : url.toString();
        xhrMetaMap.set(this, {
          method: (method || 'GET').toUpperCase(),
          rawUrl,
          resolvedUrl: self.resolveAbsoluteUrl(rawUrl),
          hasTraceparent: false,
          startedAt: 0,
          aborted: false,
          finished: false
        });
        if (arguments.length <= 2) {
          return origOpen.call(this, method, url, true);
        }
        return origOpen.call(this, method, url, asyncFlag ?? true, username ?? null, password ?? null);
      };

      const wrappedSetRequestHeader = function (this: XMLHttpRequest, name: string, value: string) {
        const meta = xhrMetaMap.get(this);
        if (meta && name.toLowerCase() === 'traceparent') {
          meta.hasTraceparent = true;
          meta.traceId = parseTraceId(value);
        }
        return origSetRequestHeader.call(this, name, value);
      };

      const wrappedSend = function (this: XMLHttpRequest, body?: Document | XMLHttpRequestBodyInit | null) {
        const meta = xhrMetaMap.get(this);
        if (meta && !meta.resolvedUrl.startsWith(resolvedIngestUrl)) {
          meta.startedAt = performance.now();
          meta.aborted = false;
          meta.finished = false;

          if (!meta.hasTraceparent && self.shouldPropagateTrace(meta.resolvedUrl)) {
            const ctx = createTraceContext();
            try {
              origSetRequestHeader.call(this, 'traceparent', ctx.traceparent);
              meta.traceId = ctx.traceId;
              meta.hasTraceparent = true;
            } catch {
              // Ignore if XHR state does not permit setting headers
            }
          }

          const detach = () => {
            this.removeEventListener('abort', onAbort);
            this.removeEventListener('load', onLoad);
            this.removeEventListener('error', onErr);
            this.removeEventListener('timeout', onTimeout);
          };

          const onAbort = () => {
            meta.aborted = true;
            meta.finished = true;
            detach();
          };

          const finish = (outcome: 'load' | 'error' | 'timeout') => {
            if (meta.finished) return;
            meta.finished = true;
            detach();

            if (meta.aborted) return;

            const durationMs = Math.round(performance.now() - meta.startedAt);
            const cleanUrl = meta.rawUrl.split(/[?#]/)[0];

            if (outcome === 'load') {
              recordHttpResponse('xhr', meta.method, meta.rawUrl, this.status, durationMs, meta.traceId);
            } else {
              const errLabel = outcome === 'timeout' ? 'TimeoutError' : 'NetworkError';
              self.addBreadcrumb(
                'xhr',
                `${meta.method} ${meta.rawUrl} -> ${errLabel} (${durationMs}ms)`,
                'error',
                meta.traceId ? { traceId: meta.traceId } : undefined
              );
              const err = new Error(`XHR ${errLabel} on ${meta.method} ${cleanUrl}`);
              err.name = outcome === 'timeout' ? 'XhrTimeoutError' : 'XhrNetworkError';
              self.captureException(err, {
                traceId: meta.traceId,
                method: meta.method,
                url: meta.rawUrl,
                durationMs,
                properties: { method: meta.method, url: meta.rawUrl, durationMs, outcome }
              });
            }
          };

          const onLoad = () => finish('load');
          const onErr = () => finish('error');
          const onTimeout = () => finish('timeout');

          this.addEventListener('abort', onAbort);
          this.addEventListener('load', onLoad);
          this.addEventListener('error', onErr);
          this.addEventListener('timeout', onTimeout);
        }

        return origSend.call(this, body);
      };

      XMLHttpRequest.prototype.open = wrappedOpen as typeof XMLHttpRequest.prototype.open;
      XMLHttpRequest.prototype.setRequestHeader = wrappedSetRequestHeader;
      XMLHttpRequest.prototype.send = wrappedSend;

      this.cleanups.push(() => {
        if (XMLHttpRequest.prototype.open === wrappedOpen) XMLHttpRequest.prototype.open = origOpen;
        if (XMLHttpRequest.prototype.setRequestHeader === wrappedSetRequestHeader) XMLHttpRequest.prototype.setRequestHeader = origSetRequestHeader;
        if (XMLHttpRequest.prototype.send === wrappedSend) XMLHttpRequest.prototype.send = origSend;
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
 * Reports an error caught by a React ErrorBoundary or React 19 root error hook.
 */
export function captureReactError(
  error: unknown,
  errorInfo?: ReactErrorInfo,
  client?: SunLogBrowser | null
): void {
  const target = client ?? defaultClient;
  if (!target) return;
  const componentStack = errorInfo?.componentStack?.trim();
  const topComponent = componentStack?.match(/at\s+([A-Za-z0-9_$]+)/)?.[1];
  target.captureException(error, {
    component: topComponent ?? 'ReactComponent',
    info: componentStack ? componentStack.slice(0, 2000) : undefined,
    tags: { framework: 'react' },
    properties: componentStack ? { componentStack } : undefined
  });
}

/**
 * Creates a reusable React error handler compatible with:
 * - React 19 `createRoot(el, { onUncaughtError: createReactErrorHandler(), onCaughtError: createReactErrorHandler() })`
 * - Class ErrorBoundary `componentDidCatch(error, errorInfo)`
 */
export function createReactErrorHandler(client?: SunLogBrowser | null): (error: unknown, errorInfo?: ReactErrorInfo) => void {
  return (error: unknown, errorInfo?: ReactErrorInfo) => {
    captureReactError(error, errorInfo, client);
  };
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
      onUnmount?: (cleanup: () => void) => void;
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

    if (typeof app.onUnmount === 'function') {
      app.onUnmount(() => client.destroy());
    }
  }
};
