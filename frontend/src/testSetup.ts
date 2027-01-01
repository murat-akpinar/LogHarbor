// The first render in a file is the slow one, and on a busy machine it outlasts the one second
// findBy* and waitFor allow by default. Kept under testTimeout in vite.config.ts, so a wait that
// really fails still says which element was missing. Files without a DOM skip the import.
if (typeof document !== 'undefined') {
  const { configure } = await import('@testing-library/dom')
  configure({ asyncUtilTimeout: 10_000 })
}

export {}
