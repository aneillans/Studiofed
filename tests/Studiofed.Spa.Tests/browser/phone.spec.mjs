import { expect, json, post, test } from './fixtures.mjs';

// On a phone the page scrolls, and on a wider screen the app's main column does.
test.use({ viewport: { width: 390, height: 844 } });

for (const path of ['/feed', '/explore']) {
  test(`${path} loads a page at a time, and only the images near the screen`, async ({ page, api }) => {
    api.serve({
      'GET /images': ({ query }) => {
        const n = Number(query.get('before') || 0);
        const posts = Array.from({ length: Number(query.get('limit')) }, (_, i) => post(`n${n}-${i}`, { height: 4 }));
        return json(posts, 200, { Link: `</api/images?limit=${query.get('limit')}&before=${n + 1}>; rel="next"` });
      },
    });
    const pages = () => api.calls.filter(x => x.key === 'GET /images').length;
    await page.goto(path);
    await expect(page.locator('a[href="/photo/n0-0"]').first()).toBeVisible();
    // Long enough for the next ones, if it were going to ask by itself.
    await page.waitForTimeout(1000);
    expect(pages()).toBe(1);
    expect(api.calls.filter(x => x.key.startsWith('GET /media/')).length).toBeLessThan(8);

    await page.evaluate(() => window.scrollTo(0, document.documentElement.scrollHeight));
    await expect.poll(pages).toBe(2);
    await page.waitForTimeout(500);
    expect(pages()).toBe(2);
  });
}
