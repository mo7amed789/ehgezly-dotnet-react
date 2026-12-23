#!/usr/bin/env node
// Isolated Production-mode Stage 1 dry run against the published Release output.
// Uses only a new disposable SQLite DB under the OS temp dir and a loopback-only SMTP sink.
// Never touches backend/EhGezly.Api/ehgezly.db or any external service.
//
// Usage: node scripts/production-dry-run.mjs [--write-doc] [--skip-browser] [--skip-backup]
//   --write-doc    also overwrite docs/STAGE1_PRODUCTION_DRYRUN.md (default: print only)
//   --skip-browser skip Playwright checks (also auto-skipped with a clear message
//                  when Playwright/Chromium is not installed on this platform)
//   --skip-backup  skip PowerShell backup scripts (also auto-skipped with a clear
//                  message on non-Windows hosts without pwsh)
// Test secrets come from EHGEZLY_DRYRUN_* env vars when set, otherwise they are
// generated per run — no test password/JWT key is hardcoded in this file.
// Runs on Node >=22.5; supported repo toolchain floor is >=22.13 (24 LTS
// recommended — pinned eslint/vitest require ^22.13+).
import assert from 'node:assert/strict';
import { randomBytes, randomUUID } from 'node:crypto';
import { spawn, spawnSync } from 'node:child_process';
import fs from 'node:fs';
import net from 'node:net';
import os from 'node:os';
import path from 'node:path';
import { createRequire } from 'node:module';
import { fileURLToPath } from 'node:url';
import { DatabaseSync } from 'node:sqlite';

const require = createRequire(import.meta.url);
const repo = path.resolve(path.dirname(fileURLToPath(import.meta.url)), '..');
const releaseDir = path.join(repo, 'release', 'ehgezly-api');
const dll = path.join(releaseDir, 'EhGezly.Api.dll');
const apiProj = path.join(repo, 'backend', 'EhGezly.Api', 'EhGezly.Api.csproj');
const liveDb = path.resolve(repo, 'backend', 'EhGezly.Api', 'ehgezly.db');
const args = new Set(process.argv.slice(2));
const WRITE_DOC = args.has('--write-doc');
const SKIP_BROWSER = args.has('--skip-browser');
const SKIP_BACKUP = args.has('--skip-backup');
const IS_WINDOWS = process.platform === 'win32';
const [nodeMajor, nodeMinor] = process.versions.node.split('.').map(Number);
if (nodeMajor < 22 || (nodeMajor === 22 && nodeMinor < 5)) {
  throw new Error(`Node >=22.5 required (24 LTS recommended); found ${process.versions.node}`);
}
const port = 5090;
const base = `http://127.0.0.1:${port}`;
if (!fs.existsSync(dll)) throw new Error('Published Release output missing. Run dotnet publish first.');

const tmpRoot = fs.mkdtempSync(path.join(os.tmpdir(), 'ehgezly-stage1-dryrun-'));
const dbPath = path.join(tmpRoot, 'stage1-dry.db');
const pendingDb = path.join(tmpRoot, 'stage1-pending.db');
const missingDb = path.join(tmpRoot, 'stage1-missing.db');
const keysDir = path.join(tmpRoot, 'dp-keys');
fs.mkdirSync(keysDir, { recursive: true });
assert.notEqual(path.resolve(dbPath), liveDb);
assert.ok(path.resolve(dbPath).startsWith(path.resolve(tmpRoot)));

const ADMIN_EMAIL = 'admin.stage1@clinic.test';
const DOCTOR_EMAIL = 'doctor.stage1@clinic.test';
const RECEPTION_EMAIL = 'reception.stage1@clinic.test';
const PATIENT_EMAIL = 'patient.stage1@clinic.test';
// Env-supplied or per-run generated secrets (never hardcoded, never printed).
function drySecret(envName, generate) {
  const fromEnv = process.env[envName];
  return fromEnv && fromEnv.length >= 12 ? fromEnv : generate();
}
const genPassword = () => `DryRun!${randomBytes(18).toString('base64url')}9a`;
const ADMIN_PASSWORD = drySecret('EHGEZLY_DRYRUN_ADMIN_PASSWORD', genPassword);
const DOCTOR_PASSWORD = drySecret('EHGEZLY_DRYRUN_DOCTOR_PASSWORD', genPassword);
const DOCTOR_NEW_PASSWORD = drySecret('EHGEZLY_DRYRUN_DOCTOR_NEW_PASSWORD', genPassword);
const RECEPTION_PASSWORD = drySecret('EHGEZLY_DRYRUN_RECEPTION_PASSWORD', genPassword);
const RECEPTION_NEW_PASSWORD = drySecret('EHGEZLY_DRYRUN_RECEPTION_NEW_PASSWORD', genPassword);
const PATIENT_PASSWORD = drySecret('EHGEZLY_DRYRUN_PATIENT_PASSWORD', genPassword);
const PATIENT_NEW_PASSWORD = drySecret('EHGEZLY_DRYRUN_PATIENT_NEW_PASSWORD', genPassword);
const SMTP_PASSWORD = drySecret('EHGEZLY_DRYRUN_SMTP_PASSWORD', genPassword);
const JWT_KEY = drySecret('EHGEZLY_DRYRUN_JWT_KEY', () => randomBytes(48).toString('hex'));
const WRONG_PASSWORD = genPassword();
const RATE_WRONG_PASSWORD = genPassword();
const REUSE_PASSWORD = genPassword();
const RATE_PASSWORD = genPassword();
const BACKUP_PASSPHRASE = drySecret('EHGEZLY_DRYRUN_BACKUP_PASSPHRASE', genPassword);
const PHONE_DOCTOR = '01000000011';
const PHONE_RECEPTION = '01000000012';
const PHONE_PATIENT = '01000000013';
const MARKERS = [
  'STAGE1-CLINICAL-NOTE-MARKER',
  'STAGE1-ADDENDUM-MARKER',
  'STAGE1-CASE-MARKER',
  'STAGE1-FOLLOWUP-MARKER',
  'STAGE1-CASE-SUMMARY-MARKER',
  'STAGE1-MILESTONE-MARKER',
];
const NOTE = `${MARKERS[0]} ملاحظة سريرية تجريبية`;
const ADDENDUM = `${MARKERS[1]} تصحيح تجريبي`;
const CASE_LABEL = `${MARKERS[2]} حالة متابعة تجريبية`;
const FOLLOW_PLAN = `${MARKERS[3]} خطة متابعة تجريبية`;
const CASE_SUMMARY = `${MARKERS[4]} سياق سريري داخلي`;
const MILESTONE_TITLE = `${MARKERS[5]} بند متابعة تجريبي`;

const results = {
  startedAt: new Date().toISOString(),
  tempRoot: tmpRoot,
  failFast: [],
  security: {},
  adminBootstrap: {},
  e2e: {},
  email: {},
  rateLimit: {},
  browser: {},
  backup: {},
  logs: {},
  cleanup: {},
};
const staffEvents = [];
const displayEvents = [];

function run(cmd, args, opts = {}) {
  const r = spawnSync(cmd, args, { encoding: 'utf8', timeout: opts.timeout ?? 120000, cwd: opts.cwd ?? repo, env: opts.env ?? process.env });
  return { status: r.status, stdout: r.stdout ?? '', stderr: r.stderr ?? '', error: r.error };
}
function cairoToday() {
  return new Intl.DateTimeFormat('en-CA', { timeZone: 'Africa/Cairo', year: 'numeric', month: '2-digit', day: '2-digit' }).format(new Date());
}
function cairoNowMinutes() {
  const parts = new Intl.DateTimeFormat('en-GB', { timeZone: 'Africa/Cairo', hour: '2-digit', minute: '2-digit', hourCycle: 'h23' })
    .formatToParts(new Date());
  const get = (t) => Number(parts.find((p) => p.type === t)?.value ?? 0);
  return get('hour') * 60 + get('minute');
}
function cairoDatePlus(days) {
  const [y, m, d] = cairoToday().split('-').map(Number);
  return new Date(Date.UTC(y, m - 1, d + days)).toISOString().slice(0, 10);
}
function cairoWallToUtcIso(date, hour, minute) {
  const [y, m, d] = date.split('-').map(Number);
  const wallAsUtc = Date.UTC(y, m - 1, d, hour, minute);
  const fmt = new Intl.DateTimeFormat('en-GB', { timeZone: 'Africa/Cairo', year: 'numeric', month: '2-digit',
    day: '2-digit', hour: '2-digit', minute: '2-digit', hourCycle: 'h23' }).formatToParts(new Date(wallAsUtc));
  const get = (type) => Number(fmt.find((p) => p.type === type)?.value ?? '0');
  const rendered = Date.UTC(get('year'), get('month') - 1, get('day'), get('hour'), get('minute'));
  return new Date(wallAsUtc - (rendered - wallAsUtc)).toISOString();
}
function efUpdate(dbFile, target = null) {
  const args = ['ef', 'database', 'update'];
  if (target) args.push(target);
  args.push('--no-build', '--project', apiProj, '--configuration', 'Release');
  const r = run('dotnet', args, { env: { ...process.env, EHGEZLY_DESIGN_CONNECTION: `Data Source=${dbFile}` }, timeout: 120000 });
  if (r.status !== 0) throw new Error(`dotnet ef database update failed (${r.status}): ${(r.stdout + r.stderr).slice(-1200)}`);
}
function dbTool(args) {
  const r = run(process.execPath, [path.join(repo, 'scripts', 'db-tool.mjs'), ...args], { timeout: 60000 });
  if (r.status !== 0) throw new Error(`db-tool ${args[0]} failed: ${r.stdout}${r.stderr}`);
  return JSON.parse(r.stdout.trim().split(/\r?\n/).filter(Boolean).pop());
}

const smtp = await startSmtpServer();
function startSmtpServer() {
  return new Promise((resolve) => {
    const messages = [];
    const server = net.createServer((socket) => {
      socket.setEncoding('utf8');
      let buffer = '';
      let inData = false;
      let dataLines = [];
      const send = (line) => socket.write(line + '\r\n');
      socket.write('220 loopback.test ready\r\n');
      socket.on('data', (chunk) => {
        buffer += chunk;
        let idx;
        while ((idx = buffer.indexOf('\r\n')) >= 0) {
          const line = buffer.slice(0, idx);
          buffer = buffer.slice(idx + 2);
          if (inData) {
            if (line === '.') { inData = false; messages.push(dataLines.join('\r\n')); dataLines = []; send('250 queued locally'); }
            else dataLines.push(line.startsWith('..') ? line.slice(1) : line);
            continue;
          }
          if (/^(EHLO|HELO)/i.test(line)) send('250 loopback.test');
          else if (/^AUTH/i.test(line)) send('235 2.7.0 authenticated');
          else if (/^MAIL FROM:/i.test(line)) send('250 sender ok');
          else if (/^RCPT TO:/i.test(line)) send('250 recipient ok');
          else if (/^DATA$/i.test(line)) { inData = true; send('354 end with dot'); }
          else if (/^QUIT$/i.test(line)) { send('221 bye'); socket.end(); }
          else send('250 ok');
        }
      });
      socket.on('error', () => {});
    });
    server.listen(0, '127.0.0.1', () => resolve({
      server, messages, port: server.address().port,
      close: () => new Promise((r) => server.close(() => r())),
    }));
  });
}

function productionEnv(dbFile, overrides = {}) {
  return {
    ...process.env,
    ASPNETCORE_ENVIRONMENT: 'Production',
    ConnectionStrings__Default: `Data Source=${dbFile}`,
    Database__Provider: 'Sqlite',
    Database__MigrateOnStartup: 'false',
    DemoMode: 'false',
    BackgroundJobs: 'true',
    Payments__Provider: 'Simulated',
    Payments__OnlineEnabled: 'false',
    Payments__Currency: 'EGP',
    Payments__AllowSimulatedOutsideDevelopment: 'false',
    Email__Enabled: 'true',
    Email__Provider: 'Smtp',
    Email__ActivationUtc: '2020-01-02T00:00:00Z',
    Email__PublicBaseUrl: 'https://app.example.test',
    Email__FromAddress: 'no-reply@example.test',
    Email__FromName: 'EhGezly',
    Email__SmtpHost: '127.0.0.1',
    Email__SmtpPort: String(smtp.port),
    Email__SmtpUsername: 'loopback-user',
    Email__SmtpPassword: SMTP_PASSWORD,
    Email__UseTls: 'false',
    Email__AllowInsecureLocalSmtp: 'true',
    Email__TimeoutSeconds: '5',
    Email__BatchSize: '10',
    Email__PollIntervalSeconds: '1',
    Email__MaxAttempts: '3',
    Email__LeaseSeconds: '10',
    Jwt__Key: JWT_KEY,
    Jwt__Issuer: 'EhGezly',
    Jwt__Audience: 'EhGezly',
    Cors__AllowedOrigins__0: 'https://app.example.test',
    ForwardedHeaders__KnownProxies__0: '127.0.0.1',
    ForwardedHeaders__ForwardLimit: '1',
    DataProtection__KeysDirectory: keysDir,
    AdminBootstrap__Enabled: 'false',
    RateLimit__Auth__PermitLimit: '500',
    RateLimit__Auth__WindowSeconds: '300',
    RateLimit__PublicContact__PermitLimit: '50',
    RateLimit__PublicContact__WindowSeconds: '300',
    ...overrides,
  };
}

