import { spawnSync } from 'node:child_process';
import { existsSync, mkdtempSync, readFileSync, rmSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { afterEach, beforeEach, describe, expect, it } from 'vitest';

const script = readFileSync(join(import.meta.dirname, '../../src/Studiofed.Spa/docker-entrypoint.d/40-env-config.sh'), 'utf8');

describe.skipIf(process.platform === 'win32')('the settings the container writes at start', () => {
  let folder;
  beforeEach(() => { folder = mkdtempSync(join(tmpdir(), 'env-config-')); });
  afterEach(() => rmSync(folder, { recursive: true }));

  // The script, writing to a folder of the test's. The settings are what a browser would read from the file.
  function start(env) {
    const file = join(folder, 'env-config.js');
    const input = script.replace('/usr/share/nginx/html/env-config.js', '$OUT');
    const { status, stderr } = spawnSync('sh', { input, env: { PATH: process.env.PATH, OUT: file, ...env }, encoding: 'utf8' });
    const window = {};
    if (existsSync(file)) new Function('window', readFileSync(file, 'utf8'))(window);
    return { status, stderr, settings: window.__STUDIOFED_CONFIG__ };
  }

  it.each(['/api', 'https://api.example/a"b', 'https://api.example/a\\b', "https://api.example/a'b", '/a\\"b$(c)`d`'])('has %s as it was given', url => {
    expect(start({ API_BASE_URL: url, APP_VERSION: url }).settings).toEqual({ API_BASE_URL: url, APP_VERSION: url });
  });

  it('has defaults', () => {
    expect(start({ API_BASE_URL: '' }).settings).toEqual({ API_BASE_URL: '/api', APP_VERSION: '0.0.0-dev' });
  });

  it.each([
    [{ API_BASE_URL: 'api.example' }, 'API_BASE_URL has to start with'],
    [{ API_BASE_URL: '/api\n/b' }, 'API_BASE_URL can\'t contain'],
    [{ APP_VERSION: '1\n2' }, 'APP_VERSION can\'t contain'],
  ])('stops the container for %j', (env, message) => {
    const { status, stderr, settings } = start(env);
    expect(status).not.toBe(0);
    expect(stderr).toContain(message);
    expect(settings).toBeUndefined();
  });
});
