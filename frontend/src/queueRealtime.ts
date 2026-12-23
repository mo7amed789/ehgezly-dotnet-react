import { useCallback, useEffect, useRef, useState } from 'react';
import type * as signalR from '@microsoft/signalr';
import { VersionTracker } from './queueVersion';

export { decideQueueVersion, VersionTracker } from './queueVersion';
export type { VersionDecision } from './queueVersion';

export type QueueConnectionStatus = 'Connected' | 'Reconnecting' | 'Disconnected';

export interface StaffQueueEntryUpdate {
  id: number;
  ticketNumber: number;
  status: string;
  appointmentId: number;
  joinedAtUtc: string;
}

export interface StaffQueueUpdated {
  sessionId: number;
  queueVersion: number;
  status: string;
  nextTicketNumber: number;
  currentTicketNumber: number | null;
  waitingCount: number;
  generatedAtUtc: string;
  entries: StaffQueueEntryUpdate[];
}

export interface PatientQueueUpdated {
  appointmentId: number;
  ticketNumber: number | null;
  status: string;
  queueStatus: string | null;
  queueVersion: number;
  currentTicketNumber: number | null;
  patientsAhead: number | null;
  updatedAtUtc: string | null;
  checkedIn?: boolean;
}

interface ListenerCallbacks {
  onStatus: (status: QueueConnectionStatus) => void;
  onStaff: (payload: StaffQueueUpdated) => void;
  onPatient: (payload: PatientQueueUpdated) => void;
  onReconnected: () => void;
}

const STAFF_EVENT = 'staffQueueUpdated';
const PATIENT_EVENT = 'patientQueueUpdated';
const RETRY_AFTER_CLOSE_MS = 15000;

/**
 * Single shared SignalR connection for every mounted queue view. Views acquire a
 * listener and reference-counted group subscriptions; the connection stops when the
 * last view unmounts. Authentication is the same-origin HttpOnly cookie (H1/M3):
 * no access token is read, stored, or logged by JS.
 */
class QueueRealtimeManager {
  private connection: signalR.HubConnection | null = null;
  private generation = 0;
  private starting = false;
  private nextListenerId = 1;
  private listeners = new Map<number, ListenerCallbacks>();
  private staffCounts = new Map<number, number>();
  private patientCounts = new Map<number, number>();
  private subscribedStaff = new Set<number>();
  private subscribedPatient = new Set<number>();
  private status: QueueConnectionStatus = 'Disconnected';
  private syncChain: Promise<void> = Promise.resolve();
  private retryTimer: number | undefined;

  addListener(callbacks: ListenerCallbacks): () => void {
    const id = this.nextListenerId++;
    this.listeners.set(id, callbacks);
    callbacks.onStatus(this.status);
    this.ensureConnection();
    return () => {
      if (!this.listeners.delete(id)) return;
      if (this.listeners.size === 0) void this.shutdown();
    };
  }

  addStaffGroup(sessionId: number): void {
    if (!Number.isFinite(sessionId)) return;
    this.staffCounts.set(sessionId, (this.staffCounts.get(sessionId) ?? 0) + 1);
    if (this.connection?.state === 'Connected') {
      void this.syncSubscriptions(this.generation);
    }
  }

  removeStaffGroup(sessionId: number): void {
    const next = (this.staffCounts.get(sessionId) ?? 0) - 1;
    if (next > 0) {
      this.staffCounts.set(sessionId, next);
      return;
    }
    this.staffCounts.delete(sessionId);
    if (this.subscribedStaff.delete(sessionId)) {
      const connection = this.connection;
      if (connection?.state === 'Connected') {
        void connection.invoke('UnsubscribeSession', sessionId).catch(() => {});
      }
    }
  }

  addPatientGroup(appointmentId: number): void {
    if (!Number.isFinite(appointmentId)) return;
    this.patientCounts.set(appointmentId, (this.patientCounts.get(appointmentId) ?? 0) + 1);
    if (this.connection?.state === 'Connected') {
      void this.syncSubscriptions(this.generation);
    }
  }

