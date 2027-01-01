import { vi } from 'vitest';
import { act, render } from '@testing-library/react';
import { RouterProvider, createMemoryRouter } from 'react-router-dom';
import { AuthProvider } from '../../src/Studiofed.Spa/src/contexts/AuthContext';
import { BrandingProvider } from '../../src/Studiofed.Spa/src/contexts/BrandingContext';
import { ToastProvider } from '../../src/Studiofed.Spa/src/contexts/ToastContext';

export const USER = { id: 'u1', username: 'ada', displayName: 'Ada', role: 'User', isStaff: false };

export function json(body, status = 200, headers = {}) {
  return new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json', ...headers } });
}

export function text(body, status = 200, headers = {}) {
  return new Response(status === 204 ? null : body, { status, headers });
}

// Stands in for the server. Each route is [method and path, answer], tried in order: the path is matched from /api,
// with or without its query, or is a RegExp. An answer is a Response, a function of the request, or a promise of one.
// What no route covers is a 404. Returns the requests made.
export function serve(routes) {
  const calls = [];
  vi.stubGlobal('fetch', vi.fn((input, init = {}) => {
    const url = new URL(String(input), 'http://localhost');
    const path = url.pathname.replace(/^\/api/, '');
    const method = init.method || 'GET';
    const call = { method, path, query: url.searchParams, full: path + url.search, signal: init.signal, body: init.body };
    calls.push(call);
    const route = routes.find(([want]) => {
      if (want instanceof RegExp) return want.test(`${method} ${call.full}`);
      const [wantMethod, wantPath] = want.includes(' ') ? want.split(' ') : ['GET', want];
      return wantMethod === method && (wantPath === path || wantPath === call.full);
    });
    if (!route) return Promise.resolve(json({}, 404));
    return new Promise((resolve, reject) => {
      init.signal?.addEventListener('abort', () => reject(init.signal.reason));
      Promise.resolve(typeof route[1] === 'function' ? route[1](call) : route[1])
        .then(answer => resolve(answer.clone()), reject);
    });
  }));
  return calls;
}

// An answer the test sends when it likes.
export function held() {
  let resolve;
  let reject;
  const promise = new Promise((yes, no) => { resolve = yes; reject = no; });
  return {
    promise,
    send: answer => act(async () => { resolve(answer); await promise; }),
    fail: error => act(async () => { reject(error); await promise.catch(() => {}); }),
  };
}

export const offline = () => Promise.reject(new TypeError('Failed to fetch'));

// The router and providers a page needs. at is the address, or the history that leads to it. signedIn saves a token first; the test serves /auth/me.
export function renderPage(ui, { at = '/', signedIn = false } = {}) {
  if (signedIn) window.localStorage.setItem('studiofed_token', 'token');
  const element = (
    <AuthProvider>
      <BrandingProvider>
        <ToastProvider>{ui}</ToastProvider>
      </BrandingProvider>
    </AuthProvider>
  );
  return render(<RouterProvider router={createMemoryRouter([{ path: '*', element }], { initialEntries: [at].flat() })} />);
}
