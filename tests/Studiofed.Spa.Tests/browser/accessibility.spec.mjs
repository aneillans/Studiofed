import { accessibilityProblems, expect, json, post, test } from './fixtures.mjs';

const posts = [
  post('p1', { mediaCount: 2 }), post('p2', { sensitive: true }), post('p3', { visibility: 'FollowersOnly' }),
  post('p4', { username: 'ben', boostedBy: { username: 'ada', handle: 'ada' } }),
];
const SIGNED_IN = { signedIn: true };

// The address, something that's there once it has loaded, and whether it's for someone signed in.
for (const [path, shown, { signedIn = false } = {}] of [
  ['/', 'main'],
  ['/auth', '#root form'],
  ['/auth?mode=register', '#root form'],
  ['/explore', 'a[href="/photo/p1"]'],
  ['/photo/p1', 'main img'],
  ['/@ada', 'a[href="/photo/p1"]'],
  ['/rules', 'text=Be kind.'],
  ['/privacy-policy', 'text=We keep little.'],
  ['/feed', 'text=Low tide p1', SIGNED_IN],
  ['/upload', '.dropzone', SIGNED_IN],
  ['/profile', 'h1', SIGNED_IN],
  ['/profile?tab=settings', 'form', SIGNED_IN],
  ['/admin', 'h2', SIGNED_IN],
]) {
  test(`axe finds nothing wrong with ${path}${signedIn ? ', signed in' : ''}`, async ({ page, api }) => {
    api.serve({
      'GET /images': json(posts),
      'GET /feed': json(posts),
      'GET /images/p1': json(posts[0]),
      'GET /users/ada': json({ username: 'ada', displayName: 'Ada', summary: 'Photos of the coast.', posts: 3, albums: 0, followers: 1, following: 1 }),
      'GET /images/user/ada': json(posts),
      'GET /instance/rules': json([{ id: 1, text: 'Be kind.' }]),
      'GET /instance/privacy-policy': json({ html: '<h2>Data</h2><p>We keep little.</p>' }),
      'GET /auth/registration': json({ mode: 'open', open: true, requiresApproval: false }),
      'GET /tags/trending': json([{ tag: 'coast', count: 3 }]),
      'GET /health/ready': json({ status: 'Healthy', checks: [] }),
    });
    if (signedIn) await api.signIn();
    await page.goto(path);
    await expect(page.locator(shown).first()).toBeVisible();
    expect(await accessibilityProblems(page)).toEqual([]);
  });
}
