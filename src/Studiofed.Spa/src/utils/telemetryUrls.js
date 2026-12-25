// Addresses as telemetry records them.

// Without the code in an invite's address, as whoever has it can sign up. The API does the same with its own traces
// (StudiofedTelemetry.RecordedPath).
export function recordedPath(path) {
  return path.replace(/(\/invite\/|\/auth\/invites\/)[^/]+/gi, '$1:code');
}

// Origin and path only: query strings can carry tokens too (password resets, confirmations).
export function recordedUrl(url) {
  try {
    const parsed = new URL(url, window.location.href);
    return `${parsed.origin}${recordedPath(parsed.pathname)}`;
  } catch {
    return undefined;
  }
}