const hosts = new Set();
const hostLogs = [];
async function startHost(env, label, hostPort = port) {
  const log = { label, stdout: '', stderr: '' };
  hostLogs.push(log);
  const child = spawn('dotnet', [dll, '--urls', `http://127.0.0.1:${hostPort}`], {
    cwd: releaseDir, env, stdio: ['ignore', 'pipe', 'pipe'], windowsHide: true,
  });
  hosts.add(child);
  child.stdout.on('data', (d) => { log.stdout += d.toString(); });
  child.stderr.on('data', (d) => { log.stderr += d.toString(); });
  child.on('exit', () => hosts.delete(child));
  const deadline = Date.now() + 30000;
  while (Date.now() < deadline) {
    if (child.exitCode !== null) throw new Error(`Host ${label} exited early (${child.exitCode}): ${(log.stdout + log.stderr).slice(-2000)}`);
    try {
      const r = await fetch(`http://127.0.0.1:${hostPort}/api/health`);
      if (r.ok) return { child, log };
    } catch { /* not up yet */ }
    await new Promise((r) => setTimeout(r, 250));
  }
  await stopHost(child);
  throw new Error(`Host ${label} did not become healthy: ${(log.stdout + log.stderr).slice(-2000)}`);
}
async function stopHost(child) {
  if (!child || child.exitCode !== null) return;
  if (process.platform === 'win32') {
    spawnSync('taskkill', ['/PID', String(child.pid), '/T', '/F'], { stdio: 'ignore' });
  } else child.kill('SIGTERM');
  const deadline = Date.now() + 10000;
  while (child.exitCode === null && Date.now() < deadline) await new Promise((r) => setTimeout(r, 100));
  if (child.exitCode === null) { try { child.kill('SIGKILL'); } catch { /* ignore */ } }
}
async function waitFor(fn, label, timeout = 15000, interval = 200) {
  const deadline = Date.now() + timeout;
  while (Date.now() < deadline) {
    const v = await fn();
    if (v) return v;
    await new Promise((r) => setTimeout(r, interval));
  }
  throw new Error(`Timed out waiting for ${label}`);
}

async function api(method, route, { token, body, headers = {}, expected = 200, baseUrl = base } = {}) {
  const response = await fetch(`${baseUrl}${route}`, {
    method,
    headers: {
      'x-auth-mode': 'bearer',
      'x-ehgezly-client': 'web',
      ...(body !== undefined ? { 'content-type': 'application/json' } : {}),
      ...(token ? { authorization: `Bearer ${token}` } : {}),
      ...headers,
    },
    body: body === undefined ? undefined : (typeof body === 'string' ? body : JSON.stringify(body)),
  });
  const text = await response.text();
  let json = null;
  try { json = text ? JSON.parse(text) : null; } catch { /* keep text */ }
  if (expected !== null) {
    const allowed = Array.isArray(expected) ? expected : [expected];
    assert.ok(allowed.includes(response.status), `${method} ${route}: expected ${allowed} got ${response.status}: ${text.slice(0, 400)}`);
  }
  return { status: response.status, text, json, headers: response.headers };
}

function decodeMime(raw) {
  raw = raw.replace(/\r\n/g, '\n').replace(/\r/g, '\n');
  const output = [raw];
  const headerEnd = raw.indexOf('\n\n');
  if (headerEnd < 0) return raw;
  const boundary = /boundary\s*=\s*"?([^";\r\n]+)"?/i.exec(raw.slice(0, headerEnd))?.[1]?.trim();
  if (!boundary) return raw;
  for (const part of raw.slice(headerEnd + 2).split(`--${boundary}`)) {
    if (part.startsWith('--')) continue;
    const pe = part.indexOf('\n\n');
    if (pe < 0) continue;
    const ph = part.slice(0, pe);
    const pb = part.slice(pe + 2).replace(/\n+$/, '');
    let decoded = pb;
    try {
      if (/Content-Transfer-Encoding:\s*base64/i.test(ph)) decoded = Buffer.from(pb.replace(/\s+/g, ''), 'base64').toString('utf8');
      else if (/Content-Transfer-Encoding:\s*quoted-printable/i.test(ph)) {
        const qp = pb.replace(/=\r?\n/g, '');
        const bytes = [];
        for (let i = 0; i < qp.length; i++) {
          if (qp[i] === '=' && i + 2 < qp.length && /^[0-9A-Fa-f]{2}$/.test(qp.slice(i + 1, i + 3))) {
            bytes.push(parseInt(qp.slice(i + 1, i + 3), 16)); i += 2;
          } else bytes.push(qp.charCodeAt(i) & 0xff);
        }
        decoded = Buffer.from(bytes).toString('utf8');
      }
    } catch { /* keep raw */ }
    output.push(decoded);
  }
  return output.join('\n');
}
async function waitEmail(predicate, label, timeout = 15000) {
  return waitFor(() => smtp.messages.map((m) => ({ raw: m, decoded: decodeMime(m) })).find(predicate), label, timeout, 250);
}

// ---------------------------------------------------------------------------
// 1) Explicit migrations + Round 7A/7B verification + admin bootstrap CLI
// ---------------------------------------------------------------------------
efUpdate(dbPath); // all nine migrations on a new disposable DB
const mainInfo = dbTool(['verify', dbPath]);
assert.equal(mainInfo.ok, true);
assert.equal(mainInfo.migrations.length, 9);
assert.equal(mainInfo.round7aMigrated, true);
assert.equal(mainInfo.round7bMigrated, true);
assert.deepEqual(mainInfo.missingTables, []);
assert.deepEqual(mainInfo.missingTriggers, []);
assert.deepEqual(mainInfo.missingIndexes, []);
results.e2e.migrations = { applied: mainInfo.migrations, round7aTables: 4, round7aTriggers: 4, round7bTables: 5, ok: true };

const cliEnv = {
  ...process.env,
  ConnectionStrings__Default: `Data Source=${dbPath}`,
  EHGEZLY_BOOTSTRAP_ADMIN_EMAIL: ADMIN_EMAIL,
  EHGEZLY_BOOTSTRAP_ADMIN_NAME: 'Stage1 Pilot Admin',
  EHGEZLY_BOOTSTRAP_ADMIN_PHONE: '01000000010',
  EHGEZLY_BOOTSTRAP_ADMIN_PASSWORD: ADMIN_PASSWORD,
};
let cli = run('dotnet', [dll, '--bootstrap-admin'], { env: { ...cliEnv, EHGEZLY_BOOTSTRAP_ADMIN_PASSWORD: 'weak' }, cwd: releaseDir, timeout: 30000 });
assert.notEqual(cli.status, 0, 'weak bootstrap password must fail');
assert.ok(!(cli.stdout + cli.stderr).includes('EHGEZLY_BOOTSTRAP_ADMIN_PASSWORD='), 'CLI must not echo secrets');
cli = run('dotnet', [dll, '--bootstrap-admin'], { env: cliEnv, cwd: releaseDir, timeout: 30000 });
assert.equal(cli.status, 0, `bootstrap CLI failed: ${cli.stderr}`);
const boot1 = JSON.parse(cli.stdout.trim().split(/\r?\n/).pop());
assert.equal(boot1.ok, true); assert.equal(boot1.created, true);
cli = run('dotnet', [dll, '--bootstrap-admin'], { env: cliEnv, cwd: releaseDir, timeout: 30000 });
assert.equal(cli.status, 0);
const boot2 = JSON.parse(cli.stdout.trim().split(/\r?\n/).pop());
assert.equal(boot2.created, false); assert.equal(boot2.status, 'already_exists');
assert.ok(!(cli.stdout + cli.stderr).includes(ADMIN_PASSWORD), 'CLI echoed password');
let probe = new DatabaseSync(dbPath);
const adminCount = probe.prepare('SELECT COUNT(*) AS n FROM Users').get().n;
const demoCount = probe.prepare("SELECT COUNT(*) AS n FROM Users WHERE Email LIKE '%@ehgezly.local'").get().n;
const auditRows = probe.prepare('SELECT ActorRole, Action, DetailsJson FROM AuditLogs WHERE Action = ?').all('admin.bootstrapped');
probe.close();
assert.equal(adminCount, 1); assert.equal(demoCount, 0);
assert.equal(auditRows.length, 1); assert.equal(auditRows[0].ActorRole, 'System'); assert.equal(auditRows[0].DetailsJson, '{}');
results.adminBootstrap = { weakPasswordRejected: true, firstRunCreated: true, secondRunIdempotent: true,
  demoAccounts: demoCount, systemAuditSanitized: true };

// ---------------------------------------------------------------------------
// 2) Production fail-fast matrix (spawn actual published Release host)
// ---------------------------------------------------------------------------
efUpdate(pendingDb, '20261222155125_Round7ADoctorWorkspace'); // seven migrations only -> Round 7B + Round 8 pending
const failFastCases = [
  ['missing-database', { ConnectionStrings__Default: `Data Source=${missingDb}` }, /does not exist/i],
  ['pending-migrations', { ConnectionStrings__Default: `Data Source=${pendingDb}` }, /pending EF Core migrations/i],
  ['jwt-missing', { Jwt__Key: '' }, /Jwt:Key/i],
  ['jwt-short', { Jwt__Key: 'short-key' }, /Jwt:Key/i],
  ['jwt-development-default', { Jwt__Key: 'DEV-ONLY-CHANGE-ME-' + 'x'.repeat(48) }, /Jwt:Key/i],
  ['jwt-placeholder', { Jwt__Key: 'REPLACE_ME_' + 'y'.repeat(48) }, /Jwt:Key/i],
  ['jwt-weak-variety', { Jwt__Key: 'a'.repeat(72) }, /Jwt:Key/i],
  ['simulated-online-enabled', { Payments__Provider: 'Simulated', Payments__OnlineEnabled: 'true' }, /simulated provider/i],
  ['demo-mode-true', { DemoMode: 'true' }, /DemoMode=true is not allowed/i],
  ['email-base-url-http', { Email__PublicBaseUrl: 'http://app.example.test' }, /Email:PublicBaseUrl/i],
  ['email-base-url-local', { Email__PublicBaseUrl: 'https://localhost' }, /Email:PublicBaseUrl/i],
  ['email-capture-provider', { Email__Provider: 'Capture' }, /Email:Provider=Capture/i],
  ['smtp-missing-host', { Email__SmtpHost: '' }, /Enabled SMTP delivery requires/i],
  ['smtp-placeholder-creds', { Email__SmtpUsername: 'REPLACE_ME', Email__SmtpPassword: 'REPLACE_ME_LONG_PASSWORD_1234' }, /Enabled SMTP delivery requires/i],
  ['smtp-tls-disabled-remote', { Email__SmtpHost: 'smtp.example.test', Email__UseTls: 'false', Email__AllowInsecureLocalSmtp: 'true' }, /Enabled SMTP delivery requires/i],
];
for (const [name, overrides, pattern] of failFastCases) {
  const env = productionEnv(dbPath, overrides);
  const r = await new Promise((resolve) => {
    const child = spawn('dotnet', [dll, '--urls', 'http://127.0.0.1:5098'], {
      cwd: releaseDir, env, stdio: ['ignore', 'pipe', 'pipe'], windowsHide: true,
    });
    let out = '';
    let done = false;
    const finish = (status, timedOut = false) => {
      if (done) return; done = true;
      clearTimeout(timer);
      if (status === null) { if (IS_WINDOWS) spawnSync('taskkill', ['/PID', String(child.pid), '/T', '/F'], { stdio: 'ignore' }); else child.kill('SIGKILL'); }
      resolve({ status, out, timedOut });
    };
    child.stdout.on('data', (d) => { out += d.toString(); });
    child.stderr.on('data', (d) => { out += d.toString(); });
    child.on('exit', (code) => finish(code));
    const timer = setTimeout(() => finish(null, true), 10000);
  });
  assert.notEqual(r.status, 0, `fail-fast ${name} must exit non-zero`);
  assert.equal(r.timedOut, false, `fail-fast ${name} must fail fast, not hang`);
  assert.ok(pattern.test(r.out), `fail-fast ${name} message mismatch: ${r.out.slice(-800)}`);
  results.failFast.push({ case: name, exitCode: r.status, outcome: 'startup_refused', matched: true });
}

