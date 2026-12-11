// Browser tracing (OpenTelemetry). The API says whether to trace (Telemetry:Browser), and spans are posted back to
// it at /api/telemetry/v1/traces, which passes them on to the collector. Every fetch becomes a span whose
// traceparent header continues the trace in the API, so a failing request shows from the click to the database.
// Errors (uncaught exceptions, unhandled rejections, React render errors) are always sent, whatever the sample ratio.
// This module stays small: the SDK (telemetrySdk.js) is only downloaded when tracing is on.

import { getAuthBase } from './contexts/AuthContext';

const CONFIG_KEY = 'studiofed.telemetry';
const MAX_PENDING = 20;

let sdk = null;
let loading = null;
let disabled = false;
const pending = [];

function readCachedConfig() {
  try {
    return JSON.parse(window.localStorage.getItem(CONFIG_KEY) ?? 'null');
  } catch {
    return null;
  }
}

function cacheConfig(config) {
  try {
    window.localStorage.setItem(CONFIG_KEY, JSON.stringify(config));
  } catch {
    // Private browsing or storage full: the next load fetches the config again.
  }
}

function withoutQuery(url) {
  try {
    const parsed = new URL(url, window.location.href);
    return `${parsed.origin}${parsed.pathname}`;
  } catch {
    return undefined;
  }
}

function start(config) {
  if (disabled || loading) return;
  loading = import('./telemetrySdk')
    .then(module => {
      if (disabled) return;
      module.start(config);
      sdk = module;
      for (const item of pending.splice(0)) sdk.record(item);
    })
    .catch(() => {
      // Telemetry never gets in the way of the app.
    });
}

function stop() {
  disabled = true;
  pending.length = 0;
  sdk?.stop();
  sdk = null;
}

/** Sends an error as its own span: kept until telemetry starts, dropped if the API says it's off. */
export function reportError(kind, error, attributes = {}) {
  if (disabled) return;
  const item = { kind, error, attributes, time: Date.now() };
  if (sdk) sdk.record(item);
  else if (pending.length < MAX_PENDING) pending.push(item);
}

/** React 19 root error hooks: errors that unmount the app, and those an error boundary caught. */
export const reactErrorHandlers = {
  onUncaughtError: (error, info) => reportError('react.uncaught', error, { 'react.component_stack': info?.componentStack ?? '' }),
  onCaughtError: (error, info) => reportError('react.caught', error, { 'react.component_stack': info?.componentStack ?? '' }),
  onRecoverableError: (error, info) => reportError('react.recoverable', error, { 'react.component_stack': info?.componentStack ?? '' })
};

/**
 * Starts browser telemetry. Call before the app renders. Uses the settings the API gave last time straight away,
 * then asks again: a change applies now if telemetry was off, and on the next load otherwise.
 */
export function initTelemetry() {
  window.addEventListener('error', event => {
    reportError('error', event.error ?? event.message, {
      'code.filepath': withoutQuery(event.filename ?? '') ?? '',
      'code.lineno': event.lineno ?? 0,
      'code.column': event.colno ?? 0
    });
  });
  window.addEventListener('unhandledrejection', event => reportError('unhandledrejection', event.reason));

  const cached = readCachedConfig();
  if (cached?.enabled) start(cached);

  fetch(`${getAuthBase()}/telemetry/browser`, { credentials: 'omit' })
    .then(response => (response.ok ? response.json() : null))
    .then(config => {
      if (!config) return;
      cacheConfig(config);
      if (config.enabled) start(config);
      else stop();
    })
    .catch(() => {
      // Telemetry never gets in the way of the app.
    });
}
