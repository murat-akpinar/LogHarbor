import { defineConfig } from 'vitest/config'
import react from '@vitejs/plugin-react'
import tailwindcss from '@tailwindcss/vite'

export default defineConfig({
  plugins: [react(), tailwindcss()],
  test: {
    // Node 26 defines its own localStorage global, undefined without a backing file,
    // and vitest does not let jsdom's replace a global that already exists.
    execArgv: ['--no-experimental-webstorage'],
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