// ---------------------------------------------------------------------------
// 3) Main Production host: security boundary + full cash-only E2E
// ---------------------------------------------------------------------------
let main = await startHost(productionEnv(dbPath), 'main');
let adminToken, doctorToken, receptionToken, patientToken;
const tokens = {};
const created = {};

// Health, headers, HSTS via trusted loopback proxy, CORS
const health = await api('GET', '/api/health');
await api('GET', '/api/health/live');
await api('GET', '/api/health/ready');
assert.equal(health.json.status, 'ok'); assert.equal(health.json.db, 'ok');
const root = await fetch(`${base}/`);
const rootHeaders = Object.fromEntries(root.headers.entries());
const csp = root.headers.get('content-security-policy') ?? '';
assert.ok(csp.includes("default-src 'self'") && csp.includes('connect-src') && csp.includes('ws:') && csp.includes('wss:'), 'CSP missing required directives');
assert.equal(root.headers.get('x-content-type-options'), 'nosniff');
assert.equal(root.headers.get('x-frame-options'), 'DENY');
assert.ok(root.headers.get('referrer-policy'));
assert.ok(root.headers.get('permissions-policy'));
assert.ok(!rootHeaders['strict-transport-security'], 'HSTS must not be sent on plain HTTP');
const trustedHttps = await fetch(`${base}/`, { headers: { 'X-Forwarded-Proto': 'https', 'X-Forwarded-For': '203.0.113.50' } });
assert.ok((trustedHttps.headers.get('strict-transport-security') ?? '').includes('max-age='), 'HSTS missing for HTTPS from trusted proxy');
const cap = await api('GET', '/api/public/capabilities');
assert.equal(cap.json.onlinePaymentsEnabled, false);

const preflight = await fetch(`${base}/api/auth/login`, { method: 'OPTIONS', headers: {
  Origin: 'https://app.example.test', 'Access-Control-Request-Method': 'POST',
  'Access-Control-Request-Headers': 'authorization,content-type',
} });
assert.equal(preflight.headers.get('access-control-allow-origin'), 'https://app.example.test');
assert.equal(preflight.headers.get('access-control-allow-credentials'), 'true');
const hubPreflight = await fetch(`${base}/hubs/queue/negotiate?negotiateVersion=1`, { method: 'OPTIONS', headers: {
  Origin: 'https://app.example.test', 'Access-Control-Request-Method': 'POST',
  'Access-Control-Request-Headers': 'authorization,x-signalr-user-agent',
} });
assert.equal(hubPreflight.headers.get('access-control-allow-origin'), 'https://app.example.test');
const displayPreflight = await fetch(`${base}/api/display/pair`, { method: 'OPTIONS', headers: {
  Origin: 'https://app.example.test', 'Access-Control-Request-Method': 'POST', 'Access-Control-Request-Headers': 'content-type',
} });
assert.equal(displayPreflight.headers.get('access-control-allow-origin'), 'https://app.example.test');
const evilPreflight = await fetch(`${base}/api/auth/login`, { method: 'OPTIONS', headers: {
  Origin: 'https://evil.example', 'Access-Control-Request-Method': 'POST', 'Access-Control-Request-Headers': 'authorization,content-type',
} });
assert.equal(evilPreflight.headers.get('access-control-allow-origin'), null, 'disallowed CORS origin must not be allowed');
results.security = {
  csp, xContentTypeOptions: 'nosniff', xFrameOptions: 'DENY', hstsOnPlainHttp: false,
  hstsViaTrustedProxyHttps: true, corsAllowedOrigin: 'https://app.example.test', corsHubAllowed: true,
  corsDisplayAllowed: true, corsDisallowedOriginRejected: true,
};

// Demo disabled in Production
const demo = await api('POST', '/api/auth/demo', { body: { role: 'PlatformAdmin' }, expected: 404 });
assert.equal(demo.status, 404);
const adminLogin = await api('POST', '/api/auth/login', { body: { email: ADMIN_EMAIL, password: ADMIN_PASSWORD } });
adminToken = adminLogin.json.token; tokens.admin = adminToken;
assert.equal(adminLogin.json.user.roles[0], 'PlatformAdmin');
const me = await api('GET', '/api/me', { token: adminToken });
assert.equal(me.json.email, ADMIN_EMAIL);

// Admin setup: clinic, doctor, receptionist, schedule, sessions
const spec = await api('GET', '/api/public/specializations');
assert.ok(spec.json.length > 0, 'reference specializations missing');
const clinicResp = await api('POST', '/api/admin/clinics', { token: adminToken, body: { name: 'Stage1 Pilot Clinic', address: 'Cairo Test Address', phone: '01000000100' } });
created.clinicId = clinicResp.json.id;
const doctorResp = await api('POST', '/api/admin/doctors', { token: adminToken, body: {
  fullName: 'Dr Stage One', email: DOCTOR_EMAIL, phone: PHONE_DOCTOR, password: DOCTOR_PASSWORD,
  specializationId: spec.json[0].id, subtitle: 'Pilot Consultant', clinicId: created.clinicId, price: 250, durationMinutes: 30,
} });
created.doctorId = doctorResp.json.doctorId;
const receptionResp = await api('POST', '/api/admin/receptionists', { token: adminToken, body: {
  fullName: 'Reception Stage One', email: RECEPTION_EMAIL, phone: PHONE_RECEPTION, password: RECEPTION_PASSWORD, clinicId: created.clinicId,
} });
assert.equal(receptionResp.status, 200);
const today = cairoToday();
const dow = new Date(`${today}T00:00:00Z`).getUTCDay();
// Replace the default schedules auto-created on assignment with explicit admin schedules.
probe = new DatabaseSync(dbPath);
const defaultScheduleIds = probe.prepare('SELECT ScheduleID FROM DoctorSchedules WHERE DoctorID = ? AND IsActive = 1').all(created.doctorId).map((r) => r.ScheduleID);
probe.close();
assert.ok(defaultScheduleIds.length > 0, 'expected default schedule rows on new doctor');
for (const sid of defaultScheduleIds) await api('DELETE', `/api/admin/schedules/${sid}`, { token: adminToken });
// Recurring weekday schedules for every day except today (today is a late explicit session below).
for (let d = 0; d < 7; d++) {
  if (d === dow) continue;
  const scheduleResp = await api('POST', '/api/admin/schedules', { token: adminToken, body: {
    doctorID: created.doctorId, clinicID: created.clinicId, dayOfWeek: d,
    startTime: '09:00', endTime: '21:00', slotDurationMinutes: 30, maxPatients: 20,
  } });
  assert.ok(scheduleResp.json.sync, 'schedule sync result missing');
}
await api('POST', '/api/admin/sessions/sync', { token: adminToken, body: {} });

// Select a valid test session window cleanly regardless of Cairo time of day:
// - Before 23:00 Cairo, create a late session today and book a future slot in it.
// - Late at night (no future slot left today), create the same-day session window used for
//   check-in/queue, book through the real booking API into tomorrow's scheduled session, then
//   move only that disposable appointment row to today's session so queue flows stay testable.
const nowMin = cairoNowMinutes();
const pad = (n) => String(n).padStart(2, '0');
let slotStart = Math.ceil((nowMin + 7) / 30) * 30;
let bookingSessionId;
let bookingStartMinutes;
let lateNightShift = false;
if (slotStart <= 23 * 60) {
  const sessionStartLabel = `${pad(Math.floor(slotStart / 60))}:${pad(slotStart % 60)}`;
  const lateSession = await api('POST', '/api/admin/sessions', { token: adminToken, body: {
    doctorId: created.doctorId, clinicId: created.clinicId, date: today,
    startTime: sessionStartLabel, endTime: '23:59', maxPatients: 10,
  } });
  created.sessionId = lateSession.json.sessionId;
  bookingSessionId = created.sessionId;
  bookingStartMinutes = slotStart;
} else {
  lateNightShift = true;
  const todaySession = await api('POST', '/api/admin/sessions', { token: adminToken, body: {
    doctorId: created.doctorId, clinicId: created.clinicId, date: today,
    startTime: '00:00', endTime: '23:59', maxPatients: 10,
  } });
  created.sessionId = todaySession.json.sessionId;
  const avail = await api('GET', `/api/public/availability?doctorId=${created.doctorId}&clinicId=${created.clinicId}`);
  const futureSession = avail.json.sessions.find((s) => s.date > today &&
    (s.capacity === null || s.bookedCount < s.capacity));
  assert.ok(futureSession, 'no future scheduled session available for late-night booking');
  bookingSessionId = futureSession.sessionId;
  bookingStartMinutes = futureSession.startMinutes;
  slotStart = 9 * 60;
}
assert.ok(created.sessionId > 0 && bookingSessionId > 0);
results.e2e.sessionWindow = { todaySessionId: created.sessionId, bookingSessionId,
  bookingStartMinutes, lateNightShift };

// Patient registration + cash booking + online payment rejection
const reg = await api('POST', '/api/auth/register', { body: {
  fullName: 'Patient Stage One', email: PATIENT_EMAIL, phone: PHONE_PATIENT, password: PATIENT_PASSWORD,
} });
patientToken = reg.json.token; tokens.patientOld = patientToken;
assert.equal(reg.json.user.roles[0], 'Patient');
const profiles = await api('GET', '/api/patients/mine', { token: patientToken });
assert.equal(profiles.json.length, 1);
created.patientId = profiles.json[0].id;
const bookCash = await api('POST', '/api/appointments', { token: patientToken, body: {
  sessionId: bookingSessionId, startMinutes: bookingStartMinutes, patientId: created.patientId, paymentMethod: 'Cash', visitReason: 'Stage1 cash booking', idempotencyKey: randomUUID(),
} });
created.appointmentId = bookCash.json.id;
assert.ok(created.appointmentId > 0);
if (lateNightShift) {
  probe = new DatabaseSync(dbPath);
  probe.prepare(`UPDATE Appointments SET SessionID = ?, AppointmentDate = ?, AppointmentTime = ? WHERE AppointmentID = ?`)
    .run(created.sessionId, today, '09:00:00', created.appointmentId);
  probe.close();
}
const onlineBook = await api('POST', '/api/appointments', { token: patientToken, body: {
  sessionId: bookingSessionId, startMinutes: bookingStartMinutes + 30, patientId: created.patientId, paymentMethod: 'Online', idempotencyKey: randomUUID(),
}, expected: 503 });
assert.equal(onlineBook.json.error, 'online_payments_disabled');
const payOnline = await api('POST', `/api/appointments/${created.appointmentId}/pay-online`, { token: patientToken, body: { idempotencyKey: 'stage1-online-attempt' }, expected: 503 });
assert.equal(payOnline.json.error, 'online_payments_disabled');
results.e2e.onlineCheckoutDisabled = { book: onlineBook.status, payOnline: payOnline.status, error: 'online_payments_disabled' };

// Staff logins. Admin-created staff have MustChangePassword=true: the first
// login may only call /api/me, change-password, and logout until changed.
async function staffLogin(email, password, newPassword) {
  const login = await api('POST', '/api/auth/login', { body: { email, password } });
  let token = login.json.token;
  let cookie = login.headers.get('set-cookie');
  if (login.json.user?.mustChangePassword) {
    const changed = await api('POST', '/api/auth/change-password',
      { token, body: { currentPassword: password, newPassword } });
    token = changed.json.token ?? token;
    cookie = changed.headers.get('set-cookie') ?? cookie;
  }
  return { token, cookie };
}
const doctorAuth = await staffLogin(DOCTOR_EMAIL, DOCTOR_PASSWORD, DOCTOR_NEW_PASSWORD);
const receptionAuth = await staffLogin(RECEPTION_EMAIL, RECEPTION_PASSWORD, RECEPTION_NEW_PASSWORD);
doctorToken = doctorAuth.token;
receptionToken = receptionAuth.token;
tokens.doctor = doctorToken; tokens.reception = receptionToken;

// Loopback email receipt for the booking
const bookingEmail = await waitEmail((m) => m.decoded.includes('patient.stage1@clinic.test') && m.decoded.includes('تم تأكيد الحجز'), 'booking email');
assert.ok(bookingEmail.raw.toLowerCase().includes('multipart/alternative'));
assert.ok(bookingEmail.decoded.includes('dir="rtl"'));
results.email.bookingReceipt = { received: true, to: PATIENT_EMAIL, multipart: true, arabicRtl: true };