  removePatientGroup(appointmentId: number): void {
    const next = (this.patientCounts.get(appointmentId) ?? 0) - 1;
    if (next > 0) {
      this.patientCounts.set(appointmentId, next);
      return;
    }
    this.patientCounts.delete(appointmentId);
    if (this.subscribedPatient.delete(appointmentId)) {
      const connection = this.connection;
      if (connection?.state === 'Connected') {
        void connection.invoke('UnsubscribeAppointment', appointmentId).catch(() => {});
      }
    }
  }

  retry(): void {
    if (this.listeners.size === 0 || this.starting) return;
    if (this.connection?.state === 'Connected') return;
    void this.restart();
  }

  private ensureConnection(): void {
    if (this.listeners.size === 0) {
      this.setStatus('Disconnected');
      return;
    }
    if (this.connection &&
        this.connection.state !== 'Disconnected') return;
    if (this.starting) return;
    void this.restart();
  }

  private scheduleRetry(): void {
    if (this.retryTimer !== undefined || this.listeners.size === 0) return;
    // Automatic reconnect gives up eventually; keep retrying periodically while
    // any view is mounted so a long outage recovers without a page reload (M3).
    this.retryTimer = window.setTimeout(() => {
      this.retryTimer = undefined;
      this.ensureConnection();
    }, RETRY_AFTER_CLOSE_MS);
  }

  private async restart(): Promise<void> {
    const gen = ++this.generation;
    this.starting = true;
    if (this.retryTimer !== undefined) {
      window.clearTimeout(this.retryTimer);
      this.retryTimer = undefined;
    }
    const old = this.connection;
    this.connection = null;
    this.subscribedStaff.clear();
    this.subscribedPatient.clear();
    if (old) {
      try { await old.stop(); } catch { /* already stopped */ }
    }
    if (gen !== this.generation) return;
    await this.startConnection(gen);
  }

  private async startConnection(gen: number): Promise<void> {
    // SignalR is code-split: portal visitors who never open a queue view
    // do not download the transport bundle (M6).
    const signalR = await import('@microsoft/signalr');
    if (gen !== this.generation) { this.starting = false; return; }
    const connection = new signalR.HubConnectionBuilder()
      // Cookie auth only: no accessTokenFactory, no token in the query string.
      .withUrl('/hubs/queue', { withCredentials: true })
      .withAutomaticReconnect({
        nextRetryDelayInMilliseconds: (ctx) => {
          if (ctx.previousRetryCount >= 10) return null;
          return Math.min(30000, 1000 * Math.pow(2, ctx.previousRetryCount));
        },
      })
      // Never log payloads from the transport.
      .configureLogging(signalR.LogLevel.None)
      .build();

    connection.on(STAFF_EVENT, (payload: StaffQueueUpdated) => {
      if (gen !== this.generation) return;
      if (!payload || typeof payload.sessionId !== 'number'
        || typeof payload.queueVersion !== 'number') return;
      this.listeners.forEach((listener) => listener.onStaff(payload));
    });
    connection.on(PATIENT_EVENT, (payload: PatientQueueUpdated) => {
      if (gen !== this.generation) return;
      if (!payload || typeof payload.appointmentId !== 'number'
        || typeof payload.queueVersion !== 'number') return;
      this.listeners.forEach((listener) => listener.onPatient(payload));
    });
    connection.onreconnecting(() => {
      if (gen !== this.generation) return;
      this.subscribedStaff.clear();
      this.subscribedPatient.clear();
      this.setStatus('Reconnecting');
    });
    connection.onreconnected(() => {
      if (gen !== this.generation) return;
      this.setStatus('Connected');
      void this.syncSubscriptions(gen);
      this.listeners.forEach((listener) => listener.onReconnected());
    });
    connection.onclose(() => {
      if (gen !== this.generation) return;
      this.connection = null;
      this.subscribedStaff.clear();
      this.subscribedPatient.clear();
      this.setStatus('Disconnected');
      this.scheduleRetry();
    });

    try {
      await connection.start();
    } catch {
      if (gen === this.generation) {
        this.starting = false;
        this.connection = null;
        this.setStatus('Disconnected');
        this.scheduleRetry();
      }
      return;
    }
    if (gen !== this.generation) {
      try { await connection.stop(); } catch { /* best effort */ }
      return;
    }
    this.starting = false;
    this.connection = connection;
    this.setStatus('Connected');
    await this.syncSubscriptions(gen);
  }

