import { request } from './request';

// What the server runs: { software, version, source }. Asked once per page load.
let versionRequest;
export function fetchServerVersion() {
  versionRequest ??= request('/instance/version').catch(() => null);
  return versionRequest;
}

// This web app's build, from env-config.js (the image bakes it in); dev servers have none.
export const webVersion = () => window.__STUDIOFED_CONFIG__?.APP_VERSION || '0.0.0-dev';
