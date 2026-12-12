# @sunlog/browser

Zero-dependency browser & Vue 3 observability SDK for [SunLog](https://github.com/wangsunlight/SunLog).

## Features
- Automatic capture of `window.onerror`, `unhandledrejection`, Vue 3 component errors, and HTTP 5xx/network failures.
- User click, SPA route navigation, and `fetch` breadcrumbs.
- CORS-safe `navigator.sendBeacon` unload flushing + bounded `keepalive` batching.
- Clean lifecycle teardown via `client.destroy()` (restores listeners, `window.fetch`, and `history.pushState`).

## Quick Start

```ts
import { createApp } from 'vue';
import { SunLogVuePlugin } from '@sunlog/browser';
import App from './App.vue';

const app = createApp(App);
app.use(SunLogVuePlugin, {
  serverUrl: 'http://localhost:5100',
  apiKey: 'sl_demo_default_key_sunlog',
  serviceName: 'mall-web-vue',
  release: '1.0.0'
});
app.mount('#app');
```
