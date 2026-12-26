// Ends sessions on the server. Signing out forgets the token here at once, so if the server can't be reached the session
// is ended later: otherwise it would stay valid, for whoever copied the token, until it expired. What's kept for that is
// the token's SHA-256, which the server takes to end a session and for nothing else.

const ENDING_KEY = 'studiofed_sessions_ending';
// The longest a session can last (Auth:SessionDays is at most 30), after which there's nothing left to end.
const KEEP_MS = 30 * 24 * 60 * 60 * 1000;

function read() {
  try {
    const list = JSON.parse(localStorage.getItem(ENDING_KEY));
    return Array.isArray(list) ? list.filter(x => typeof x?.session === 'string' && Date.now() - x.since < KEEP_MS) : [];
  } catch {
    return [];
  }
}

function write(list) {
  try {
    if (list.length > 0) localStorage.setItem(ENDING_KEY, JSON.stringify(list));
    else localStorage.removeItem(ENDING_KEY);
  } catch {
    // Storage is blocked or full: the request still goes out, but can't be repeated later.
  }
}

// Read again each time: another tab, or another sign-out, may have changed the list meanwhile.
const forget = session => write(read().filter(x => x.session !== session));

// Null where the browser can't hash: pages over plain http, other than on localhost.
async function sha256(text) {
  if (!globalThis.crypto?.subtle) return null;
  const hash = await crypto.subtle.digest('SHA-256', new TextEncoder().encode(text));
  return Array.from(new Uint8Array(hash), b => b.toString(16).padStart(2, '0')).join('');
}

// Whether the server answered. keepalive: it goes on if the tab is closed.
const post = (url, init) => fetch(url, { method: 'POST', keepalive: true, ...init }).then(res => res.ok, () => false);

export async function endSession(authBase, token) {
  const ended = post(`${authBase}/auth/logout`, { headers: { Authorization: `Bearer ${token}` } });
  const session = await sha256(token).catch(() => null);
  if (!session) return;
  write([...read().filter(x => x.session !== session), { session, since: Date.now() }]);
  if (await ended) forget(session);
}

// Tries again for sessions that couldn't be ended when their owner signed out.
export async function endLeftoverSessions(authBase) {
  await Promise.all(read().map(async ({ session }) => {
    const ended = await post(`${authBase}/auth/end-session`, {
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ session }),
    });
    if (ended) forget(session);
  }));
}
