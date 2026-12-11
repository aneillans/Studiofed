/** A request the server refused, or an OAuth error. */
export class StudiofedError extends Error {
  /** HTTP status; 0 when the server couldn't be reached. */
  readonly status: number;
  /** The server's error code where it gives one, such as invalid_grant or insufficient_scope. */
  readonly code: string | undefined;
  /** The response body, parsed as JSON when it was. */
  readonly body: unknown;

  constructor(message: string, status: number, code?: string, body?: unknown) {
    super(message);
    this.name = 'StudiofedError';
    this.status = status;
    this.code = code;
    this.body = body;
  }
}

export async function errorFrom(response: Response): Promise<StudiofedError> {
  const text = await response.text().catch(() => '');
  let body: unknown = text;
  try {
    body = text ? JSON.parse(text) : undefined;
  } catch {
    // Not JSON: keep the text.
  }

  const fields = typeof body === 'object' && body !== null ? (body as Record<string, unknown>) : {};
  const code = typeof fields.error === 'string' && /^[a-z_]+$/.test(fields.error) ? fields.error : undefined;
  const message =
    (typeof fields.error_description === 'string' && fields.error_description) ||
    (typeof fields.error === 'string' && fields.error) ||
    (typeof fields.detail === 'string' && fields.detail) ||
    (typeof fields.title === 'string' && fields.title) ||
    `Request failed (${response.status} ${response.statusText})`;
  return new StudiofedError(message, response.status, code, body);
}
