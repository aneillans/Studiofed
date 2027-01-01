/** A request the server refused or couldn't be sent, or an OAuth error. */
export class StudiofedError extends Error {
  /** HTTP status; 0 when there was no answer, and then `cause` is what went wrong. */
  readonly status: number;
  /** The server's error code where it gives one, such as invalid_grant or insufficient_scope. This library adds `timeout` and `token_storage_failed`. */
  readonly code: string | undefined;
  /** The response body, parsed as JSON when it was. */
  readonly body: unknown;
  /** Seconds to wait before trying again, when the server says (429, and some 503s). */
  readonly retryAfter: number | undefined;

  constructor(message: string, status: number, code?: string, body?: unknown, options: { cause?: unknown; retryAfter?: number | undefined } = {}) {
    super(message, 'cause' in options ? { cause: options.cause } : undefined);
    this.name = 'StudiofedError';
    this.status = status;
    this.code = code;
    this.body = body;
    this.retryAfter = options.retryAfter;
  }
}

export function errorFrom(response: Response, text: string): StudiofedError {
  let body: unknown = text;
  try {
    body = text ? JSON.parse(text) : undefined;
  } catch {
    // Not JSON: keep the text.
  }

  const fields = typeof body === 'object' && body !== null ? (body as Record<string, unknown>) : {};
  // `error` holds either a code (OAuth's) or a sentence.
  const code = [fields.code, fields.error].find((x): x is string => typeof x === 'string' && /^[a-z_]+$/.test(x));
  const message =
    (typeof fields.error_description === 'string' && fields.error_description) ||
    (typeof fields.error === 'string' && fields.error) ||
    (typeof fields.detail === 'string' && fields.detail) ||
    (typeof fields.title === 'string' && fields.title) ||
    `Request failed (${response.status} ${response.statusText})`;
  return new StudiofedError(message, response.status, code, body, { retryAfter: retryAfter(response.headers.get('Retry-After')) });
}

// Seconds, or the date to wait for.
function retryAfter(value: string | null): number | undefined {
  if (!value) return undefined;
  if (/^\d+$/.test(value.trim())) return Number(value);
  const at = Date.parse(value);
  return Number.isNaN(at) ? undefined : Math.max(0, Math.ceil((at - Date.now()) / 1000));
}
