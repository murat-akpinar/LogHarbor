import { defineConfig } from 'vitest/config'
import react from '@vitejs/plugin-react'
import tailwindcss from '@tailwindcss/vite'

export default defineConfig({
  plugins: [react(), tailwindcss()],
  test: {
    // Node 26 defines its own localStorage global, undefined without a backing file,
    // and vitest does not let jsdom's replace a global that already exists.
    execArgv: ['--no-experimental-webstorage'],
    setupFiles: ['./src/testSetup.ts'],
    // mounting the whole app took over the default 5 s while the backend tests had the CPU
    testTimeout: 30_000,
  },
  server: {
    proxy: {
      '/api': 'http://localhost:5000',
      '/hubs': {
        target: 'http://localhost:5000',
        ws: true,
      },
      '/healthz': 'http://localhost:5000',
    },
  },
})
