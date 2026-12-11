import { context, propagation, SpanStatusCode, trace } from '@opentelemetry/api';
import { CompositePropagator, W3CBaggagePropagator, W3CTraceContextPropagator } from '@opentelemetry/core';
import { OTLPTraceExporter } from '@opentelemetry/exporter-trace-otlp-http';
import { registerInstrumentations } from '@opentelemetry/instrumentation';
import { FetchInstrumentation } from '@opentelemetry/instrumentation-fetch';
import { resourceFromAttributes } from '@opentelemetry/resources';
import {
  BatchSpanProcessor,
  ParentBasedSampler,
  SamplingDecision,
  StackContextManager,
  TraceIdRatioBasedSampler,
  TracerProvider
} from '@opentelemetry/sdk-trace';
import { ATTR_SERVICE_NAME } from '@opentelemetry/semantic-conventions';
import { getAuthBase } from './contexts/AuthContext';

// The OpenTelemetry SDK, loaded (as its own chunk) only when the API says to trace. See telemetry.js.

const ERROR_ATTRIBUTE = 'studiofed.browser.error';
let provider = null;
let unregister = null;

function telemetryUrl() {
  return `${getAuthBase()}/telemetry/v1/traces`;
}

// Page activity is sampled at the configured ratio; error spans are always kept.
function samplerFor(ratio) {
  const activity = new ParentBasedSampler({ root: new TraceIdRatioBasedSampler(ratio) });
  return {
    shouldSample(ctx, traceId, name, kind, attributes, links) {
      if (attributes?.[ERROR_ATTRIBUTE]) return { decision: SamplingDecision.RECORD_AND_SAMPLED };
      return activity.shouldSample(ctx, traceId, name, kind, attributes, links);
    },
    toString: () => `StudiofedSampler{${ratio}}`
  };
}

// Recorded URLs keep their origin and path: query strings can carry tokens (password resets, confirmations).
function withoutQuery(url) {
  try {
    const parsed = new URL(url, window.location.href);
    return `${parsed.origin}${parsed.pathname}`;
  } catch {
    return undefined;
  }
}

// Applied as each span starts, while its attributes can still change.
const stripQueries = {
  onStart(span) {
    for (const key of ['url.full', 'http.url']) {
      const value = span.attributes?.[key];
      if (typeof value === 'string') span.setAttribute(key, withoutQuery(value) ?? '');
    }
  },
  onEnd() {},
  forceFlush: () => Promise.resolve(),
  shutdown: () => Promise.resolve()
};

function crossOriginApi() {
  try {
    const api = new URL(getAuthBase(), window.location.href);
    if (api.origin === window.location.origin) return [];
    return [new RegExp(`^${api.origin.replace(/[.*+?^${}()|[\]\\]/g, '\\$&')}/`)];
  } catch {
    return [];
  }
}

export function start(config) {
  if (provider) return;
  const ratio = Math.min(Math.max(Number(config.sampleRatio ?? 1), 0), 1);
  provider = new TracerProvider({
    resource: resourceFromAttributes({ [ATTR_SERVICE_NAME]: config.serviceName || 'studiofed-spa' }),
    sampler: samplerFor(ratio),
    spanProcessors: [stripQueries, new BatchSpanProcessor({ exporter: new OTLPTraceExporter({ url: telemetryUrl() }) })]
  });
  trace.setGlobalTracerProvider(provider);
  context.setGlobalContextManager(new StackContextManager().enable());
  propagation.setGlobalPropagator(
    new CompositePropagator({ propagators: [new W3CTraceContextPropagator(), new W3CBaggagePropagator()] })
  );
  unregister = registerInstrumentations({
    instrumentations: [
      new FetchInstrumentation({
        // Don't trace the telemetry posts themselves.
        ignoreUrls: [/\/telemetry\/v1\/traces/],
        // A same-origin API gets traceparent anyway; a separate API origin (local Vite dev) needs it listed.
        propagateTraceHeaderCorsUrls: crossOriginApi(),
        // Responses of 400 and over are marked as errors by the instrumentation; this covers network failures.
        applyCustomAttributesOnSpan(span, request, result) {
          if (result instanceof Error || result?.message) span.setStatus({ code: SpanStatusCode.ERROR, message: result.message });
        }
      })
    ]
  });
}

export function stop() {
  unregister?.();
  provider?.shutdown().catch(() => {});
  provider = null;
}

function describe(error) {
  if (error instanceof Error) return error;
  if (typeof error === 'string') return new Error(error);
  try {
    return new Error(JSON.stringify(error));
  } catch {
    return new Error(String(error));
  }
}

export function record({ kind, error, attributes, time }) {
  const exception = describe(error);
  const span = trace.getTracer('studiofed-spa').startSpan(`browser ${kind}`, {
    startTime: time,
    attributes: {
      [ERROR_ATTRIBUTE]: kind,
      'error.type': exception.name || 'Error',
      'url.path': window.location.pathname,
      ...attributes
    }
  });
  span.recordException(exception, time);
  span.setStatus({ code: SpanStatusCode.ERROR, message: exception.message });
  span.end(time);
}

