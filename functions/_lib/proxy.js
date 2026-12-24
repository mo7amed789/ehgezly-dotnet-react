// Shared reverse-proxy for Cloudflare Pages Functions.
//
// The React frontend always calls same-origin relative paths (/api/* and the
// SignalR hub /hubs/queue), so on Cloudflare Pages these functions forward
// those requests to the real ASP.NET Core backend. The backend origin comes
// from the BACKEND_ORIGIN environment variable — no origin or secret is
// hard-coded here. Same-origin proxying also keeps the HttpOnly auth cookie
// first-party, so no CORS relaxation is needed in the browser.

function backendOrigin(env) {
  const raw = (env && env.BACKEND_ORIGIN ? String(env.BACKEND_ORIGIN) : '').trim();
  if (!raw) return null;
  let url;
  try {
    url = new URL(raw);
  } catch {
    return null;
  }
  const isLocal =
    url.hostname === 'localhost' || url.hostname === '127.0.0.1' || url.hostname === '::1';
  // Production backends must be HTTPS; plain HTTP is allowed only for local
  // `wrangler pages dev` against a backend running on the same machine.
  if (url.protocol !== 'https:' && !(url.protocol === 'http:' && isLocal)) return null;
  if (url.username || url.password || url.search || url.hash || (url.pathname !== '/' && url.pathname !== '')) return null;
  return url;
}

export async function proxyToBackend(context) {
  const { request, env } = context;
  const origin = backendOrigin(env);
  if (!origin) {
    return new Response(
      JSON.stringify({
        error: 'backend_not_configured',
        message: 'BACKEND_ORIGIN is not set for this Pages deployment.',
      }),
      { status: 503, headers: { 'content-type': 'application/json', 'cache-control': 'no-store' } },
    );
  }

  const incoming = new URL(request.url);
  const target = new URL(incoming.pathname + incoming.search, origin);
  // Normalized path must stay inside the proxied surface (no %2e%2e escape).
  if (!target.pathname.startsWith('/api/') && target.pathname !== '/api' &&
      !target.pathname.startsWith('/hubs/') && target.pathname !== '/hubs') {
    return new Response(JSON.stringify({ error: 'not_found' }),
      { status: 404, headers: { 'content-type': 'application/json', 'cache-control': 'no-store' } });
  }

  const headers = new Headers(request.headers);
  headers.delete('host');
  for (const h of ['cf-connecting-ip','cf-ipcountry','cf-ray','cf-visitor','x-real-ip','forwarded','x-forwarded-for','x-forwarded-proto','x-forwarded-host']) headers.delete(h);
  // Let the backend see the real client/protocol. It only trusts these when
  // ForwardedHeaders:KnownProxies/KnownNetworks is configured for the proxy
  // path in front of it (see DEPLOY_CLOUDFLARE_AR.md).
  const clientIp = request.headers.get('cf-connecting-ip');
  if (clientIp) headers.set('x-forwarded-for', clientIp);
  headers.set('x-forwarded-proto', incoming.protocol.replace(':', ''));
  headers.set('x-forwarded-host', incoming.host);

  const init = {
    method: request.method,
    headers,
    redirect: 'manual',
  };
  if (request.method !== 'GET' && request.method !== 'HEAD') {
    init.body = request.body;
    // Required by the Workers runtime when streaming a request body.
    init.duplex = 'half';
  }

  // fetch() in Workers passes WebSocket upgrades through, which SignalR
  // (/hubs/queue) relies on; REST polling remains as its fallback.
  const response = await fetch(target.toString(), init);

  const outHeaders = new Headers(response.headers);
  // Authenticated API responses must never be cached by the edge or browser.
  outHeaders.set('cache-control', 'no-store');
  return new Response(response.body, {
    status: response.status,
    statusText: response.statusText,
    headers: outHeaders,
  });
}