// Receptionist check-in, queue, SignalR, estimate, /display pairing/live/revocation
const checkedIn = await api('POST', `/api/appointments/${created.appointmentId}/status`, { token: receptionToken, body: { status: 'CheckedIn' } });
assert.equal(checkedIn.json.status, 'CheckedIn');
const ticket = checkedIn.json.ticketNumber;
const entryId = checkedIn.json.queueEntryId;
assert.ok(ticket > 0 && entryId > 0);
const patientQueueBefore = await api('GET', `/api/queues/appointments/${created.appointmentId}`, { token: patientToken });
assert.equal(patientQueueBefore.json.ticketNumber, ticket);
assert.ok(patientQueueBefore.json.waitEstimate, 'wait estimate missing');
results.e2e.queue = { ticket, entryId, waitEstimate: patientQueueBefore.json.waitEstimate };

const pairing = await api('POST', `/api/queues/sessions/${created.sessionId}/display-pairing`, { token: receptionToken, body: { label: 'Stage1 TV', roomLabel: 'Room 1' } });
created.deviceId = pairing.json.deviceId;
created.pairingCode = pairing.json.code;
const paired = await api('POST', '/api/display/pair', { body: { code: pairing.json.code } });
created.displayToken = paired.json.token;
const displayCookie = paired.headers.get('set-cookie');
assert.equal(paired.json.sessionId, created.sessionId);
const snapBefore = await api('GET', '/api/display/snapshot', { token: created.displayToken });
assert.equal(snapBefore.json.sessionId, created.sessionId);

const staffHub = await openHub(receptionToken, base, receptionAuth.cookie);
const displayHub = await openHub(created.displayToken, base, displayCookie);
try {
  const staffSub = await staffHub.invoke('SubscribeSession', [created.sessionId]);
  assert.ok(staffSub && typeof staffSub === 'object');
  const displaySub = await displayHub.invoke('SubscribeDisplay', [created.sessionId]);
  assert.equal(displaySub.sessionId, created.sessionId);

  const staffMark = staffHub.events.length;
  const displayMark = displayHub.events.length;
  const called = await api('POST', `/api/queues/sessions/${created.sessionId}/call-next`, { token: receptionToken, body: {} });
  assert.equal(called.json.ticketNumber, ticket);
  const staffUpdate = await staffHub.waitForEvent('staffQueueUpdated', 8000, staffMark);
  const displayUpdate = await displayHub.waitForEvent('displayQueueUpdated', 8000, displayMark);
  assert.ok(JSON.stringify(staffUpdate).includes(String(ticket)), 'staff SignalR update missing ticket');
  assert.equal(displayUpdate.arguments[0].currentTicketNumber, ticket);

  const snapCalled = await api('GET', '/api/display/snapshot', { token: created.displayToken });
  assert.equal(snapCalled.json.currentTicketNumber, ticket);
  assert.equal(snapCalled.json.currentEntryStatus, 'Called');
  results.e2e.display = { paired: true, liveUpdated: true, currentTicket: ticket, revokedLater: false };

  // Doctor workspace: draft -> finalize -> addendum, case, follow-up recommendation + real-slot booking
  const draft = await api('PUT', `/api/doctor-workspace/appointments/${created.appointmentId}/note`, { token: doctorToken, body: { body: NOTE, version: 0 } });
  assert.equal(draft.json.version, 1);
  const finalized = await api('POST', `/api/doctor-workspace/appointments/${created.appointmentId}/note/finalize`, { token: doctorToken, body: { version: draft.json.version } });
  assert.equal(finalized.json.status, 'Finalized');
  const addendum = await api('POST', `/api/doctor-workspace/appointments/${created.appointmentId}/note/addenda`, { token: doctorToken, body: { body: ADDENDUM } });
  assert.ok(addendum.json.addendumId > 0);
  const caseRow = await api('POST', '/api/doctor-workspace/cases', { token: doctorToken, body: { appointmentId: created.appointmentId, label: CASE_LABEL } });
  assert.ok(caseRow.json.caseId > 0);
  const dueDate = cairoDatePlus(3);
  const followUp = await api('POST', '/api/doctor-workspace/follow-ups', { token: doctorToken, body: {
    appointmentId: created.appointmentId, caseId: caseRow.json.caseId,
    dueAtUtc: cairoWallToUtcIso(dueDate, 10, 0), plan: FOLLOW_PLAN,
  } });
  assert.equal(followUp.json.status, 'NeedsScheduling');
  const sessions = await api('GET', '/api/sessions', { token: doctorToken });
  const dueSession = sessions.json.find((s) => s.doctorId === created.doctorId && s.clinicId === created.clinicId && s.date === dueDate);
  assert.ok(dueSession, 'follow-up due-date session not found');
  const bookedFollow = await api('POST', `/api/doctor-workspace/follow-ups/${followUp.json.id}/book`, { token: doctorToken, body: { sessionId: dueSession.sessionId, startMinutes: 10 * 60 } });
  assert.equal(bookedFollow.json.status, 'Scheduled');
  assert.ok(bookedFollow.json.bookedAppointmentId > 0);
  results.e2e.doctorWorkspace = { noteFinalized: true, addendumAdded: true, caseCreated: true,
    followUpScheduled: true, bookedAppointmentId: bookedFollow.json.bookedAppointmentId };

  // Round 7B: longitudinal case thread, milestones, privacy-safe handoffs and closed-loop reconciliation.
  const caseId = caseRow.json.caseId;
  const timelineForLink = await api('GET', `/api/doctor-workspace/patients/${created.patientId}/timeline`, { token: doctorToken });
  const noteId = timelineForLink.json.notes[0].noteId;
  const linkedNote = await api('POST', `/api/doctor-workspace/cases/${caseId}/links/notes`, { token: doctorToken, body: { noteId } });
  assert.equal(linkedNote.json.linked, true);
  const caseDetailInitial = await api('GET', `/api/doctor-workspace/cases/${caseId}`, { token: doctorToken });
  const caseVersion = caseDetailInitial.json.header.version;
  const updatedCase = await api('PUT', `/api/doctor-workspace/cases/${caseId}`, { token: doctorToken, body: {
    version: caseVersion, title: CASE_LABEL, priority: 'PriorityFollowUp', summary: CASE_SUMMARY,
    ongoingPlan: `خطة العمل ${CASE_SUMMARY}`, status: 'Monitoring',
  } });
  assert.equal(updatedCase.json.priority, 'PriorityFollowUp');
  assert.equal(updatedCase.json.status, 'Monitoring');
  const staleCase = await api('PUT', `/api/doctor-workspace/cases/${caseId}`, { token: doctorToken, body: {
    version: caseVersion, title: CASE_LABEL, priority: 'Routine', summary: '', ongoingPlan: '', status: 'Open',
  }, expected: 409 });
  assert.equal(staleCase.json.error, 'case_version_conflict');
  const milestone1 = await api('POST', `/api/doctor-workspace/cases/${caseId}/milestones`, { token: doctorToken, body: {
    title: MILESTONE_TITLE, description: `وصف ${CASE_SUMMARY}`, targetDate: cairoDatePlus(2), linkedAppointmentId: created.appointmentId,
  } });
  assert.equal(milestone1.json.status, 'Pending');
  const milestone2 = await api('POST', `/api/doctor-workspace/cases/${caseId}/milestones`, { token: doctorToken, body: {
    title: `${MILESTONE_TITLE} 2`, targetDate: cairoDatePlus(1),
  } });
  const milestone3 = await api('POST', `/api/doctor-workspace/cases/${caseId}/milestones`, { token: doctorToken, body: {
    title: `${MILESTONE_TITLE} 3`, targetDate: cairoDatePlus(3),
  } });
  const cancelledMilestone = await api('PUT',
    `/api/doctor-workspace/cases/${caseId}/milestones/${milestone3.json.milestoneId}`,
    { token: doctorToken, body: { status: 'Cancelled' } });
  assert.equal(cancelledMilestone.json.status, 'Cancelled');
  const casesList = await api('GET',
    `/api/doctor-workspace/cases?clinicId=${created.clinicId}&status=AttentionRequired&priority=PriorityFollowUp&q=Patient`,
    { token: doctorToken });
  assert.ok(casesList.json.items.some((c) => c.caseId === caseId), 'worklist filter did not return case');
  const brief = await api('GET', `/api/doctor-workspace/patients/${created.patientId}/brief`, { token: doctorToken });
  assert.ok(brief.json.activeCases.some((c) => c.caseId === caseId), 'pre-visit brief missing active case');
  assert.ok(brief.json.pendingMilestones.some((m) => m.milestoneId === milestone1.json.milestoneId), 'pre-visit brief missing milestone');
  assert.equal(brief.json.lastFinalizedNote?.noteId, noteId, 'pre-visit brief missing last finalized note');
  const presets = await api('GET', '/api/doctor-workspace/follow-ups/presets', { token: doctorToken });
  assert.deepEqual(presets.json.presets.map((p) => p.key), ['plus3d', 'plus1w', 'plus2w', 'plus1m', 'plus3m']);

  const recFollow = await api('POST', '/api/doctor-workspace/follow-ups', { token: doctorToken, body: {
    appointmentId: created.appointmentId, caseId,
    dueAtUtc: cairoWallToUtcIso(cairoDatePlus(2), 10, 0), plan: FOLLOW_PLAN,
  } });
  assert.equal(recFollow.json.status, 'NeedsScheduling');
  const followId = recFollow.json.id;
  const doctorSlots = await api('GET', `/api/doctor-workspace/follow-ups/${followId}/slots?days=21`, { token: doctorToken });
  assert.ok(doctorSlots.json.slots.length > 0, 'doctor follow-up slot preview empty');

  // Receptionist sees scheduling identifiers only (no case/text markers) and books a real slot.
  const receptionQueue = await api('GET', '/api/reception/follow-ups', { token: receptionToken });
  const receptionRow = receptionQueue.json.find((r) => r.followUpId === followId);
  assert.ok(receptionRow, 'reception follow-up queue missing recommendation');
  assert.deepEqual(Object.keys(receptionRow).sort(),
    ['clinicId', 'doctorId', 'doctorName', 'followUpId', 'linkedAppointmentId', 'patientId', 'patientName', 'patientPhone', 'recommendedAtUtc', 'status'].sort());
  const receptionSlots = await api('GET', `/api/reception/follow-ups/${followId}/slots?days=21`, { token: receptionToken });
  assert.ok(receptionSlots.json.slots.length > 0, 'reception slot preview empty');
  const rSlot = receptionSlots.json.slots[0];
  const receptionBooked = await api('POST', `/api/reception/follow-ups/${followId}/book`, {
    token: receptionToken, body: { sessionId: rSlot.sessionId, startMinutes: rSlot.startMinutes },
  });
  assert.equal(receptionBooked.json.status, 'Scheduled');
  const cancelledLinked = receptionBooked.json.linkedAppointmentId;
  const cancelAppt = await api('POST', `/api/appointments/${cancelledLinked}/status`, {
    token: receptionToken, body: { status: 'Cancelled' },
  });
  assert.equal(cancelAppt.json.status, 'Cancelled');
  const caseAfterCancel = await api('GET', `/api/doctor-workspace/cases/${caseId}`, { token: doctorToken });
  const reconciled = caseAfterCancel.json.followUps.find((f) => f.id === followId);
  assert.equal(reconciled.status, 'NeedsRescheduling', 'cancelled appointment did not reconcile follow-up');
  assert.equal(reconciled.lastMissedAppointmentId, cancelledLinked);
  assert.equal(reconciled.lastMissedKind, 'Cancelled');
  const attentionAfterCancel = await api('GET', '/api/doctor-workspace/cases?status=AttentionRequired', { token: doctorToken });
  assert.ok(attentionAfterCancel.json.items.some((c) => c.caseId === caseId && c.hasMissedFollowUp));

  // Patient sees only minimal scheduling metadata and self-books with double-book protection.
  const patientList = await api('GET', '/api/patients/me/follow-ups', { token: patientToken });
  const pRow = patientList.json.find((f) => f.followUpId === followId);
  assert.ok(pRow, 'patient follow-up card missing');
  assert.equal(pRow.status, 'NeedsRescheduling');
  assert.deepEqual(Object.keys(pRow).sort(),
    ['clinicId', 'clinicName', 'doctorId', 'doctorName', 'followUpId', 'linkedAppointmentId', 'recommendedAtUtc', 'status'].sort());
  const pSlots = await api('GET', `/api/patients/me/follow-ups/${followId}/slots?days=21`, { token: patientToken });
  assert.ok(pSlots.json.slots.length > 0, 'patient slot preview empty');
  const pSlot = pSlots.json.slots[0];
  const pBook = await api('POST', `/api/patients/me/follow-ups/${followId}/book`, {
    token: patientToken, body: { sessionId: pSlot.sessionId, startMinutes: pSlot.startMinutes },
  });
  assert.equal(pBook.json.status, 'Scheduled');
  const doubleBook = await api('POST', `/api/patients/me/follow-ups/${followId}/book`, {
    token: patientToken, body: { sessionId: pSlot.sessionId, startMinutes: pSlot.startMinutes }, expected: 409,
  });
  assert.ok(['follow_up_not_schedulable', 'appointment_slot_conflict'].includes(doubleBook.json.error));

  // Complete the booked follow-up appointment, fulfill it and chain the next follow-up.
  probe = new DatabaseSync(dbPath);
  probe.prepare('UPDATE Appointments SET BookingStatusID = 5 WHERE AppointmentID = ?').run(pBook.json.linkedAppointmentId);
  probe.close();
  const fulfilled = await api('POST', `/api/doctor-workspace/follow-ups/${followId}/fulfill`, { token: doctorToken, body: {
    nextDueAtUtc: cairoWallToUtcIso(cairoDatePlus(14), 10, 0), nextPlan: `${FOLLOW_PLAN} next`,
  } });
  assert.equal(fulfilled.json.followUp.status, 'Completed');
  assert.equal(fulfilled.json.nextFollowUp.status, 'NeedsScheduling');
  const nextFollowId = fulfilled.json.nextFollowUp.id;
  const nextSlots = await api('GET', `/api/doctor-workspace/follow-ups/${nextFollowId}/slots?days=21`, { token: doctorToken });
  assert.ok(nextSlots.json.slots.length > 0, 'next follow-up slot preview empty');
  const nextSlot = nextSlots.json.slots[0];
  const nextBooked = await api('POST', `/api/doctor-workspace/follow-ups/${nextFollowId}/book`, {
    token: doctorToken, body: { sessionId: nextSlot.sessionId, startMinutes: nextSlot.startMinutes },
  });
  const missedAppt = nextBooked.json.bookedAppointmentId;
  probe = new DatabaseSync(dbPath);
  probe.prepare('UPDATE Appointments SET AppointmentDate = ? WHERE AppointmentID = ?').run(cairoDatePlus(-1), missedAppt);
  probe.close();
  const noShow = await api('POST', `/api/appointments/${missedAppt}/status`, {
    token: receptionToken, body: { status: 'NoShow' },
  });
  assert.equal(noShow.json.status, 'NoShow');
  const caseAfterNoShow = await api('GET', `/api/doctor-workspace/cases/${caseId}`, { token: doctorToken });
  const missedFollow = caseAfterNoShow.json.followUps.find((f) => f.id === nextFollowId);
  assert.equal(missedFollow.status, 'MissedAppointment', 'no-show did not reconcile follow-up');
  assert.equal(missedFollow.lastMissedKind, 'NoShow');
  results.e2e.caseManagement = { worklistFilters: true, caseUpdateConcurrency: true, milestoneCancelled: true,
    brief: true, presets: 5, receptionBooked: true, cancelReconciled: true, patientBooked: true,
    doubleBookRejected: doubleBook.json.error, fulfilledChained: true, noShowReconciled: true };

  const timeline = await api('GET', `/api/doctor-workspace/patients/${created.patientId}/timeline`, { token: doctorToken });
  for (const marker of MARKERS.filter((m) => !MILESTONE_TITLE.startsWith(m))) {
    assert.ok(timeline.text.includes(marker), `authorized doctor timeline missing ${marker}`);
  }
  // The treating doctor's own overview intentionally lists authorized open case labels / follow-up plans,
  // but must never contain clinical note or addendum bodies.
  const overview = await api('GET', '/api/doctor-workspace/overview', { token: doctorToken });
  for (const marker of MARKERS.slice(0, 2)) assert.ok(!overview.text.includes(marker), `overview leaked ${marker}`);

  // Doctor starts and completes consultation; queue + display receive live updates.
  const staffMark2 = staffHub.events.length;
  const displayMark2 = displayHub.events.length;
  const started = await api('POST', `/api/appointments/${created.appointmentId}/status`, { token: doctorToken, body: { status: 'InConsultation' } });
  assert.equal(started.status, 200);
  await staffHub.waitForEvent('staffQueueUpdated', 8000, staffMark2);
  await displayHub.waitForEvent('displayQueueUpdated', 8000, displayMark2);
  const completed = await api('POST', `/api/appointments/${created.appointmentId}/status`, { token: doctorToken, body: { status: 'Completed' } });
  assert.equal(completed.status, 200);
  const patientQueueAfter = await api('GET', `/api/queues/appointments/${created.appointmentId}`, { token: patientToken });
  assert.equal(patientQueueAfter.json.status, 'Completed');

  // Visit wrap-up completes a milestone and chains the next follow-up recommendation.
  const wrapUp = await api('POST', `/api/doctor-workspace/appointments/${created.appointmentId}/wrap-up`, { token: doctorToken, body: {
    caseId, completeMilestoneIds: [milestone2.json.milestoneId],
    nextFollowUpDueAtUtc: cairoWallToUtcIso(cairoDatePlus(7), 10, 0), nextFollowUpPlan: `${FOLLOW_PLAN} wrap-up`,
  } });
  assert.equal(wrapUp.json.caseId, caseId);
  assert.ok(wrapUp.json.completedMilestoneIds.includes(milestone2.json.milestoneId));
  assert.equal(wrapUp.json.nextFollowUp.status, 'NeedsScheduling');

  // Close and reopen the case, then verify the unified timeline/history story.
  const beforeClose = await api('GET', `/api/doctor-workspace/cases/${caseId}`, { token: doctorToken });
  const closed = await api('POST', `/api/doctor-workspace/cases/${caseId}/close`, { token: doctorToken, body: {
    version: beforeClose.json.header.version, outcome: `Resolved ${CASE_LABEL} ${CASE_SUMMARY}`,
  } });
  assert.equal(closed.json.status, 'Closed');
  const reopened = await api('POST', `/api/doctor-workspace/cases/${caseId}/reopen`, { token: doctorToken, body: {
    version: closed.json.version, reason: `Recurrence ${CASE_SUMMARY}`,
  } });
  assert.equal(reopened.json.status, 'Open');
  assert.equal(reopened.json.reopenCount, 1);
  const finalCase = await api('GET', `/api/doctor-workspace/cases/${caseId}`, { token: doctorToken });
  assert.ok(finalCase.json.history.some((h) => h.eventType === 'Closed'));
  assert.ok(finalCase.json.history.some((h) => h.eventType === 'Reopened'));
  assert.ok(finalCase.json.timeline.some((i) => i.kind === 'Milestone' && i.milestoneId === milestone1.json.milestoneId));
  assert.ok(finalCase.json.timeline.some((i) => i.kind === 'Note' && i.noteId === noteId));
  assert.ok(finalCase.json.timeline.some((i) => i.kind === 'Addendum'));
  results.e2e.caseManagement.wrapUp = true;
  results.e2e.caseManagement.closedReopened = true;
  results.e2e.caseManagement.timeline = { items: finalCase.json.timeline.length, history: finalCase.json.history.length };
} finally {
  await staffHub.close();
  // Revoke display while its hub connection is still open to observe displayAccessRevoked.
  const revoke = await api('POST', `/api/queues/sessions/${created.sessionId}/displays/${created.deviceId}/revoke`, { token: receptionToken, body: {} });
  assert.equal(revoke.status, 200);
  try { await displayHub.waitForEvent('displayAccessRevoked', 5000); } catch { /* verified below by snapshot denial too */ }
  await displayHub.close();
}
const revokedSnapshot = await api('GET', '/api/display/snapshot', { token: created.displayToken, expected: 401 });
assert.equal(revokedSnapshot.status, 401);
results.e2e.display.revokedLater = true;
results.e2e.display.revocationDeniedSnapshot = true;

