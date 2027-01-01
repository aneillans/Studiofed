import { createRequire } from 'node:module';

// The packages are the web app's, which is in another folder.
const load = createRequire(new URL('../../../src/Studiofed.Spa/package.json', import.meta.url));
const { test: base, expect } = load('@playwright/test');
const { AxeBuilder } = load('@axe-core/playwright');

export { expect };

export const USER = { id: 'u1', username: 'ada', displayName: 'Ada', role: 'Admin', isStaff: true, isAdmin: true };

export const post = (id, more = {}) => ({
  id, username: 'ada', displayName: 'Ada', caption: `Low tide ${id}`, altText: 'Wet sand and a pier', tags: ['coast'], visibility: 'Public',
  createdUtc: '2026-12-01T10:00:00Z', width: 3, height: 2, mediaUrl: `/api/media/${id}/1`, likeCount: 2, ...more,
});

const IMAGE = '<svg xmlns="http://www.w3.org/2000/svg" width="300" height="200"><rect width="300" height="200" fill="steelblue"/></svg>';

export const json = (body, status = 200, headers = {}) => ({ status, headers, json: body });

// api.serve({ 'GET /feed': answer }) stands in for the server. Paths are from /api, without the query. An answer is what
// route.fulfill takes, or a function of the request that gives one, or a promise of one; 'down' is no answer at all.
// Later calls add to or replace earlier ones. What nothing covers is a 404. api.calls are the requests made.
export const test = base.extend({
  api: [async ({ page }, use) => {
    const routes = new Map();
    const api = {
      calls: [],
      serve(answers) { Object.entries(answers).forEach(([key, answer]) => routes.set(key, answer)); },
      // Saves a session before the page opens.
      async signIn(user = USER) {
        await page.addInitScript(() => window.localStorage.setItem('studiofed_token', 'token'));
        api.serve({ 'GET /auth/me': json(user) });
      },
    };
    await page.route(url => url.pathname.startsWith('/api/'), async route => {
      const request = route.request();
      const url = new URL(request.url());
      const path = url.pathname.slice('/api'.length);
      const key = `${request.method()} ${path}`;
      api.calls.push({ key, query: url.searchParams, headers: request.headers(), body: request.postData() });
      if (!routes.has(key) && path.startsWith('/media/')) return route.fulfill({ contentType: 'image/svg+xml', body: IMAGE });
      const found = routes.get(key) ?? json({}, 404);
      const answer = await (typeof found === 'function' ? found({ query: url.searchParams }) : found);
      return answer === 'down' ? route.abort() : route.fulfill(answer);
    });
    await use(api);
  }, { auto: true }],
});

// What axe finds wrong with the page as it is, in a form that reads well in a failed test.
export async function accessibilityProblems(page) {
  const { violations } = await new AxeBuilder({ page }).analyze();
  return violations.map(({ id, nodes }) => `${id}: ${nodes.map(node => `${node.target.join(' ')} (${[...node.any, ...node.all, ...node.none].map(check => check.message).join(' ')})`).join(', ')}`);
}
