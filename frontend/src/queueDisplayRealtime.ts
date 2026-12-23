import { useCallback, useEffect, useRef, useState } from 'react';
import * as signalR from '@microsoft/signalr';
import {
  DisplayApiError,
  fetchDisplaySnapshot,
  parseDisplaySnapshot,
  type QueueDisplaySnapshot,
} from './api';
import { decideQueueVersion } from './queueVersion';

export type DisplayConnectionStatus = 'Connected' | 'Reconnecting' | 'Disconnected';

export interface UseQueueDisplayRealtimeOptions {
  /** Session fixed by the token claims. */
  sessionId: number | null;
  /** Applied authoritative or in-order snapshot for the current session. */
  onSnapshot: (payload: QueueDisplaySnapshot) => void;
  onStatus: (status: DisplayConnectionStatus) => void;
  /** Token revoked, expired, or rejected by the server: clear local state immediately. */
  onAccessDenied: (reason: 'revoked' | 'expired') => void;
}

export interface QueueDisplayRealtimeState {
  status: DisplayConnectionStatus;
  /** Tear down and reconnect (also triggers an authoritative REST refresh). */
  retry: () => void;
  /** Fetch the authoritative REST snapshot now (used for periodic checks/visibility). */
  refresh: () => void;
}

const DISPLAY_EVENT = 'displayQueueUpdated';
const REVOKED_EVENT = 'displayAccessRevoked';
const POLL_MS = 20000;

function isAuthFailure(error: unknown): boolean {
  return error instanceof DisplayApiError && (error.status === 401 || error.status === 403);
}

function isDeniedHubError(error: unknown): boolean {
  const text = error instanceof Error ? error.message : String(error);
  return text.includes('queue_subscription_forbidden') ||
    text.includes('display_access_denied') ||
    text.includes('queue_not_found');
}

/**
 * Dedicated display realtime connection (Round 6E). Uses only the same-origin HttpOnly cookie and
 * the display-authorized SubscribeDisplay hub path. Duplicate/stale versions are ignored;
 * gaps and reconnects reconcile against the authoritative REST snapshot. State is always
 * cleared/guarded per token + session so a previous clinic/session is never shown.
 */
