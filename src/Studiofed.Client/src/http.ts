import { errorFrom, StudiofedError } from './errors.js';

/** For one call: `signal` gives up on it, and `timeout` is how long to wait for the server, in milliseconds. */
export interface CallOptions {
  /** Rejects the call with the signal's reason once it's aborted. */
  signal?: AbortSignal;
  /** Milliseconds to wait for a whole answer; 0 for no limit. A minute unless given, or no limit for an upload. */
  timeout?: number;
}

export interface Transport extends CallOptions {
  /** A fetch to use instead of the global one. */
  fetch?: typeof fetch;
  /** Allows an http:// server other than localhost, for a test or home network. Tokens are then sent unencrypted. */
  allowInsecure?: boolean;
}

export interface Answer {
  response: Response;
  text: string;
}

export const TIMEOUT_MS = 60_000;

/** Sends a request and reads its answer, whatever the status. A failure to get one is a StudiofedError with status 0. */
export async function exchange(url: URL, init: RequestInit, { fetch: fetcher, signal, timeout = TIMEOUT_MS }: Transport): Promise<Answer> {
  signal?.throwIfAborted();
  const controller = new AbortController();
  const { promise: stopped, reject: stop } = withReject();
  const give = (reason: unknown) => {
    stop(reason);
    controller.abort(reason);
  };
  const cancel = () => give(signal!.reason);
  signal?.addEventListener('abort', cancel, { once: true });
  const timer = timeout > 0
    ? setTimeout(() => give(new StudiofedError(`${url.origin} didn't answer within ${timeout / 1000} seconds.`, 0, 'timeout')), timeout)
    : undefined;
  const answer = async (): Promise<Answer> => {
    const sending = { ...init, signal: controller.signal };
    // Called on its own, as a browser's fetch refuses to be a method of anything else.
    const response = await (fetcher ? fetcher(url, sending) : globalThis.fetch(url, sending));
    return { response, text: await response.text() };
  };
  try {
    // Raced, so a fetch that takes no notice of the signal can't hold the call.
    return await Promise.race([answer(), stopped]);
  } catch (error) {
    if (signal?.aborted || error instanceof StudiofedError) throw error;
    throw new StudiofedError(`Couldn't reach ${url.origin}.`, 0, undefined, undefined, { cause: error });
  } finally {
    clearTimeout(timer);
    signal?.removeEventListener('abort', cancel);
  }
}

/** The answer's JSON, or undefined when it's empty. Throws for an error status, or for anything but JSON. */
export function parse({ response, text }: Answer): unknown {
  if (!response.ok) throw errorFrom(response, text);
  if (!text) return undefined;
  try {
    return JSON.parse(text);
  } catch (cause) {
    throw new StudiofedError("The server didn't answer with JSON.", response.status, undefined, undefined, { cause });
  }
}

/** Waits for something other calls are waiting for too, which goes on without this one if its signal is aborted. */
export async function waitFor<T>(shared: Promise<T>, signal: AbortSignal | undefined): Promise<T> {
  if (!signal) return shared;
  // Handled here, whether or not this call is still waiting when it fails.
  shared.catch(() => {});
  signal.throwIfAborted();
  const { promise: stopped, reject } = withReject();
  const cancel = () => reject(signal.reason);
  signal.addEventListener('abort', cancel, { once: true });
  try {
    return await Promise.race([shared, stopped]);
  } finally {
    signal.removeEventListener('abort', cancel);
  }
}

function withReject(): { promise: Promise<never>; reject: (reason: unknown) => void } {
  let reject!: (reason: unknown) => void;
  const promise = new Promise<never>((_, no) => { reject = no; });
  // It may be rejected once nothing waits for it.
  promise.catch(() => {});
  return { promise, reject };
}