// Reception collects cash
const paid = await api('POST', `/api/appointments/${created.appointmentId}/pay`, { token: receptionToken, body: {} });
assert.ok(paid.status === 200, 'cash collection failed');
const afterPay = await api('GET', '/api/appointments', { token: patientToken });
const apptRow = afterPay.json.find((a) => a.id === created.appointmentId);
assert.ok(apptRow, 'patient appointment missing after payment');
results.e2e.cashCollection = { paid: true, appointmentId: created.appointmentId };

// Password reset through loopback SMTP, single-use token
const forgot = await api('POST', '/api/auth/forgot-password', { body: { email: PATIENT_EMAIL } });
assert.equal(forgot.json.ok, true);
const resetEmail = await waitEmail((m) => m.decoded.includes(PATIENT_EMAIL) && m.decoded.includes('reset-password#token='), 'password reset email');
const resetToken = /reset-password#token=([A-Za-z0-9_\-.%]+)/.exec(resetEmail.decoded)?.[1];
assert.ok(resetToken && resetToken.length > 30);
assert.ok(resetEmail.decoded.includes('https://app.example.test/reset-password#token='), 'reset URL must use trusted HTTPS base');
const reset = await api('POST', '/api/auth/reset-password', { body: { token: resetToken, newPassword: PATIENT_NEW_PASSWORD } });
assert.equal(reset.json.ok, true);
const reuse = await api('POST', '/api/auth/reset-password', { body: { token: resetToken, newPassword: REUSE_PASSWORD }, expected: 400 });
assert.equal(reuse.status, 400);
const oldLogin = await api('POST', '/api/auth/login', { body: { email: PATIENT_EMAIL, password: PATIENT_PASSWORD }, expected: 401 });
const newLogin = await api('POST', '/api/auth/login', { body: { email: PATIENT_EMAIL, password: PATIENT_NEW_PASSWORD } });
patientToken = newLogin.json.token; tokens.patientNew = patientToken;
results.email.passwordReset = { received: true, trustedHttpsUrl: true, singleUse: true, oldPasswordRejected: true, newLoginOk: true };

// Cash payment receipt email arrives too
const paymentEmail = await waitEmail((m) => m.decoded.includes('تم استلام الدفع'), 'cash payment email');
assert.ok(paymentEmail.decoded.includes('dir="rtl"'));
results.email.cashReceipt = { received: true, arabicRtl: true };

// Audit, reporting, payments
const auditApi = await api('GET', '/api/admin/audit-logs?pageSize=100', { token: adminToken });
assert.ok(auditApi.json.total > 0);
const reports = await api('GET', '/api/admin/reports', { token: adminToken });
assert.ok(reports.json.totalAppointments >= 2, 'reports did not count appointments');
assert.ok(reports.json.cashCollected >= 250, 'reports cashCollected missing cash payment');
assert.ok(reports.json.onlineDeposits === 0, 'online deposits must be zero in cash-only pilot');
const payments = await api('GET', '/api/admin/payments', { token: adminToken });
const paymentList = Array.isArray(payments.json) ? payments.json : payments.json.payments ?? payments.json.items ?? payments.json.rows ?? [];
assert.ok(paymentList.length >= 1, 'payment ledger missing cash payment');
assert.ok(JSON.stringify(paymentList).includes('Cash'), 'payment ledger missing Cash method');

