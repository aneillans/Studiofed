import React from 'react';
import { createRoot } from 'react-dom/client';
import { App } from './App';
import { initTelemetry, reactErrorHandlers } from './telemetry';
import './styles/app.css';

// Before the app renders, so its first requests are traced.
initTelemetry();

createRoot(document.getElementById('root'), reactErrorHandlers).render(
  <React.StrictMode>
    <App />
  </React.StrictMode>
);
