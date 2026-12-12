import { defineConfig } from 'vite';
import vue from '@vitejs/plugin-vue';
import tailwindcss from '@tailwindcss/vite';
import path from 'node:path';

export default defineConfig({
  plugins: [vue(), tailwindcss()],
  resolve: {
    alias: {
      '@': path.resolve(__dirname, 'src')
    }
  },
  server: {
    port: 5173,
    proxy: {
      '/api': 'http://127.0.0.1:5100',
      '/v1': 'http://127.0.0.1:5100',
      '/mcp': 'http://127.0.0.1:5100',
      '/health': 'http://127.0.0.1:5100'
    }
  },
  build: {
    outDir: path.resolve(__dirname, '../src/SunLog.Server/wwwroot'),
    emptyOutDir: true,
    sourcemap: false,
    chunkSizeWarningLimit: 1200
  }
});