probe = new DatabaseSync(dbPath);
const dbAudit = probe.prepare('SELECT Action, EntityType, EntityId, DetailsJson, ActorRole FROM AuditLogs').all();
const dbAuditText = JSON.stringify(dbAudit);
const actions = new Set(dbAudit.map((r) => r.Action));
for (const action of ['admin.bootstrapped', 'appointment.created', 'appointment.checked_in', 'queue.patient_called',
  'queue.consultation_started', 'queue.consultation_completed', 'queue.display_pairing_created', 'queue.display_paired',
  'queue.display_revoked', 'clinical_note.created', 'clinical_note.finalized', 'clinical_note.addendum_added',
  'care_case.created', 'care_case.updated', 'care_case.closed', 'care_case.reopened',
  'care_case.milestone_created', 'care_case.milestone_changed', 'care_case.linked',
  'follow_up.created', 'follow_up.booked', 'follow_up.reconciled', 'follow_up.fulfilled', 'payment.cash_confirmed',
  'auth.password_reset_requested', 'auth.password_reset']) {
  assert.ok(actions.has(action), `missing audit action ${action}`);
}
const dbPayments = probe.prepare('SELECT p.Amount, p.PaymentStatusID, pm.MethodName FROM Payments p JOIN PaymentMethods pm ON pm.PaymentMethodID = p.PaymentMethodID WHERE p.AppointmentID = ?').all(created.appointmentId);
assert.ok(dbPayments.some((p) => p.MethodName === 'Cash' && p.PaymentStatusID === 2 && Number(p.Amount) === 250), `cash payment row not verified: ${JSON.stringify(dbPayments)}`);
const dbFollows = probe.prepare('SELECT Id, Status, BookedAppointmentId FROM CareFollowUps').all();
assert.ok(dbFollows.some((f) => f.Status === 'Scheduled' && f.BookedAppointmentId > 0), 'no scheduled follow-up row');
assert.ok(dbFollows.some((f) => f.Status === 'Completed'), 'no completed follow-up row');
assert.ok(dbFollows.some((f) => f.Status === 'MissedAppointment'), 'no missed follow-up row');
const dbRound7b = {
  cases: probe.prepare('SELECT COUNT(*) AS n FROM CareCases').get().n,
  milestones: probe.prepare('SELECT COUNT(*) AS n FROM CareCaseMilestones').get().n,
  histories: probe.prepare('SELECT COUNT(*) AS n FROM CareCaseHistories').get().n,
  encounterLinks: probe.prepare('SELECT COUNT(*) AS n FROM CareCaseEncounterLinks').get().n,
  noteLinks: probe.prepare('SELECT COUNT(*) AS n FROM CareCaseNoteLinks').get().n,
  followUpEvents: probe.prepare('SELECT COUNT(*) AS n FROM CareFollowUpEvents').get().n,
};
assert.ok(dbRound7b.cases >= 1 && dbRound7b.milestones >= 3 && dbRound7b.histories >= 4 &&
  dbRound7b.encounterLinks >= 1 && dbRound7b.noteLinks >= 1 && dbRound7b.followUpEvents >= 3,
  `round 7b rows missing: ${JSON.stringify(dbRound7b)}`);
const dbQueueRow = probe.prepare('SELECT TicketNumber, Status FROM QueueEntries WHERE AppointmentId = ?').get(created.appointmentId);
assert.equal(dbQueueRow.Status, 'Completed');
const apptStatus = probe.prepare('SELECT BookingStatusID FROM Appointments WHERE AppointmentID = ?').get(created.appointmentId);
assert.equal(apptStatus.BookingStatusID, 5); // Completed
probe.close();
results.e2e.auditReporting = { auditTotal: auditApi.json.total, actionsVerified: 26,
  cashCollected: reports.json.cashCollected, onlineDeposits: reports.json.onlineDeposits, cashPaymentRowVerified: true,
  round7bRows: dbRound7b };

// Sanitized auth errors
const badLogin = await api('POST', '/api/auth/login', { body: { email: PATIENT_EMAIL, password: WRONG_PASSWORD }, expected: 401 });
const malformed = await api('POST', '/api/auth/login', { body: '{"email":', expected: 400 });
for (const r of [badLogin, malformed]) {
  for (const bad of ['Exception', 'StackTrace', '   at ', '.cs', 'SQLite', 'C:\\', '/backend/', 'C:\\Users']) {
    assert.ok(!r.text.includes(bad), `sanitized error leaked ${bad}`);
  }
}
results.e2e.sanitizedErrors = { invalidLogin: badLogin.status, malformedJson: malformed.status, noStackSqlOrPaths: true };

// Patient/reception views, queue snapshots, patient notifications, display snapshot marker scans
const leakViews = {};
for (const [label, route, token] of [
  ['staff queue', `/api/queues/sessions/${created.sessionId}`, receptionToken],
  ['patient queue', `/api/queues/appointments/${created.appointmentId}`, patientToken],
  ['patient appointments', '/api/appointments', patientToken],
  ['reception appointments', '/api/appointments', receptionToken],
  ['patient notifications', '/api/notifications', patientToken],
  ['display snapshot', '/api/display/snapshot', created.displayToken],
  ['reception follow-ups', '/api/reception/follow-ups', receptionToken],
  ['patient follow-ups', '/api/patients/me/follow-ups', patientToken],
  ['admin audit logs', '/api/admin/audit-logs?pageSize=100', adminToken],
]) {
  const r = await api('GET', route, { token, expected: [200, 401] });
  leakViews[label] = r.text;
  for (const marker of MARKERS) assert.ok(!r.text.includes(marker), `${label} leaked ${marker}`);
}
for (const marker of MARKERS) {
  assert.ok(!dbAuditText.includes(marker), `audit leaked ${marker}`);
  assert.ok(!smtp.messages.map(decodeMime).join('\n').includes(marker), `SMTP email leaked ${marker}`);
}
// Check stored SignalR events and host logs collected so far.
const hubEventsText = JSON.stringify([...staffEvents, ...displayEvents]);
for (const marker of MARKERS) assert.ok(!hubEventsText.includes(marker), `SignalR leaked ${marker}`);
results.e2e.markerLeakScan = { views: Object.keys(leakViews).length + 1, migrations: 0, passed: true };

// Host log redaction scan (main host) before stopping
let mainLogText = hostLogs.filter((l) => l.label === 'main').map((l) => l.stdout + l.stderr).join('\n');
const allSecrets = [...new Set([JWT_KEY, SMTP_PASSWORD, ADMIN_PASSWORD, DOCTOR_PASSWORD, DOCTOR_NEW_PASSWORD, RECEPTION_PASSWORD, RECEPTION_NEW_PASSWORD, REUSE_PASSWORD, RATE_PASSWORD, BACKUP_PASSPHRASE,
  PATIENT_PASSWORD, PATIENT_NEW_PASSWORD, WRONG_PASSWORD, RATE_WRONG_PASSWORD,
  tokens.admin, tokens.doctor, tokens.reception, tokens.patientOld, tokens.patientNew,
  created.displayToken, created.pairingCode, resetToken, ...MARKERS])].filter(Boolean);
function assertSafeHostLog(label, text) {
  for (const secret of allSecrets) {
    assert.ok(!text.includes(secret), `${label} log leaked a secret/marker`);
    assert.ok(!text.includes(encodeURIComponent(secret)), `${label} log leaked an encoded secret`);
  }
  for (const bad of ['access_token=', 'reset-password#token=', 'EHGEZLY_BOOTSTRAP_ADMIN_PASSWORD']) {
    assert.ok(!text.includes(bad), `${label} log leaked pattern ${bad}`);
  }
  return { leaked: 0, bytes: text.length };
}
results.logs.mainHost = { scannedSecrets: allSecrets.length, ...assertSafeHostLog('main host', mainLogText) };

await stopHost(main.child);
main = null;

// ---------------------------------------------------------------------------
// 4) Forwarded-header trust negative + auth rate limits on a second host
// ---------------------------------------------------------------------------
const rateHost = await startHost(productionEnv(dbPath, {
  ForwardedHeaders__KnownProxies__0: '203.0.113.9', // loopback is NOT trusted
  RateLimit__Auth__PermitLimit: '3', RateLimit__Auth__WindowSeconds: '300',
}), 'rate');
try {
  const spoofed = await fetch(`${base}/`, { headers: { 'X-Forwarded-Proto': 'https', 'X-Forwarded-For': '203.0.113.50' } });
  assert.ok(!spoofed.headers.get('strict-transport-security'), 'untrusted X-Forwarded-Proto must not activate HSTS');
  results.security.untrustedForwardedProtoIgnored = true;
  for (let i = 0; i < 3; i++) {
    await api('POST', '/api/auth/login', { body: { email: ADMIN_EMAIL, password: RATE_WRONG_PASSWORD }, expected: 401 });
  }
  const limited = await api('POST', '/api/auth/login', { body: { email: ADMIN_EMAIL, password: RATE_WRONG_PASSWORD }, expected: 429 });
  assert.equal(limited.json.error, 'rate_limited');
  const limitedRoutes = [];
  for (const [method, route, body] of [
    ['POST', '/api/auth/register', { fullName: 'Rate Test', email: 'rate@clinic.test', phone: '01000000099', password: RATE_PASSWORD }],
    ['POST', '/api/auth/forgot-password', { email: PATIENT_EMAIL }],
    ['POST', '/api/auth/reset-password', { token: 'invalid', newPassword: RATE_PASSWORD }],
    ['POST', '/api/display/pair', { code: 'ABCD-EFGH' }],
    ['POST', '/api/display/session', { code: 'ABCD-EFGH' }],
  ]) {
    const r = await api(method, route, { body, expected: 429 });
    assert.equal(r.json.error, 'rate_limited');
    limitedRoutes.push(route);
  }
  results.rateLimit = { permitLimit: 3, login429: true, limitedProtectedRoutes: limitedRoutes, retryAfterHeader: limited.headers.get('retry-after') !== null };
  const rateLogText = hostLogs.filter((l) => l.label === 'rate').map((l) => l.stdout + l.stderr).join('\n');
  assert.ok(!rateLogText.includes(RATE_WRONG_PASSWORD));
  assert.ok(!rateLogText.includes('access_token='));
  results.logs.rateHost = { leaked: 0, bytes: rateLogText.length };
} finally {
  await stopHost(rateHost.child);
}

probe = new DatabaseSync(dbPath);
const rateAudit = probe.prepare("SELECT COUNT(*) AS n FROM AuditLogs WHERE Action='auth.rate_limited'").get().n;
assert.ok(rateAudit > 0, 'rate limit audit row missing');
probe.close();
results.rateLimit.auditRows = rateAudit;

// Verify Data Protection key ring persisted in configured directory
const keyFiles = fs.readdirSync(keysDir).filter((f) => f.startsWith('key-') && f.endsWith('.xml'));
assert.ok(keyFiles.length > 0, 'Data Protection keys were not persisted to configured directory');
results.security.dataProtectionKeyFiles = keyFiles.length;

// ---------------------------------------------------------------------------
// 5) Browser CSP / RTL / LTR / overflow / cash-only UI checks (Playwright)
// ---------------------------------------------------------------------------
if (SKIP_BROWSER) {
  results.browser = { skipped: true, reason: '--skip-browser flag supplied' };
  console.log('SKIP browser checks: --skip-browser flag supplied');
} else {
  const browserHost = await startHost(productionEnv(dbPath), 'browser');
  try {
    results.browser = await runBrowserChecks();
    const browserLogText = hostLogs.filter((l) => l.label === 'browser').map((l) => l.stdout + l.stderr).join('\n');
    results.logs.browserHost = assertSafeHostLog('browser host', browserLogText);
  } finally {
    await stopHost(browserHost.child);
  }
}

// ---------------------------------------------------------------------------
// 6) WAL-safe backup, off-host copy, disposable restore drill (disposable paths only)
// ---------------------------------------------------------------------------
const powershellCmd = IS_WINDOWS ? 'powershell.exe'
  : (run('pwsh', ['-NoProfile', '-Command', '$PSVersionTable.PSVersion.Major']).status === 0 ? 'pwsh' : null);
if (SKIP_BACKUP || !powershellCmd) {
  const reason = SKIP_BACKUP ? '--skip-backup flag supplied'
    : `PowerShell backup scripts require Windows or pwsh; neither available on ${process.platform} — backup/off-host/restore checks SKIPPED, not verified`;
  results.backup = { skipped: true, reason };
  console.log(`SKIP backup checks: ${reason}`);
} else {
const backupEnv = { ...process.env, EHGEZLY_BACKUP_PASSPHRASE: BACKUP_PASSPHRASE };
const backupDir = path.join(tmpRoot, 'backups');
const offhostDir = path.join(tmpRoot, 'offhost');
fs.mkdirSync(backupDir, { recursive: true }); fs.mkdirSync(offhostDir, { recursive: true });
const localBackupRun = run(powershellCmd, ['-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', path.join(repo, 'scripts', 'backup-db.ps1'),
  '-Source', dbPath, '-BackupDir', backupDir, '-Keep', '3'], { cwd: repo, timeout: 60000, env: backupEnv });
assert.equal(localBackupRun.status, 0, `backup-db failed: ${localBackupRun.stdout}${localBackupRun.stderr}`);
const localBackups = fs.readdirSync(backupDir).filter((f) => f.endsWith('.db') || f.endsWith('.db.enc'));
assert.equal(localBackups.length, 1);
const offhostRun = run(powershellCmd, ['-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', path.join(repo, 'scripts', 'backup-offhost.ps1'),
  '-Database', dbPath, '-OffHostDirectory', offhostDir, '-Node', 'node'], { cwd: repo, timeout: 60000, env: backupEnv });
assert.equal(offhostRun.status, 0, `backup-offhost failed: ${offhostRun.stdout}${offhostRun.stderr}`);
const offhost = JSON.parse(offhostRun.stdout.trim().split(/\r?\n/).filter(Boolean).pop());
assert.equal(offhost.ok, true);
const restoreRun = run(powershellCmd, ['-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', path.join(repo, 'scripts', 'restore-drill.ps1'),
  '-Backup', offhost.offHostFile, '-ExpectedSha256', offhost.sha256, '-Node', 'node'], { cwd: repo, timeout: 60000, env: backupEnv });
assert.equal(restoreRun.status, 0, `restore-drill failed: ${restoreRun.stdout}${restoreRun.stderr}`);
const drill = JSON.parse(restoreRun.stdout.slice(restoreRun.stdout.indexOf('{')));
assert.equal(drill.ok, true);
assert.equal(drill.cleanedUp, true);
assert.equal(drill.migrationsOk, true);
assert.equal(drill.migrations.length, 9);
assert.equal(drill.integrity, 'ok');
assert.equal(drill.foreignKeyViolations, 0);
assert.equal(drill.round7aImmutability?.noteUpdateRejected, true);
assert.equal(drill.round7aImmutability?.noteDeleteRejected, true);
assert.equal(drill.round7aImmutability?.addendumUpdateRejected, true);
assert.equal(drill.round7aImmutability?.addendumDeleteRejected, true);
assert.equal(drill.round7bCaseManagement?.caseInserted, true);
assert.equal(drill.round7bCaseManagement?.defaultsRoutine, true);
assert.equal(drill.round7bCaseManagement?.defaultVersionOne, true);
assert.equal(drill.round7bCaseManagement?.milestonePending, true);
results.backup = {
  localWalSafeBackup: localBackups[0], offhostVerified: true, offhostSha256: offhost.sha256,
  restoreDrillOk: true, migrations: drill.migrations, migrationsOk: drill.migrationsOk,
  integrity: drill.integrity, fkViolations: drill.foreignKeyViolations, triggersOk: drill.triggersOk,
  round7aImmutability: drill.round7aImmutability, round7bCaseManagement: drill.round7bCaseManagement,
  cleanedUp: drill.cleanedUp,
};
}

