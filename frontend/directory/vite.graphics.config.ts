// Copyright (c) 2026 LMS Developer. See LICENSE.md.
import { defineConfig } from 'vite'

export default defineConfig({
  build: {
    outDir: '../../src/LinuxMadeSane.Web/wwwroot/lib/novnc',
    emptyOutDir: false,
    lib: { entry: 'graphics.ts', formats: ['es'], fileName: () => 'viewer.js' },
    rolldownOptions: { output: { minify: true } }
  }
})
