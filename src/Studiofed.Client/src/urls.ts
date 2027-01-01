/** The server's origin from its address or bare name. http:// is only for this computer, unless it's allowed. */
export function normalise(server: string, allowInsecure = false): string {
  const url = new URL(/^[a-z][a-z0-9+.-]*:\/\//i.test(server) ? server : `https://${server}`);
  if (url.protocol !== 'https:' && !(url.protocol === 'http:' && (allowInsecure || isLoopback(url.hostname)))) {
    throw new TypeError(`${url.origin} isn't https, so tokens would be sent unencrypted. Pass allowInsecure for an http server on a network you trust.`);
  }
  return url.origin;
}

function isLoopback(host: string): boolean {
  return host === 'localhost' || host.endsWith('.localhost') || host === '[::1]' || /^127(\.\d+){3}$/.test(host);
}

/** A path's address on the server. Anything that leads elsewhere is refused. */
export function resolve(path: string, server: string): URL {
  const url = new URL(path, server);
  if (url.origin !== server) throw new TypeError(`${url.origin} isn't this client's server, ${server}.`);
  return url;
}

/** An id or username as one part of a path. `.` and `..` would name another path, and nothing a different endpoint. */
export function segment(value: string): string {
  if (typeof value !== 'string' || value === '' || value === '.' || value === '..') {
    throw new TypeError(`${JSON.stringify(value) ?? 'undefined'} isn't an id or username.`);
  }
  return encodeURIComponent(value);
}