// ---------------------------------------------------------------------------
// 7) Stop, verify no listener on port 5090, clean temp files, write summary doc
// ---------------------------------------------------------------------------
for (const child of [...hosts]) await stopHost(child);
await smtp.close();
const portClosed = await new Promise((resolve) => {
  const socket = net.connect(port, '127.0.0.1');
  socket.once('connect', () => { socket.destroy(); resolve(false); });
  socket.once('error', () => resolve(true));
});
assert.equal(portClosed, true, 'port 5090 still listening after host stop');

results.finishedAt = new Date().toISOString();
// Remove the disposable tree BEFORE recording/reporting cleanup, cross-platform,
// so tempRemoved in the report is the real outcome (not always false).
try { fs.rmSync(tmpRoot, { recursive: true, force: true }); } catch { /* recorded below */ }
results.cleanup = { port5090Closed: portClosed, hostsStopped: hosts.size === 0, tempRemoved: !fs.existsSync(tmpRoot) };
delete results.tempRoot;
if (WRITE_DOC) writeDocReport(results);
else console.log('Docs not overwritten (pass --write-doc to refresh docs/STAGE1_PRODUCTION_DRYRUN.md).');
console.log(JSON.stringify(results, null, 2));

// ---------------------------------------------------------------------------
// Helpers: SignalR raw WebSocket, browser, documentation writer
// ---------------------------------------------------------------------------
async function openHub(token, baseUrl, cookie = null) {
  // Cookie auth (ehgezly-auth / display session); access_token query strings
  // are no longer accepted by the hub. Bearer header is the non-browser fallback.
  const authHeaders = cookie
    ? { cookie: cookie.split(';')[0] }
    : { authorization: `Bearer ${token}` };
  const neg = await fetch(`${baseUrl}/hubs/queue/negotiate?negotiateVersion=1`, {
    method: 'POST', headers: authHeaders,
  });
  assert.ok(neg.ok, `SignalR negotiate failed: ${neg.status}`);
  const negJson = await neg.json();
  const id = negJson.connectionToken || negJson.connectionId;
  assert.ok(id, 'negotiate missing connection token');
  const url = `ws://127.0.0.1:${new URL(baseUrl).port}/hubs/queue?id=${encodeURIComponent(id)}`;
  const ws = new WebSocket(url, { headers: authHeaders });
  const events = [];
  const pending = new Map();
  let seq = 0;
  let handshakeDone;
  const handshake = new Promise((resolve, reject) => { handshakeDone = { resolve, reject }; });
  const bucket = token === created.displayToken ? displayEvents : staffEvents;
  const recordEvent = (target, args) => {
    const ev = { target, arguments: args };
    events.push(ev); bucket.push(ev);
    for (const [waiter, resolve] of waiters) {
      if (waiter.target === target) { waiters.delete(waiter); resolve(ev); }
    }
  };
  const waiters = new Map();
  ws.addEventListener('open', () => {
    ws.send(JSON.stringify({ protocol: 'json', version: 1 }) + '\x1e');
  });
  ws.addEventListener('message', (event) => {
    for (const part of String(event.data).split('\x1e')) {
      if (!part) continue;
      let msg;
      try { msg = JSON.parse(part); } catch { continue; }
      if (msg.type === undefined && msg.error === undefined) { handshakeDone.resolve(); continue; }
      if (msg.type === 3) {
        const p = pending.get(String(msg.invocationId));
        if (p) { pending.delete(String(msg.invocationId)); if (msg.error) p.reject(new Error(`Hub error ${msg.error}`)); else p.resolve(msg.result); }
      } else if (msg.type === 1) recordEvent(msg.target, msg.arguments ?? []);
      else if (msg.type === 7) { /* close */ }
    }
  });
  ws.addEventListener('error', () => { try { handshakeDone.reject(new Error('WebSocket error')); } catch { /* ignore */ } });
  ws.addEventListener('close', () => {
    for (const p of pending.values()) p.reject(new Error('WebSocket closed'));
    pending.clear();
  });
  await Promise.race([handshake, new Promise((_, reject) => setTimeout(() => reject(new Error('SignalR handshake timeout')), 8000))]);
  const waitForEvent = (target, timeout = 8000, fromIndex = 0) => {
    const existing = events.slice(fromIndex).find((e) => e.target === target);
    if (existing) return Promise.resolve(existing);
    return new Promise((resolve, reject) => {
      const waiter = { target };
      const timer = setTimeout(() => {
        waiters.delete(waiter);
        reject(new Error(`Timed out waiting for hub event ${target}`));
      }, timeout);
      waiters.set(waiter, (ev) => { clearTimeout(timer); resolve(ev); });
    });
  };
  return {
    events, waitForEvent,
    invoke(target, args) {
      const invocationId = String(++seq);
      return new Promise((resolve, reject) => {
        const timer = setTimeout(() => { pending.delete(invocationId); reject(new Error(`Hub invoke ${target} timeout`)); }, 8000);
        pending.set(invocationId, {
          resolve: (v) => { clearTimeout(timer); resolve(v); },
          reject: (e) => { clearTimeout(timer); reject(e); },
        });
        ws.send(JSON.stringify({ type: 1, invocationId, target, arguments: args }) + '\x1e');
      });
    },
    async close() { try { ws.close(); } catch { /* ignore */ } await new Promise((r) => setTimeout(r, 100)); },
  };
}

