// Pages Function: proxy the SignalR hub (/hubs/queue, incl. WebSocket
// upgrade) to the ASP.NET Core backend. Configure BACKEND_ORIGIN in Pages
// environment variables (see DEPLOY_CLOUDFLARE_AR.md).
import { proxyToBackend } from '../_lib/proxy.js';

export const onRequest = proxyToBackend;
