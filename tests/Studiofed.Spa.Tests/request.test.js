import { describe, expect, it } from 'vitest';
import { ApiError, request, send } from '../../src/Studiofed.Spa/src/api/request';
import { lookupAccount } from '../../src/Studiofed.Spa/src/api/follows';
import { json, offline, serve, text } from './helpers';

const failureOf = answer => {
  serve([['/thing', answer]]);
  return request('/thing').then(() => { throw new Error('It should have failed'); }, err => err);
};

describe('request', () => {
  it('sends JSON and the token, and gives back the JSON', async () => {
    const calls = serve([['POST /thing', json({ ok: true })]]);
    expect(await request('/thing', { method: 'POST', token: 'abc', body: { a: 1 } })).toEqual({ ok: true });
    expect(calls[0].body).toBe('{"a":1}');
    expect(fetch.mock.calls[0][1].headers).toEqual({ Authorization: 'Bearer abc', 'Content-Type': 'application/json' });
  });

  it('leaves a form for the browser to label', async () => {
    serve([['POST /thing', json({})]]);
    const body = new FormData();
    await request('/thing', { method: 'POST', body });
    expect(fetch.mock.calls[0][1].body).toBe(body);
    expect(fetch.mock.calls[0][1].headers).toEqual({});
  });

  it('gives null for an empty answer', async () => {
    serve([['DELETE /thing', text('', 204)], ['/thing', text('', 200)]]);
    expect(await request('/thing', { method: 'DELETE' })).toBeNull();
    expect(await request('/thing')).toBeNull();
  });

  it('gives the headers to those who ask', async () => {
    serve([['/thing', json({}, 200, { 'Idempotency-Replayed': 'true' })]]);
    expect((await send('/thing')).headers.get('Idempotency-Replayed')).toBe('true');
  });

  it.each([
    ['error', { error: 'Pick another name.' }],
    ['message', { message: 'Pick another name.' }],
    ['detail', { title: 'Bad Request', detail: 'Pick another name.' }],
    ['title', { title: 'Pick another name.' }],
    ['error_description', { error: 'invalid_request', error_description: 'Pick another name.' }],
  ])('uses the server’s own words, from %s', async (_, body) => {
    const err = await failureOf(json(body, 400));
    expect(err).toBeInstanceOf(ApiError);
    expect(err.message).toBe('Pick another name.');
    expect(err.status).toBe(400);
  });

  it('keeps the code and the rest of the answer', async () => {
    const err = await failureOf(json({ error: 'One more step.', code: 'two_factor_required', challenge: 'c' }, 401));
    expect(err.code).toBe('two_factor_required');
    expect(err.payload.challenge).toBe('c');
  });

  it('doesn’t repeat a bare status title', async () => {
    expect((await failureOf(json({ title: 'Not Found', status: 404 }, 404))).message).toBe('That couldn’t be found.');
  });

  it('never shows a proxy’s error page', async () => {
    const err = await failureOf(text('<html><h1>502 Bad Gateway</h1></html>', 502));
    expect(err.status).toBe(502);
    expect(err.message).toBe('The server had a problem. Try again in a moment.');
  });

  it('treats a page where JSON should be as a failure', async () => {
    const err = await failureOf(text('<html></html>', 200));
    expect(err).toBeInstanceOf(ApiError);
    expect(err.message).not.toMatch(/JSON|<html>/);
  });

  it('explains an empty 429', async () => {
    const err = await failureOf(text('', 429));
    expect(err.message).toBe('Too many requests. Wait a minute, then try again.');
    expect(err.retryAfter).toBeNull();
  });

  it('says how long to wait when the server does', async () => {
    const limited = { error: 'Too many requests. Wait a minute, then try again.', code: 'rate_limited' };
    const err = await failureOf(json(limited, 429, { 'Retry-After': '20' }));
    expect(err.message).toBe('Too many requests. Try again in 20 seconds.');
    expect(err.retryAfter).toBe(20);
    expect((await failureOf(text('', 429, { 'Retry-After': '90' }))).message).toBe('Too many requests. Try again in 2 minutes.');
  });

  it('keeps the words of a limit on one thing', async () => {
    const err = await failureOf(json({ error: 'Too many wrong passwords.' }, 429, { 'Retry-After': '60' }));
    expect(err.message).toBe('Too many wrong passwords.');
  });

  it('has status 0 when there is no answer', async () => {
    const err = await failureOf(offline);
    expect(err.status).toBe(0);
    expect(err.message).toMatch(/Couldn’t reach the server/);
  });

  it('passes on the caller’s own abort', async () => {
    serve([['/thing', () => new Promise(() => {})]]);
    const controller = new AbortController();
    const asked = request('/thing', { signal: controller.signal });
    controller.abort();
    await expect(asked).rejects.toMatchObject({ name: 'AbortError' });
  });

  it('says when a handle has no account', async () => {
    serve([]);
    await expect(lookupAccount('abc', '@nobody')).rejects.toThrow('No account found for that handle.');
  });
});
