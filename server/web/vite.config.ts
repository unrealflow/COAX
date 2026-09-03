import { defineConfig } from 'vite';
import vue from '@vitejs/plugin-vue';

// dev 代理目标：默认 127.0.0.1:8765，可用 CHATACP_SERVER_PORT 覆盖（设计文档 §12.9）。
const serverPort = process.env.CHATACP_SERVER_PORT || '8765';
const target = `http://127.0.0.1:${serverPort}`;

export default defineConfig({
  plugins: [vue()],
  server: {
    port: 5174,
    strictPort: false,
    proxy: {
      '/api': { target, changeOrigin: true },
      '/tool': { target, changeOrigin: true },
      '/health': { target, changeOrigin: true },
      '/themes': { target, changeOrigin: true },
    },
  },
  build: {
    outDir: 'dist',
    emptyOutDir: true,
    target: 'es2022',
    sourcemap: false,
  },
});
