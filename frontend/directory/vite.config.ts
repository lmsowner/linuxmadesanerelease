import vue from '@vitejs/plugin-vue'
import { defineConfig } from 'vite'
export default defineConfig({
  plugins: [vue({ customElement: true })],
  define: { "process.env.NODE_ENV": JSON.stringify("production") },
  build: {
    outDir: '../../src/LinuxMadeSane.Web/wwwroot/scripts/directory',
    emptyOutDir: false,
    lib: { entry: 'index.ts', formats: ['es'], fileName: () => 'selector.js' },
    rolldownOptions: { output: { minify: true } }
  }
})