async function runBrowserChecks() {
  let playwright = null;
  const moduleCandidates = [
    process.env.PLAYWRIGHT_MODULE,
    'playwright',
    process.env.APPDATA && path.join(process.env.APPDATA, 'npm', 'node_modules', '@playwright', 'cli', 'node_modules', 'playwright'),
  ].filter(Boolean);
  for (const candidate of moduleCandidates) {
    try { playwright = require(candidate); break; } catch { /* try next */ }
  }
  if (!playwright) {
    const reason = `Playwright module not found on ${process.platform} (set PLAYWRIGHT_MODULE or install playwright) - browser checks SKIPPED, not verified`;
    console.log(`SKIP browser checks: ${reason}`);
    return { skipped: true, reason };
  }
  const browserRoots = [
    process.env.LOCALAPPDATA && path.join(process.env.LOCALAPPDATA, 'ms-playwright'),
    path.join(os.homedir(), '.cache', 'ms-playwright'),
    path.join(os.homedir(), 'Library', 'Caches', 'ms-playwright'),
  ].filter(Boolean);
  const exeRelatives = [
    path.join('chrome-win64', 'chrome.exe'),
    path.join('chrome-linux', 'chrome'),
    path.join('chrome-mac', 'Chromium.app', 'Contents', 'MacOS', 'Chromium'),
  ];
  let executablePath;
  for (const root of browserRoots) {
    if (!fs.existsSync(root)) continue;
    executablePath = fs.readdirSync(root)
      .filter((name) => /^chromium-\d+$/.test(name))
      .sort().reverse()
      .flatMap((name) => exeRelatives.map((rel) => path.join(root, name, rel)))
      .find((file) => fs.existsSync(file));
    if (executablePath) break;
  }
  let browser;
  try {
    browser = await playwright.chromium.launch({ headless: true, executablePath, args: ['--no-sandbox'] });
  } catch (e) {
    const reason = `Playwright Chromium launch failed on ${process.platform}: ${String(e.message || e).slice(0, 200)} - browser checks SKIPPED, not verified`;
    console.log(`SKIP browser checks: ${reason}`);
    return { skipped: true, reason };
  }
  const report = {
    consoleErrors: [], pageErrors: [], scenarios: [], expectedUnauthorizedProbes: [],
  };
  const overflowErrors = [];
  async function newTrackedPage(viewport, token = null) {
    const context = await browser.newContext({ viewport, locale: 'ar-EG' });
    const page = await context.newPage();
    page.on('console', (msg) => {
      if (msg.type() !== 'error' || msg.text().includes('favicon.ico')) return;
      const location = msg.location()?.url ?? '';
      // An unpaired /display intentionally probes GET /api/display/session and receives 401;
      // Chromium logs that expected resource status. Every other console error is a failure.
      if (msg.text().includes('401') && (location.includes('/api/display/session') || page.url().endsWith('/display'))) {
        report.expectedUnauthorizedProbes.push(msg.text());
        return;
      }
      report.consoleErrors.push(`${page.url()}: ${msg.text()}`);
    });
    page.on('pageerror', (err) => report.pageErrors.push(`${page.url()}: ${err.message}`));
    if (token) {
      // HttpOnly cookie auth: inject the session cookie; tokens are never
      // stored in localStorage/sessionStorage by the app.
      await context.addCookies([{ name: 'ehgezly-auth', value: token, url: base }]);
    }
    return { context, page };
  }
  async function checkDirAndOverflow(page, label, expectedDir) {
    await page.waitForLoadState('networkidle');
    await page.waitForTimeout(300);
    const state = await page.evaluate(() => ({
      dir: document.documentElement.dir, lang: document.documentElement.lang,
      scrollWidth: document.documentElement.scrollWidth, innerWidth: window.innerWidth,
      overflow: document.documentElement.scrollWidth > window.innerWidth + 1,
    }));
    assert.equal(state.dir, expectedDir, `${label}: dir expected ${expectedDir} got ${state.dir}`);
    if (state.overflow) overflowErrors.push(`${label}: scrollWidth ${state.scrollWidth} > ${state.innerWidth}`);
    report.scenarios.push({ label, dir: state.dir, lang: state.lang, overflow: state.overflow });
    return state;
  }
  try {
    // Public home Arabic/English + language toggle
    {
      const { context, page } = await newTrackedPage({ width: 1366, height: 800 });
      await page.goto(base + '/', { waitUntil: 'networkidle' });
      await checkDirAndOverflow(page, 'public-home-ar', 'rtl');
      await page.locator('.public-header button').filter({ hasText: /English|العربية/ }).first().click();
      await checkDirAndOverflow(page, 'public-home-en', 'ltr');
      await context.close();
    }
    // /display pairing screen Arabic/English
    {
      const { context, page } = await newTrackedPage({ width: 1366, height: 800 });
      await page.goto(base + '/display', { waitUntil: 'networkidle' });
      await page.locator('#tv-pair-code').waitFor({ state: 'visible', timeout: 8000 });
      await checkDirAndOverflow(page, 'display-pair-ar', 'rtl');
      await page.locator('.tv-controls button').first().click();
      await checkDirAndOverflow(page, 'display-pair-en', 'ltr');
      await context.close();
    }
    // Patient booking UI: cash-only in Arabic and English, no online option, no pay-now button on paid/cash appointment
    {
      const { context, page } = await newTrackedPage({ width: 1366, height: 800 }, patientToken);
      await page.goto(base + '/', { waitUntil: 'networkidle' });
      await checkDirAndOverflow(page, 'patient-dashboard-ar', 'rtl');
      const arMenu = page.locator('aside button.nav').filter({ hasText: 'ابحث عن طبيب' }).first();
      await arMenu.click();
      await page.waitForLoadState('networkidle');
      const bookBtnAr = page.locator('article.card.doctor button.btn').filter({ hasText: 'احجز الآن' }).first();
      await bookBtnAr.waitFor({ state: 'visible', timeout: 8000 });
      await bookBtnAr.click();
      const modal = page.locator('section.modal');
      await modal.waitFor({ state: 'visible', timeout: 8000 });
      await page.waitForFunction(() => document.querySelector('section.modal')?.textContent?.includes('الحجز النقدي في العيادة فقط متاح حالياً.') ?? false, null, { timeout: 10000 });
      const arModalText = await modal.innerText();
      assert.ok(arModalText.includes('الحجز النقدي في العيادة فقط متاح حالياً.'), 'Arabic cash-only hint missing in booking form');
      assert.ok(!arModalText.includes('الدفع أونلاين الآن'), 'Arabic online payment option must be hidden');
      await checkDirAndOverflow(page, 'patient-booking-ar', 'rtl');
      await page.locator('section.modal button.close').first().click();
      await modal.waitFor({ state: 'hidden', timeout: 5000 });
      await page.locator('aside button.nav').filter({ hasText: 'English' }).first().click();
      await checkDirAndOverflow(page, 'patient-dashboard-en', 'ltr');
      await page.locator('aside button.nav').filter({ hasText: 'Find a doctor' }).first().click();
      await page.waitForLoadState('networkidle');
      const bookBtnEn = page.locator('article.card.doctor button.btn').filter({ hasText: 'Book now' }).first();
      await bookBtnEn.waitFor({ state: 'visible', timeout: 8000 });
      await bookBtnEn.click();
      await modal.waitFor({ state: 'visible', timeout: 8000 });
      await page.waitForFunction(() => document.querySelector('section.modal')?.textContent?.includes('Cash payment at the clinic is currently the only available option.') ?? false, null, { timeout: 10000 });
      const enModalText = await modal.innerText();
      assert.ok(enModalText.includes('Cash payment at the clinic is currently the only available option.'), 'English cash-only hint missing in booking form');
      assert.ok(!enModalText.includes('Pay online now'), 'English online payment option must be hidden');
      await checkDirAndOverflow(page, 'patient-booking-en', 'ltr');
      await context.close();
    }
    // Admin dashboard Arabic/English desktop + mobile overflow
    {
      const { context, page } = await newTrackedPage({ width: 1366, height: 800 }, adminToken);
      await page.goto(base + '/', { waitUntil: 'networkidle' });
      await checkDirAndOverflow(page, 'admin-dashboard-ar', 'rtl');
      await page.waitForTimeout(500);
      await page.locator('aside button.nav').filter({ hasText: 'English' }).first().click();
      await checkDirAndOverflow(page, 'admin-dashboard-en', 'ltr');
      await page.setViewportSize({ width: 390, height: 844 });
      await page.waitForTimeout(300);
      const mobile = await page.evaluate(() => ({ scrollWidth: document.documentElement.scrollWidth, innerWidth: window.innerWidth }));
      report.scenarios.push({ label: 'admin-dashboard-en-mobile', scrollWidth: mobile.scrollWidth, innerWidth: mobile.innerWidth });
      if (mobile.scrollWidth > mobile.innerWidth + 1) overflowErrors.push(`admin-dashboard-en-mobile: ${mobile.scrollWidth} > ${mobile.innerWidth}`);
      await context.close();
    }
    // Round 7B: doctor case worklist + case thread, Arabic RTL and English LTR, desktop + mobile.
    {
      const { context, page } = await newTrackedPage({ width: 1366, height: 768 }, doctorToken);
      await page.goto(base + '/', { waitUntil: 'networkidle' });
      await checkDirAndOverflow(page, 'doctor-workspace-ar', 'rtl');
      await page.getByRole('tab', { name: 'الحالات النشطة وقائمة المتابعة' }).click();
      await page.waitForLoadState('networkidle');
      await checkDirAndOverflow(page, 'doctor-case-worklist-ar', 'rtl');
      const worklistText = await page.locator('.case-registry').innerText();
      assert.ok(worklistText.includes(CASE_LABEL), 'doctor case worklist missing case title');
      assert.ok(!worklistText.includes(MILESTONE_TITLE), 'worklist must not dump milestones before opening thread');
      await page.getByRole('tab', { name: 'اليوم وقائمة الانتظار' }).click();
      await page.waitForLoadState('networkidle');
      await page.setViewportSize({ width: 390, height: 844 });
      await page.waitForTimeout(300);
      const mobileAr = await page.evaluate(() => ({ scrollWidth: document.documentElement.scrollWidth, innerWidth: window.innerWidth }));
      report.scenarios.push({ label: 'doctor-workspace-ar-mobile', scrollWidth: mobileAr.scrollWidth, innerWidth: mobileAr.innerWidth });
      if (mobileAr.scrollWidth > mobileAr.innerWidth + 1) overflowErrors.push(`doctor-workspace-ar-mobile: ${mobileAr.scrollWidth} > ${mobileAr.innerWidth}`);
      await page.setViewportSize({ width: 1366, height: 768 });
      await page.locator('aside button.nav').filter({ hasText: 'English' }).first().click();
      await checkDirAndOverflow(page, 'doctor-workspace-en', 'ltr');
      await page.getByRole('tab', { name: 'Active cases & follow-up worklist' }).click();
      await page.waitForLoadState('networkidle');
      await checkDirAndOverflow(page, 'doctor-case-worklist-en', 'ltr');
      await page.getByRole('button', { name: 'Open case thread' }).first().click();
      await page.locator('.case-thread').waitFor({ state: 'visible', timeout: 8000 });
      await page.waitForFunction((title) => document.querySelector('.case-thread')?.textContent?.includes(title) ?? false,
        MILESTONE_TITLE, { timeout: 10000 });
      const threadText = await page.locator('.case-thread').innerText();
      assert.ok(threadText.includes(MILESTONE_TITLE), 'case thread timeline missing milestone');
      await checkDirAndOverflow(page, 'doctor-case-thread-en', 'ltr');
      await context.close();
    }
    // Round 7B: receptionist follow-up queue shows scheduling metadata only.
    {
      const { context, page } = await newTrackedPage({ width: 1366, height: 768 }, receptionToken);
      await page.goto(base + '/', { waitUntil: 'networkidle' });
      await page.locator('aside button.nav').filter({ hasText: 'متابعات تحتاج جدولة' }).first().click();
      await page.waitForLoadState('networkidle');
      await checkDirAndOverflow(page, 'reception-followups-ar', 'rtl');
      const queueText = await page.locator('.followup-queue').innerText();
      assert.ok(queueText.includes('Patient Stage One'), 'reception queue missing patient');
      for (const marker of MARKERS) assert.ok(!queueText.includes(marker), `reception UI leaked ${marker}`);
      await page.locator('aside button.nav').filter({ hasText: 'English' }).first().click();
      await checkDirAndOverflow(page, 'reception-followups-en', 'ltr');
      await page.setViewportSize({ width: 390, height: 844 });
      await page.waitForTimeout(300);
      const mobile = await page.evaluate(() => ({ scrollWidth: document.documentElement.scrollWidth, innerWidth: window.innerWidth }));
      report.scenarios.push({ label: 'reception-followups-en-mobile', scrollWidth: mobile.scrollWidth, innerWidth: mobile.innerWidth });
      if (mobile.scrollWidth > mobile.innerWidth + 1) overflowErrors.push(`reception-followups-en-mobile: ${mobile.scrollWidth} > ${mobile.innerWidth}`);
      await context.close();
    }
    // Round 7B: patient follow-up card shows minimal metadata and self-books through the UI.
    {
      const { context, page } = await newTrackedPage({ width: 1366, height: 768 }, patientToken);
      await page.goto(base + '/', { waitUntil: 'networkidle' });
      await checkDirAndOverflow(page, 'patient-followups-ar', 'rtl');
      const card = page.locator('.patient-followups');
      await card.waitFor({ state: 'visible', timeout: 8000 });
      const cardText = await card.innerText();
      for (const marker of MARKERS) assert.ok(!cardText.includes(marker), `patient follow-up UI leaked ${marker}`);
      await card.getByRole('button', { name: 'احجز المتابعة' }).first().click();
      await card.locator('.slot-grid button').first().waitFor({ state: 'visible', timeout: 8000 });
      await card.locator('.slot-grid button').first().click();
      await card.getByRole('button', { name: 'احجز الآن' }).first().click();
      await page.waitForFunction(() => document.getElementById('toast')?.textContent?.includes('تم حجز موعد المتابعة بنجاح') ?? false, null, { timeout: 10000 });
      await page.locator('aside button.nav').filter({ hasText: 'English' }).first().click();
      await checkDirAndOverflow(page, 'patient-dashboard-followups-en', 'ltr');
      await page.setViewportSize({ width: 390, height: 844 });
      await page.waitForTimeout(300);
      const mobile = await page.evaluate(() => ({ scrollWidth: document.documentElement.scrollWidth, innerWidth: window.innerWidth }));
      report.scenarios.push({ label: 'patient-dashboard-followups-en-mobile', scrollWidth: mobile.scrollWidth, innerWidth: mobile.innerWidth });
      if (mobile.scrollWidth > mobile.innerWidth + 1) overflowErrors.push(`patient-dashboard-followups-en-mobile: ${mobile.scrollWidth} > ${mobile.innerWidth}`);
      await context.close();
    }
    assert.deepEqual(report.consoleErrors, [], `browser console errors: ${report.consoleErrors.join(' | ')}`);
    assert.deepEqual(report.pageErrors, [], `browser page errors: ${report.pageErrors.join(' | ')}`);
    assert.deepEqual(overflowErrors, [], `horizontal overflow: ${overflowErrors.join(' | ')}`);
    report.ok = true;
    report.overflowErrors = overflowErrors;
    return report;
  } finally {
    await browser.close();
  }
}

function writeDocReport(r) {
  const lines = [];
  lines.push('# Stage 1 Production-Mode Dry Run — Recorded Results');
  lines.push('');
  lines.push(`Recorded at ${r.finishedAt}. Isolated disposable SQLite database and loopback-only SMTP; published Release output on 127.0.0.1:5090. No external service, live DB, or real message was used.`);
  lines.push('');
  lines.push('## Production fail-fast matrix');
  lines.push('');
  lines.push('| Case | Exit code | Observed outcome |');
  lines.push('| --- | --- | --- |');
  for (const c of r.failFast) lines.push(`| ${c.case} | ${c.exitCode} | ${c.outcome} (expected message matched) |`);
  lines.push('');
  lines.push('## Security boundary');
  lines.push('```json');
  lines.push(JSON.stringify(r.security, null, 2));
  lines.push('```');
  lines.push('');
  lines.push('## Admin bootstrap');
  lines.push('```json');
  lines.push(JSON.stringify(r.adminBootstrap, null, 2));
  lines.push('```');
  lines.push('');
  lines.push('## End-to-end cash-only flow');
  lines.push('```json');
  lines.push(JSON.stringify(r.e2e, null, 2));
  lines.push('```');
  lines.push('');
  lines.push('## Loopback SMTP / email');
  lines.push('```json');
  lines.push(JSON.stringify(r.email, null, 2));
  lines.push('```');
  lines.push('');
  lines.push('## Auth rate limits');
  lines.push('```json');
  lines.push(JSON.stringify(r.rateLimit, null, 2));
  lines.push('```');
  lines.push('');
  lines.push('## Browser CSP / RTL / LTR');
  lines.push('```json');
  lines.push(JSON.stringify(r.browser, null, 2));
  lines.push('```');
  lines.push('');
  lines.push('## Backup / off-host / restore drill');
  lines.push('```json');
  lines.push(JSON.stringify(r.backup, null, 2));
  lines.push('```');
  lines.push('');
  lines.push('## Log redaction');
  lines.push('```json');
  lines.push(JSON.stringify(r.logs, null, 2));
  lines.push('```');
  lines.push('');
  lines.push('## Cleanup');
  lines.push('```json');
  lines.push(JSON.stringify(r.cleanup, null, 2));
  lines.push('```');
  lines.push('');
  lines.push('Real Caddy/nginx/Docker daemons were not run in this environment; proxy templates and the Dockerfile were reviewed only and remain NOT VERIFIED until executed on the target host.');
  lines.push('');
  fs.writeFileSync(path.join(repo, 'docs', 'STAGE1_PRODUCTION_DRYRUN.md'), lines.join('\n') + '\n');
}