export function useQueueDisplayRealtime(options: UseQueueDisplayRealtimeOptions): QueueDisplayRealtimeState {
  const { sessionId } = options;
  const callbacksRef = useRef(options);
  useEffect(() => { callbacksRef.current = options; });
  const [status, setStatus] = useState<DisplayConnectionStatus>('Disconnected');
  const [nonce, setNonce] = useState(0);
  const versionRef = useRef<number | null>(null);
  const resyncRef = useRef<(() => void) | null>(null);

  useEffect(() => {
    versionRef.current = null;
    resyncRef.current = null;
    if (!sessionId) {
      setStatus('Disconnected');
      callbacksRef.current.onStatus('Disconnected');
      return;
    }

    let stopped = false;
    let accessDenied = false;
    let connection: signalR.HubConnection | null = null;

    const report = (next: DisplayConnectionStatus) => {
      if (stopped) return;
      setStatus(next);
      callbacksRef.current.onStatus(next);
    };

    const deny = (reason: 'revoked' | 'expired' = 'expired') => {
      if (stopped || accessDenied) return;
      accessDenied = true;
      callbacksRef.current.onAccessDenied(reason);
    };

    const adoptSnapshot = (payload: QueueDisplaySnapshot) => {
      if (stopped || accessDenied) return;
      if (!payload || payload.sessionId !== sessionId) return;
      if (!Number.isFinite(payload.queueVersion) || payload.queueVersion < 0) return;
      const current = versionRef.current;
      if (current != null && payload.queueVersion < current) return;
      versionRef.current = payload.queueVersion;
      callbacksRef.current.onSnapshot(payload);
    };

    let resyncInFlight: Promise<void> | null = null;
    const resync = (): Promise<void> => {
      // Dedupe concurrent resyncs (gap events + polling + visibility) (M4).
      if (resyncInFlight) return resyncInFlight;
      resyncInFlight = (async () => {
      if (stopped || accessDenied) return;
      try {
        const snapshot = await fetchDisplaySnapshot();
        if (stopped || accessDenied) return;
        if (!snapshot || snapshot.sessionId !== sessionId) {
          deny();
          return;
        }
        const current = versionRef.current;
        // An authoritative snapshot is normally >= what we have. Ignore only a strictly older
        // response (a slow response racing a newer live event).
        if (current != null && snapshot.queueVersion < current) return;
        adoptSnapshot(snapshot);
      } catch (error) {
        if (isAuthFailure(error)) deny();
      } finally {
        resyncInFlight = null;
      }
      })();
      return resyncInFlight;
    };
    resyncRef.current = () => { void resync(); };

    const subscribe = async (conn: signalR.HubConnection) => {
      if (stopped || accessDenied || conn.state !== 'Connected') return;
      try {
        const snapshot = parseDisplaySnapshot(
          await conn.invoke<unknown>('SubscribeDisplay', sessionId));
        if (stopped || accessDenied) return;
        if (!snapshot || snapshot.sessionId !== sessionId) {
          deny();
          return;
        }
        // The subscribe acknowledgement is the authoritative snapshot for this connection.
        adoptSnapshot(snapshot);
      } catch (error) {
        if (stopped || accessDenied) return;
        if (isDeniedHubError(error)) deny();
        else void resync();
      }
    };

    const conn = new signalR.HubConnectionBuilder()
      .withUrl('/hubs/queue', { withCredentials: true })
      .withAutomaticReconnect({
        nextRetryDelayInMilliseconds: (ctx) => {
          if (ctx.previousRetryCount >= 5) return null;
          return Math.min(30000, 1000 * Math.pow(2, ctx.previousRetryCount));
        },
      })
      // Never log tokens or payloads from the transport.
      .configureLogging(signalR.LogLevel.None)
      .build();
    connection = conn;

    conn.on(DISPLAY_EVENT, (raw: unknown) => {
      if (stopped || accessDenied) return;
      let payload: QueueDisplaySnapshot;
      try { payload = parseDisplaySnapshot(raw); } catch { return; }
      if (payload.sessionId !== sessionId) return;
      const decision = decideQueueVersion(versionRef.current, payload.queueVersion);
      if (decision === 'ignore') return;
      if (decision === 'resync') {
        // Version gap: do not apply the out-of-order payload; reconcile through REST.
        void resync();
        return;
      }
      versionRef.current = payload.queueVersion;
      callbacksRef.current.onSnapshot(payload);
    });
    conn.on(REVOKED_EVENT, () => deny('revoked'));
    conn.onreconnecting(() => {
      if (stopped) return;
      report('Reconnecting');
    });
    conn.onreconnected(() => {
      if (stopped) return;
      report('Connected');
      // New connection id: group membership must be re-established; the subscribe reply
      // carries the authoritative snapshot so no event during the outage is lost.
      versionRef.current = null;
      void subscribe(conn);
      void resync();
    });
    conn.onclose(() => {
      if (stopped) return;
      report('Disconnected');
    });

    void (async () => {
      try {
        await conn.start();
      } catch {
        if (stopped) return;
        report('Disconnected');
        // REST still works when SignalR cannot connect; use it to surface expired/revoked
        // access or a stale-but-labeled last snapshot.
        await resync();
        return;
      }
      if (stopped) {
        try { await conn.stop(); } catch { /* already stopped */ }
        return;
      }
      report('Connected');
      await subscribe(conn);
    })();

    const pollTimer = window.setInterval(() => {
      if (conn.state !== 'Connected') void resync();
    }, POLL_MS);
    const onVisible = () => { if (document.visibilityState === 'visible') void resync(); };
    document.addEventListener('visibilitychange', onVisible);
    const onOnline = () => { void resync(); };
    window.addEventListener('online', onOnline);

    return () => {
      stopped = true;
      if (resyncRef.current) resyncRef.current = null;
      if (pollTimer !== undefined) window.clearInterval(pollTimer);
      document.removeEventListener('visibilitychange', onVisible);
      window.removeEventListener('online', onOnline);
      callbacksRef.current.onStatus('Disconnected');
      if (connection) {
        const old = connection;
        connection = null;
        try { void old.stop().catch(() => {}); } catch { /* already stopped */ }
      }
    };
  }, [sessionId, nonce]);

  const retry = useCallback(() => {
    setNonce((n) => n + 1);
  }, []);

  const refresh = useCallback(() => {
    resyncRef.current?.();
  }, []);

  return { status, retry, refresh };
}
