import React from 'react'
import ReactDOM from 'react-dom/client'
import { BrowserRouter } from 'react-router-dom'
import { QueryClient, QueryClientProvider } from '@tanstack/react-query'
import { AuthProvider } from './contexts/AuthContext'
import { BackgroundActivityProvider } from './contexts/BackgroundActivityContext'
import { ThemeProvider } from './contexts/ThemeContext'
import { ThemeAccountSync } from './components/ThemeAccountSync'
import { FormatAccountSync } from './components/FormatAccountSync'
import App from './App'
import './index.css'

const queryClient = new QueryClient({
  defaultOptions: {
    queries: {
      staleTime: 60_000,
      retry: 1,
    },
  },
})

ReactDOM.createRoot(document.getElementById('root')!).render(
  <React.StrictMode>
    <ThemeProvider>
      <AuthProvider>
        {/* Needs both ThemeContext and AuthContext, which ThemeAccountSync itself can't
            reach directly since ThemeProvider sits above (outside) AuthProvider here. */}
        <ThemeAccountSync />
        <FormatAccountSync />
        <BackgroundActivityProvider>
          <QueryClientProvider client={queryClient}>
            <BrowserRouter>
              <App />
            </BrowserRouter>
          </QueryClientProvider>
        </BackgroundActivityProvider>
      </AuthProvider>
    </ThemeProvider>
  </React.StrictMode>,
)
