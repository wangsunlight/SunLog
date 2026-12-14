# @sunlog/browser

Zero-dependency browser, Vue 3 & React observability SDK for [SunLog](https://github.com/wangsunlight/SunLog).

## Features
- Automatic capture of `window.onerror`, `unhandledrejection`, Vue 3 & React component errors, and HTTP 5xx / network failures on both `fetch` and `XMLHttpRequest` (Axios compatible).
- Automatic W3C `traceparent` header propagation (same-origin by default, configurable via `tracePropagationTargets`) for zero-config frontend-to-backend trace correlation.
- Noise control via `ignoreErrors`, `sampleRate`, `beforeSend`, and optional `captureResourceErrors`.
- User click, SPA route navigation, `fetch`, and `xhr` breadcrumbs.
- CORS-safe `navigator.sendBeacon` unload flushing + bounded `keepalive` batching.
- Clean lifecycle teardown via `client.destroy()` (restores listeners, `window.fetch`, `XMLHttpRequest`, and `history.pushState`).

## Vue 3 Quick Start

```ts
import { createApp } from 'vue';
import { SunLogVuePlugin } from '@sunlog/browser';
import App from './App.vue';

const app = createApp(App);
app.use(SunLogVuePlugin, {
  serverUrl: 'http://localhost:5100',
  apiKey: 'sl_demo_default_key_sunlog',
  serviceName: 'mall-web-vue',
  release: '1.1.0',
  tracePropagationTargets: [/^https:\/\/api\.example\.com/, '/api'],
  ignoreErrors: [/ChunkLoadError/i],
  beforeSend(event) {
    return event;
  }
});
app.mount('#app');
```

## React Quick Start

```tsx
import { createRoot } from 'react-dom/client';
import { initSunLog, createReactErrorHandler } from '@sunlog/browser';
import App from './App';

initSunLog({
  serverUrl: 'http://localhost:5100',
  apiKey: 'sl_demo_default_key_sunlog',
  serviceName: 'mall-web-react',
  release: '1.1.0'
});

const onError = createReactErrorHandler();
createRoot(document.getElementById('root')!, {
  onUncaughtError: onError,
  onCaughtError: onError
}).render(<App />);
```
