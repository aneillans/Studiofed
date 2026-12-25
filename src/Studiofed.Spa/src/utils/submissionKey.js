// An Idempotency-Key for a new post, sent with every try at publishing it, so the server can tell a repeat from another
// post. crypto.randomUUID is only there over HTTPS or on localhost; getRandomValues is everywhere.
export function newSubmissionKey() {
  if (crypto.randomUUID) return crypto.randomUUID();
  return Array.from(crypto.getRandomValues(new Uint8Array(16)), byte => byte.toString(16).padStart(2, '0')).join('');
}
