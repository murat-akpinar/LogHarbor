import { useEffect, useState } from 'react'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { BrowserRouter, Navigate, Route, Routes, useLocation } from 'react-router-dom'
import { onSessionEnded, shouldRetry } from './api/client'
import { LoginGate } from './components/LoginGate'
import { NavBar } from './components/NavBar'
import { AUTH_KEY } from './hooks/useAuth'
import { TimeRangeProvider } from './hooks/TimeRangeProvider'
import { EventsPage } from './pages/EventsPage'
import { PerformancePage } from './pages/PerformancePage'
import { ErrorsPage } from './pages/ErrorsPage'
import { DashboardPage } from './pages/DashboardPage'
import { ServicesPage } from './pages/ServicesPage'
import { UsersPage } from './pages/UsersPage'
import { AlertsPage } from './pages/AlertsPage'
import { SettingsPage } from './pages/SettingsPage'
import { SendLogsPage } from './pages/SendLogsPage'
import { NotFoundPage } from './pages/NotFoundPage'
import { LanguageProvider } from './i18n'

// The rolling window moves in 10s steps (TimeRangeProvider's REFRESH_MS) and the window is part of
// every query key, so live data still arrives on its own. Without a staleTime to match, React
// Query's default of 0 refetched all twelve dashboard queries on every visit to a page the
// reader had been on seconds earlier — work the answer to which had not changed yet.
function makeQueryClient() {
  return new QueryClient({
    defaultOptions: {
      // "always": a browser without internet still reaches a server on the local network. That mode
      // turns refetchOnReconnect off, and an error should still go by itself when the network is back
      queries: { staleTime: 10_000, retry: shouldRetry, networkMode: 'always', refetchOnReconnect: true },
      mutations: { networkMode: 'always' },
    },
  })
}

/** An address the menu no longer has. Its query travels along: a kept link may carry a filter. */
function MovedTo({ path, tab }: { path: string; tab?: string }) {
  const params = new URLSearchParams(useLocation().search)
  if (tab) params.set('tab', tab)
  return <Navigate to={{ pathname: path, search: params.toString() }} replace />
}

function App() {
  // one cache per mounted app rather than one per module: in the browser that is the same single
  // client, since App is mounted once, but it stops a suite that mounts App repeatedly from
  // inheriting the previous test's answers now that those answers are allowed to be reused
  const [queryClient] = useState(makeQueryClient)

  // Only the login gate asks who is signed in, and it asks once. A session that ends while a page
  // is open would otherwise show as an error in every panel, with no way to sign in again.
  useEffect(() => {
    onSessionEnded(() => {
      // every panel of a page fails at the same moment; one question answers them all
      void queryClient.invalidateQueries({ queryKey: AUTH_KEY }, { cancelRefetch: false })
    })
  }, [queryClient])

  return (
    <QueryClientProvider client={queryClient}>
      <LanguageProvider>
        <BrowserRouter>
          <LoginGate>
            {/* inside the gate on purpose: signing in mounts a fresh window rather than
                resuming whatever the last session was looking at */}
            <TimeRangeProvider>
            <div className="flex h-screen flex-col text-fg">
              <NavBar />
              <main className="min-h-0 flex-1">
                <Routes>
                  <Route path="/" element={<DashboardPage />} />
                  <Route path="/dashboard" element={<DashboardPage />} />
                  <Route path="/events" element={<EventsPage />} />
                  <Route path="/errors" element={<ErrorsPage />} />
                  <Route path="/performance" element={<PerformancePage />} />
                  <Route path="/services" element={<ServicesPage />} />
                  <Route path="/users" element={<UsersPage />} />
                  <Route path="/alerts" element={<AlertsPage />} />
                  <Route path="/settings" element={<SettingsPage />} />
                  <Route path="/send" element={<SendLogsPage />} />
                  <Route path="/exceptions" element={<MovedTo path="/errors" />} />
                  <Route path="/analysis" element={<MovedTo path="/errors" />} />
                  <Route path="/requests" element={<MovedTo path="/performance" />} />
                  <Route path="/queries" element={<MovedTo path="/performance" tab="queries" />} />
                  <Route path="/signals" element={<MovedTo path="/alerts" tab="signals" />} />
                  <Route path="*" element={<NotFoundPage />} />
                </Routes>
              </main>
            </div>
            </TimeRangeProvider>
          </LoginGate>
        </BrowserRouter>
      </LanguageProvider>
    </QueryClientProvider>
  )
}

export default App