  /**
   * Serialized subscription sync (M4): concurrent calls queue on one chain, so a
   * group is never subscribed twice; membership is re-checked after every await
   * and a group removed mid-invoke is unsubscribed immediately.
   */
  private syncSubscriptions(gen: number): Promise<void> {
    const run = async () => {
      const connection = this.connection;
      if (!connection || gen !== this.generation ||
          connection.state !== 'Connected') return;
      for (const sessionId of [...this.staffCounts.keys()]) {
        if ((this.staffCounts.get(sessionId) ?? 0) <= 0
          || this.subscribedStaff.has(sessionId)) continue;
        try {
          const snapshot = await connection.invoke<StaffQueueUpdated>('SubscribeSession', sessionId);
          if (gen !== this.generation) return;
          if ((this.staffCounts.get(sessionId) ?? 0) <= 0) {
            await connection.invoke('UnsubscribeSession', sessionId).catch(() => {});
            continue;
          }
          this.subscribedStaff.add(sessionId);
          if (snapshot && typeof snapshot.queueVersion === 'number') {
            this.listeners.forEach((listener) => listener.onStaff(snapshot));
          }
        } catch {
          // Forbidden or transient: the view keeps working through REST snapshots.
        }
      }
      for (const appointmentId of [...this.patientCounts.keys()]) {
        if ((this.patientCounts.get(appointmentId) ?? 0) <= 0
          || this.subscribedPatient.has(appointmentId)) continue;
        try {
          const snapshot = await connection.invoke<PatientQueueUpdated>('SubscribeAppointment', appointmentId);
          if (gen !== this.generation) return;
          if ((this.patientCounts.get(appointmentId) ?? 0) <= 0) {
            await connection.invoke('UnsubscribeAppointment', appointmentId).catch(() => {});
            continue;
          }
          this.subscribedPatient.add(appointmentId);
          if (snapshot && typeof snapshot.queueVersion === 'number') {
            this.listeners.forEach((listener) => listener.onPatient(snapshot));
          }
        } catch {
          // Forbidden or transient: the view keeps working through REST snapshots.
        }
      }
    };
    this.syncChain = this.syncChain.then(run, run);
    return this.syncChain;
  }

  private async shutdown(): Promise<void> {
    this.generation++;
    this.starting = false;
    if (this.retryTimer !== undefined) {
      window.clearTimeout(this.retryTimer);
      this.retryTimer = undefined;
    }
    const old = this.connection;
    this.connection = null;
    this.subscribedStaff.clear();
    this.subscribedPatient.clear();
    this.setStatus('Disconnected');
    if (old) {
      try { await old.stop(); } catch { /* already stopped */ }
    }
  }

  private setStatus(status: QueueConnectionStatus): void {
    if (this.status === status) return;
    this.status = status;
    this.listeners.forEach((listener) => listener.onStatus(status));
  }
}

const manager = new QueueRealtimeManager();

export interface UseQueueRealtimeOptions {
  /** Connect only while a user is signed in (cookie session exists). */
  enabled: boolean;
  /** Staff session group (doctor/receptionist/admin dashboards). */
  sessionId?: number | null;
  /** Multiple staff session groups for pages that aggregate several sessions. */
  sessionIds?: number[];
  /** Patient appointment group (Track My Turn). */
  appointmentId?: number | null;
  onStaffUpdate?: (update: StaffQueueUpdated) => void;
  onPatientUpdate?: (update: PatientQueueUpdated) => void;
  /** Called on reconnect, version gaps and manual refresh: fetch an authoritative REST snapshot.
   *  May return the snapshot's queueVersion so the client can adopt it and avoid repeated resyncs. */
  onResync?: () => void | number | Promise<void | number>;
}

export interface QueueRealtimeState {
  status: QueueConnectionStatus;
  refresh: () => void;
}

