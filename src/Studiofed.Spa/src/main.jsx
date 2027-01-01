import React from 'react';
import { createRoot } from 'react-dom/client';
import { App } from './App';
import { ErrorBoundary } from './components/ErrorBoundary';
import { initTelemetry, reactErrorHandlers } from './telemetry';
import { initialSiteName } from './contexts/BrandingContext';
import { siteTitle } from './hooks/useDocumentTitle';
import '@fontsource/instrument-serif/400.css';
import '@fontsource/instrument-serif/400-italic.css';
import './styles/app.css';

// Before the app renders, so its first requests are traced.
initTelemetry();

// The server titles each page for link previews (a post's author, say). Pages set their own as they load.
document.title = siteTitle(initialSiteName());

createRoot(document.getElementById('root'), reactErrorHandlers).render(
  <React.StrictMode>
    <ErrorBoundary>
      <App />
    </ErrorBoundary>
  </React.StrictMode>
);
