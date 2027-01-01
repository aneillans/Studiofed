import { expect, json, post, test, USER } from './fixtures.mjs';

test('signing in opens the feed, and lasts', async ({ page, api }) => {
  api.serve({
    'POST /auth/login': json({ error: 'Wrong username or password.' }, 401),
    'GET /auth/me': json(USER),
    'GET /feed': json([post('p1')]),
  });
  await page.goto('/auth');
  await page.getByLabel(/username or email/i).fill('ada');
  await page.getByLabel(/^password/i).fill('wrong');
  await page.keyboard.press('Enter');
  await expect(page.getByRole('alert')).toContainText('Wrong username or password.');

  api.serve({ 'POST /auth/login': json({ token: 'token', user: USER }) });
  await page.keyboard.press('Enter');
  await expect(page).toHaveURL('/feed');
  await expect(page.getByText('Low tide p1')).toBeVisible();

  await page.reload();
  await expect(page.getByRole('link', { name: '@ada' }).first()).toBeVisible();
  expect(api.calls.filter(x => x.key === 'GET /feed').at(-1).headers.authorization).toBe('Bearer token');
});

test('publishes an image once', async ({ page, api }) => {
  await api.signIn();
  let publish;
  api.serve({ 'POST /images': () => new Promise(resolve => { publish = () => resolve(json(post('new'))); }) });
  await page.goto('/upload');
  await page.locator('#file-input').setInputFiles({
    name: 'pier.png', mimeType: 'image/png',
    buffer: Buffer.from('iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNkYPhfDwAChwGA60e6kgAAAABJRU5ErkJggg==', 'base64'),
  });
  await page.getByLabel(/^caption/i).fill('The pier');
  await page.getByLabel(/^alt text/i).fill('A pier at low tide');
  await page.getByRole('button', { name: 'Publish', exact: true }).dblclick();
  await expect(page.getByRole('button', { name: 'Publishing…' })).toBeDisabled();
  await expect.poll(() => publish).toBeTruthy();

  const sent = api.calls.filter(x => x.key === 'POST /images');
  expect(sent).toHaveLength(1);
  expect(sent[0].body).toContain('The pier');
  expect(sent[0].body).toContain('A pier at low tide');
  // Leaving after it's published doesn't ask about the draft.
  publish();
  await expect(page).not.toHaveURL('/upload');
  await expect(page.getByRole('dialog')).toHaveCount(0);
});

test('loads the next page on scrolling near the end, as the server says', async ({ page, api }) => {
  const first = Array.from({ length: 30 }, (_, i) => post(`a${i}`));
  api.serve({
    'GET /images': ({ query }) => query.get('before')
      ? json([post('last')])
      : json(first, 200, { Link: '</api/images?limit=30&before=cursor>; rel="next"' }),
  });
  await page.goto('/explore');
  await expect(page.locator('a[href="/photo/a0"]').first()).toBeVisible();
  await page.locator('.main').evaluate(main => main.scrollTo(0, main.scrollHeight));
  await expect(page.locator('a[href="/photo/last"]').first()).toBeAttached();
  await expect(page.locator('a[href="/photo/a0"]').first()).toBeAttached();
  expect(api.calls.filter(x => x.key === 'GET /images').map(x => x.query.get('before'))).toEqual([null, 'cursor']);
});

test('says when the server can’t be reached, and tries again', async ({ page, api }) => {
  api.serve({ 'GET /images': () => 'down' });
  await page.goto('/explore');
  const again = page.getByRole('button', { name: 'Try again' });
  await expect(again).toBeVisible();
  await expect(page.getByRole('link', { name: 'Feed' }).first()).toBeVisible();

  api.serve({ 'GET /images': json([post('p1')]) });
  await again.click();
  await expect(page.locator('a[href="/photo/p1"]').first()).toBeVisible();
  await expect(again).toHaveCount(0);
});

test('stays signed in while the server is down', async ({ page, api }) => {
  await api.signIn();
  api.serve({ 'GET /auth/me': () => 'down' });
  await page.goto('/explore');
  await expect(page.getByText('Your account couldn’t be loaded.').first()).toBeVisible();
  expect(await page.evaluate(() => window.localStorage.getItem('studiofed_token'))).toBe('token');
});