/**
 * Shared queue realtime hook. Multiple mounted views share one connection; group
 * subscriptions are reference-counted and cleaned up on unmount. Versions are
 * tracked per session/appointment (H4) and resyncs are deduped (M4).
 */
export function useQueueRealtime(options: UseQueueRealtimeOptions): QueueRealtimeState {
  const { enabled, sessionId = null, sessionIds, appointmentId = null } = options;
  const [status, setStatus] = useState<QueueConnectionStatus>('Disconnected');
  const handlersRef = useRef(options);
  useEffect(() => { handlersRef.current = options; });
  const activeRef = useRef(true);
  const staffVersionsRef = useRef(new VersionTracker());
  const patientVersionsRef = useRef(new VersionTracker());
  const resyncInFlightRef = useRef<Promise<void> | null>(null);
  const sessionKey = (sessionIds ?? (sessionId == null ? [] : [sessionId]))
    .filter((id) => Number.isFinite(id))
    .join(',');

  useEffect(() => {
    if (!enabled) {
      setStatus('Disconnected');
      return;
    }
    activeRef.current = true;
    const resync = (adopt: (v: number) => void): Promise<void> => {
      // Dedupe: one in-flight resync at a time; later gaps reuse it (M4).
      if (resyncInFlightRef.current) return resyncInFlightRef.current;
      const run = (async () => {
        const current = handlersRef.current;
        if (!current.onResync) return;
        try {
          const version = await current.onResync();
          if (activeRef.current && typeof version === 'number' && Number.isFinite(version)) {
            adopt(version);
          }
        } catch {
          // REST reconciliation failure keeps the last applied version; the polling
          // fallback and the next event/reconnect will try again.
        } finally {
          resyncInFlightRef.current = null;
        }
      })();
      resyncInFlightRef.current = run;
      return run;
    };
    const release = manager.addListener({
      onStatus: (next) => {
        if (activeRef.current) setStatus(next);
      },
      onStaff: (payload) => {
        const current = handlersRef.current;
        const wanted = current.sessionIds ?? (current.sessionId == null ? [] : [current.sessionId]);
        if (!wanted.includes(payload.sessionId)) return;
        const decision = staffVersionsRef.current.decide(payload.sessionId, payload.queueVersion);
        if (decision === 'ignore') return;
        if (decision === 'resync') {
          // Adopt the newest seen version for THIS session, skip the out-of-order
          // payload, and reconcile through REST.
          void resync((v) => { staffVersionsRef.current.adopt(payload.sessionId, v); });
          return;
        }
        current.onStaffUpdate?.(payload);
      },
      onPatient: (payload) => {
        const current = handlersRef.current;
        if (current.appointmentId == null || payload.appointmentId !== current.appointmentId) return;
        const decision = patientVersionsRef.current.decide(payload.appointmentId, payload.queueVersion);
        if (decision === 'ignore') return;
        if (decision === 'resync') {
          void resync((v) => { patientVersionsRef.current.adopt(payload.appointmentId, v); });
          return;
        }
        current.onPatientUpdate?.(payload);
      },
      onReconnected: () => {
        if (!activeRef.current) return;
        // The resubscribe acknowledgement carries the authoritative snapshot; reset the
        // trackers so it is always applied, then reconcile through REST as well.
        staffVersionsRef.current.reset();
        patientVersionsRef.current.reset();
        void resync(() => {});
      },
    });
    return () => {
      activeRef.current = false;
      release();
    };
  }, [enabled]);

  useEffect(() => {
    if (!enabled || sessionKey === '') return;
    const ids = sessionKey.split(',').map(Number);
    for (const id of ids) manager.addStaffGroup(id);
    return () => {
      for (const id of ids) manager.removeStaffGroup(id);
    };
  }, [enabled, sessionKey]);

  useEffect(() => {
    if (!enabled || appointmentId == null) return;
    manager.addPatientGroup(appointmentId);
    return () => manager.removePatientGroup(appointmentId);
  }, [enabled, appointmentId]);

  const refresh = useCallback(() => {
    manager.retry();
    void handlersRef.current.onResync?.();
  }, []);

  return { status, refresh };
}
