import { expect, json, test } from './fixtures.mjs';

const UPLOAD = /\/assets\/UploadPage-.*\.js$/;
const openUpload = page => page.getByRole('link', { name: 'Create' }).first().click();

test.beforeEach(async ({ api }) => {
  await api.signIn();
  api.serve({ 'GET /images': json([]) });
});

test('a page’s script is fetched when it’s first opened', async ({ page }) => {
  const scripts = [];
  page.on('request', request => { if (UPLOAD.test(request.url())) scripts.push(request.url()); });
  await page.goto('/explore');
  await expect(page.getByRole('link', { name: 'Create' }).first()).toBeVisible();
  expect(scripts).toHaveLength(0);
  await openUpload(page);
  await expect(page.locator('.dropzone')).toBeVisible();
  expect(scripts).toHaveLength(1);
});

test('says a page is loading, with the navigation in place', async ({ page }) => {
  let send;
  await page.route(UPLOAD, async route => { await new Promise(resolve => { send = resolve; }); await route.continue(); });
  await page.goto('/explore');
  await openUpload(page);
  await expect(page.getByText('Loading…', { exact: true })).toBeVisible();
  await expect(page.getByRole('link', { name: 'Explore' }).first()).toBeVisible();
  send();
  await expect(page.locator('.dropzone')).toBeVisible();
  await expect(page.locator('main h1')).toBeFocused();
});

test('moves focus to the new page’s heading from a link in the last page', async ({ page, api }) => {
  api.serve({ 'GET /feed': json([]) });
  await page.goto('/feed');
  await page.locator('main a[href="/upload"]').first().click();
  await expect(page.getByRole('heading', { name: 'New work' })).toBeFocused();
});

test('reloads by itself when an update has replaced the script', async ({ page }) => {
  let asked = 0;
  await page.route(UPLOAD, route => { asked += 1; return asked === 1 ? route.fulfill({ status: 404 }) : route.continue(); });
  await page.goto('/explore');
  await openUpload(page);
  await expect(page.locator('.dropzone')).toBeVisible();
  expect(asked).toBe(2);
});

test('reloads only once when the script stays missing, then says so', async ({ page }) => {
  let asked = 0;
  let pages = 0;
  await page.route(UPLOAD, route => { asked += 1; return route.fulfill({ status: 404 }); });
  page.on('load', () => { pages += 1; });
  await page.goto('/explore');
  await openUpload(page);
  await expect(page.getByRole('heading', { name: 'This page couldn’t be loaded' })).toBeVisible();
  expect(pages).toBe(2);
  expect(asked).toBe(2);

  await page.getByRole('link', { name: 'Explore' }).first().click();
  await expect(page.getByText('This page couldn’t be loaded')).toHaveCount(0);
  await expect(page).toHaveURL('/explore');
});

test('keeps the app when the connection is gone', async ({ page, context }) => {
  await page.goto('/explore');
  await expect(page.getByRole('link', { name: 'Create' }).first()).toBeVisible();
  await context.setOffline(true);
  await openUpload(page);
  await expect(page.getByRole('heading', { name: 'This page couldn’t be loaded' })).toBeVisible();
  await expect(page.getByRole('link', { name: 'Explore' }).first()).toBeVisible();
});
