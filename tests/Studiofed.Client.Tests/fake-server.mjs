// A fetch that answers from a list of handlers and records every request, so tests see exactly what was sent.
export function fakeServer(handlers) {
  const requests = [];
  const fetch = async (input, init = {}) => {
    const url = new URL(input instanceof Request ? input.url : String(input));
    const request = {
      method: init.method ?? 'GET',
      url,
      path: url.pathname,
      headers: new Headers(init.headers),
      body: init.body,
    };
    requests.push(request);
    for (const handler of handlers) {
      const answer = await handler(request);
      if (answer !== undefined) return answer;
    }
    return json({ error: `No handler for ${request.method} ${request.path}` }, 404);
  };
  return { fetch, requests };
}

export const json = (body, status = 200) =>
  new Response(body === undefined ? null : JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json' } });

export const noContent = () => new Response(null, { status: 204 });

export const route = (method, path, answer) => request =>
  request.method === method && (path instanceof RegExp ? path.test(request.path) : request.path === path) ? answer(request) : undefined;

export const post = id => ({
  id,
  caption: 'A caption',
  license: { code: 'cc-by', name: 'Attribution', label: 'CC BY 4.0', url: 'https://creativecommons.org/licenses/by/4.0/' },
  media: [],
});
