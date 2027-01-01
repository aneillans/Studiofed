import { getAuthBase } from '../contexts/AuthContext';

// A request that failed. message can be shown as it is. status is the answer's, or 0 when there was none; code is the
// server's word for the problem, if it gave one; retryAfter is the seconds to wait, if it said; payload is its JSON.
export class ApiError extends Error {
  constructor(message, { status = 0, code, retryAfter = null, payload = null } = {}) {
    super(message);
    this.name = 'ApiError';
    this.status = status;
    this.code = code;
    this.retryAfter = retryAfter;
    this.payload = payload;
  }
}

const UNREACHABLE = 'Couldn’t reach the server. Check your connection and try again.';
const UNREADABLE = 'The server’s answer couldn’t be read. Try again in a moment.';

const STATUS_MESSAGES = {
  401: 'You need to sign in again to do that.',
  403: 'You’re not allowed to do that.',
  404: 'That couldn’t be found.',
  410: 'That isn’t here any more.',
  413: 'That’s too large to send.',
  429: 'Too many requests. Wait a minute, then try again.',
};

// Seconds, from a Retry-After header's number or date.
function secondsToWait(header) {
  if (!header) return null;
  const seconds = /^\d+$/.test(header.trim()) ? Number(header) : Math.ceil((Date.parse(header) - Date.now()) / 1000);
  return Number.isFinite(seconds) && seconds > 0 ? seconds : null;
}

function waitText(seconds) {
  if (seconds < 60) return `${seconds} ${seconds === 1 ? 'second' : 'seconds'}`;
  const minutes = Math.ceil(seconds / 60);
  return `${minutes} ${minutes === 1 ? 'minute' : 'minutes'}`;
}

const firstText = values => values.find(text => typeof text === 'string' && text.trim());

// What the server said, in whichever of its shapes: its own errors, problem details, or OAuth's.
const serverMessage = payload => firstText([payload?.error_description, payload?.error, payload?.message, payload?.detail]);

function failure(status, payload, headers) {
  const retryAfter = secondsToWait(headers.get('Retry-After'));
  // The general limit's own words don't say how long; a limit on something in particular explains itself.
  const limited = status === 429 && retryAfter && (!serverMessage(payload) || payload.code === 'rate_limited');
  const message = limited
    ? `Too many requests. Try again in ${waitText(retryAfter)}.`
    : serverMessage(payload)
      ?? STATUS_MESSAGES[status]
      ?? (status >= 500 ? 'The server had a problem. Try again in a moment.' : null)
      // Only now, as it's often just the status in words ("Not Found").
      ?? firstText([payload?.title])
      ?? `Request failed (${status}).`;
  return new ApiError(message, {
    status,
    code: payload?.code ?? (payload?.error_description ? payload.error : undefined),
    retryAfter,
    payload,
  });
}

// Sends a request to the API and resolves to { data, status, headers }: data is the JSON, or null for an empty answer.
// path is under /api. body is sent as JSON, or as it is when it's a form (FormData). Anything else that comes back is
// thrown as an ApiError, apart from the caller's own abort, which is thrown as it is.
export async function send(path, { method = 'GET', token, body, headers, signal } = {}) {
  const form = body instanceof FormData;
  let res;
  let text;
  try {
    res = await fetch(`${getAuthBase()}${path}`, {
      method,
      headers: {
        ...(token ? { Authorization: `Bearer ${token}` } : {}),
        ...(body !== undefined && !form ? { 'Content-Type': 'application/json' } : {}),
        ...headers,
      },
      body: body === undefined || form ? body : JSON.stringify(body),
      signal,
    });
    text = await res.text();
  } catch (err) {
    if (err?.name === 'AbortError') throw err;
    throw new ApiError(UNREACHABLE);
  }

  let data = null;
  let readable = true;
  if (text) {
    try {
      data = JSON.parse(text);
    } catch {
      // A proxy's error page, say: it's never shown.
      readable = false;
    }
  }
  if (!res.ok) throw failure(res.status, data, res.headers);
  if (!readable) throw new ApiError(UNREADABLE, { status: res.status });
  return { data, status: res.status, headers: res.headers };
}

// The same, for the JSON alone.
export const request = async (path, options) => (await send(path, options)).data;
