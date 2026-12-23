// Pages Function: proxy every /api/* request to the ASP.NET Core backend.
// Configure BACKEND_ORIGIN in Pages environment variables (see
// DEPLOY_CLOUDFLARE_AR.md). No secrets live in this file.
import { proxyToBackend } from '../_lib/proxy.js';

export const onRequest = proxyToBackend;
