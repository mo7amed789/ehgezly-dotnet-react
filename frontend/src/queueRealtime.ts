import { useCallback, useEffect, useRef, useState } from 'react';
import * as signalR from '@microsoft/signalr';
import { decideQueueVersion } from './queueVersion';

export { decideQueueVersion } from './queueVersion';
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

interface ListenerEntry {
  token: string;
  callbacks: ListenerCallbacks;
}

const STAFF_EVENT = 'staffQueueUpdated';
const PATIENT_EVENT = 'patientQueueUpdated';

/**
 * Single shared SignalR connection for every mounted queue view. Views acquire a
 * listener and reference-counted group subscriptions; the connection stops when the
 * last view unmounts. Tokens stay in memory (never logged) and errors are sanitized.
 */
class QueueRealtimeManager {
  private connection: signalR.HubConnection | null = null;
  private connectionToken: string | null = null;
  private generation = 0;
  private starting = false;
  private startingToken: string | null = null;
  private nextListenerId = 1;
  private listeners = new Map<number, ListenerEntry>();
  private staffCounts = new Map<number, number>();
  private patientCounts = new Map<number, number>();
  private subscribedStaff = new Set<number>();
  private subscribedPatient = new Set<number>();
  private status: QueueConnectionStatus = 'Disconnected';

  addListener(token: string, callbacks: ListenerCallbacks): () => void {
    const id = this.nextListenerId++;
    this.listeners.set(id, { token, callbacks });
    callbacks.onStatus(this.status);
    this.ensureConnection();
    return () => {
      if (!this.listeners.delete(id)) return;
      if (this.listeners.size === 0) void this.shutdown();
      else this.ensureConnection();
    };
  }

  addStaffGroup(sessionId: number): void {
    if (!Number.isFinite(sessionId)) return;
    this.staffCounts.set(sessionId, (this.staffCounts.get(sessionId) ?? 0) + 1);
    if (this.connection?.state === signalR.HubConnectionState.Connected) {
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
      if (connection?.state === signalR.HubConnectionState.Connected) {
        void connection.invoke('UnsubscribeSession', sessionId).catch(() => {});
      }
    }
  }

  addPatientGroup(appointmentId: number): void {
    if (!Number.isFinite(appointmentId)) return;
    this.patientCounts.set(appointmentId, (this.patientCounts.get(appointmentId) ?? 0) + 1);
    if (this.connection?.state === signalR.HubConnectionState.Connected) {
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
      if (connection?.state === signalR.HubConnectionState.Connected) {
        void connection.invoke('UnsubscribeAppointment', appointmentId).catch(() => {});
      }
    }
  }

  retry(): void {
    if (this.listeners.size === 0 || this.starting) return;
    if (this.connection?.state === signalR.HubConnectionState.Connected) return;
    const token = this.listeners.values().next().value?.token ?? null;
    if (token) void this.restart(token);
  }

  private ensureConnection(): void {
    const token = this.listeners.values().next().value?.token ?? null;
    if (!token) {
      this.setStatus('Disconnected');
      return;
    }
    if (this.connectionToken === token && this.connection &&
        this.connection.state !== signalR.HubConnectionState.Disconnected) return;
    if (this.starting && this.startingToken === token) return;
    void this.restart(token);
  }

  private async restart(token: string): Promise<void> {
    const gen = ++this.generation;
    this.starting = true;
    this.startingToken = token;
    const old = this.connection;
    this.connection = null;
    this.connectionToken = token;
    this.subscribedStaff.clear();
    this.subscribedPatient.clear();
    if (old) {
      try { await old.stop(); } catch { /* already stopped */ }
    }
    if (gen !== this.generation) return;
    await this.startConnection(token, gen);
  }

  private async startConnection(token: string, gen: number): Promise<void> {
    const connection = new signalR.HubConnectionBuilder()
      .withUrl('/hubs/queue', { accessTokenFactory: () => token })
      .withAutomaticReconnect({
        nextRetryDelayInMilliseconds: (ctx) => {
          if (ctx.previousRetryCount >= 5) return null;
          return Math.min(30000, 1000 * Math.pow(2, ctx.previousRetryCount));
        },
      })
      // Never log tokens or payloads from the transport.
      .configureLogging(signalR.LogLevel.None)
      .build();

    connection.on(STAFF_EVENT, (payload: StaffQueueUpdated) => {
      if (gen !== this.generation) return;
      this.listeners.forEach((listener) => listener.callbacks.onStaff(payload));
    });
    connection.on(PATIENT_EVENT, (payload: PatientQueueUpdated) => {
      if (gen !== this.generation) return;
      this.listeners.forEach((listener) => listener.callbacks.onPatient(payload));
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
      this.listeners.forEach((listener) => listener.callbacks.onReconnected());
    });
    connection.onclose(() => {
      if (gen !== this.generation) return;
      this.setStatus('Disconnected');
    });

    try {
      await connection.start();
    } catch {
      if (gen === this.generation) {
        this.starting = false;
        this.startingToken = null;
        this.connection = null;
        this.connectionToken = null;
        this.setStatus('Disconnected');
      }
      return;
    }
    if (gen !== this.generation) {
      try { await connection.stop(); } catch { /* best effort */ }
      return;
    }
    this.starting = false;
    this.startingToken = null;
    this.connection = connection;
    this.connectionToken = token;
    this.setStatus('Connected');
    await this.syncSubscriptions(gen);
  }

  private async syncSubscriptions(gen: number): Promise<void> {
    const connection = this.connection;
    if (!connection || gen !== this.generation ||
        connection.state !== signalR.HubConnectionState.Connected) return;
    for (const [sessionId, count] of [...this.staffCounts]) {
      if (count <= 0 || this.subscribedStaff.has(sessionId)) continue;
      try {
        const snapshot = await connection.invoke<StaffQueueUpdated>('SubscribeSession', sessionId);
        if (gen !== this.generation) return;
        this.subscribedStaff.add(sessionId);
        this.listeners.forEach((listener) => listener.callbacks.onStaff(snapshot));
      } catch {
        // Forbidden or transient: the view keeps working through REST snapshots.
      }
    }
    for (const [appointmentId, count] of [...this.patientCounts]) {
      if (count <= 0 || this.subscribedPatient.has(appointmentId)) continue;
      try {
        const snapshot = await connection.invoke<PatientQueueUpdated>('SubscribeAppointment', appointmentId);
        if (gen !== this.generation) return;
        this.subscribedPatient.add(appointmentId);
        this.listeners.forEach((listener) => listener.callbacks.onPatient(snapshot));
      } catch {
        // Forbidden or transient: the view keeps working through REST snapshots.
      }
    }
  }

  private async shutdown(): Promise<void> {
    this.generation++;
    this.starting = false;
    this.startingToken = null;
    const old = this.connection;
    this.connection = null;
    this.connectionToken = null;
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
    this.listeners.forEach((listener) => listener.callbacks.onStatus(status));
  }
}

const manager = new QueueRealtimeManager();

export interface UseQueueRealtimeOptions {
  token: string | null;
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
 * subscriptions are reference-counted and cleaned up on unmount.
 */
export function useQueueRealtime(options: UseQueueRealtimeOptions): QueueRealtimeState {
  const { token, sessionId = null, sessionIds, appointmentId = null } = options;
  const [status, setStatus] = useState<QueueConnectionStatus>('Disconnected');
  const handlersRef = useRef(options);
  handlersRef.current = options;
  const activeRef = useRef(true);
  const staffVersionRef = useRef<number | null>(null);
  const patientVersionRef = useRef<number | null>(null);
  const sessionKey = (sessionIds ?? (sessionId == null ? [] : [sessionId]))
    .filter((id) => Number.isFinite(id))
    .join(',');

  useEffect(() => {
    staffVersionRef.current = null;
  }, [sessionKey]);
  useEffect(() => {
    patientVersionRef.current = null;
  }, [appointmentId]);

  useEffect(() => {
    if (!token) {
      setStatus('Disconnected');
      return;
    }
    activeRef.current = true;
    const resync = async (setVersion: (v: number) => void) => {
      const current = handlersRef.current;
      if (!current.onResync) return;
      try {
        const version = await current.onResync();
        if (activeRef.current && typeof version === 'number' && Number.isFinite(version)) {
          setVersion(version);
        }
      } catch {
        // REST reconciliation failure keeps the last applied version; the polling
        // fallback and the next event/reconnect will try again.
      }
    };
    const release = manager.addListener(token, {
      onStatus: (next) => {
        if (activeRef.current) setStatus(next);
      },
      onStaff: (payload) => {
        const current = handlersRef.current;
        const wanted = current.sessionIds ?? (current.sessionId == null ? [] : [current.sessionId]);
        if (!wanted.includes(payload.sessionId)) return;
        const decision = decideQueueVersion(staffVersionRef.current, payload.queueVersion);
        if (decision === 'ignore') return;
        // Both hub payloads and REST snapshots are full state, not deltas. On a gap we
        // adopt the newest seen version, skip the out-of-order payload and ask the view
        // to reconcile through REST; this prevents a repeated resync loop.
        staffVersionRef.current = payload.queueVersion;
        if (decision === 'resync') {
          void resync((v) => { staffVersionRef.current = v; });
          return;
        }
        current.onStaffUpdate?.(payload);
      },
      onPatient: (payload) => {
        const current = handlersRef.current;
        if (current.appointmentId == null || payload.appointmentId !== current.appointmentId) return;
        const decision = decideQueueVersion(patientVersionRef.current, payload.queueVersion);
        if (decision === 'ignore') return;
        patientVersionRef.current = payload.queueVersion;
        if (decision === 'resync') {
          void resync((v) => { patientVersionRef.current = v; });
          return;
        }
        current.onPatientUpdate?.(payload);
      },
      onReconnected: () => {
        if (!activeRef.current) return;
        // The resubscribe acknowledgement carries the authoritative snapshot; reset the
        // trackers so it is always applied, then reconcile through REST as well.
        staffVersionRef.current = null;
        patientVersionRef.current = null;
        void resync((v) => { staffVersionRef.current = v; });
      },
    });
    return () => {
      activeRef.current = false;
      release();
    };
  }, [token]);

  useEffect(() => {
    if (!token || sessionKey === '') return;
    const ids = sessionKey.split(',').map(Number);
    for (const id of ids) manager.addStaffGroup(id);
    return () => {
      for (const id of ids) manager.removeStaffGroup(id);
    };
  }, [token, sessionKey]);

  useEffect(() => {
    if (!token || appointmentId == null) return;
    manager.addPatientGroup(appointmentId);
    return () => manager.removePatientGroup(appointmentId);
  }, [token, appointmentId]);

  const refresh = useCallback(() => {
    manager.retry();
    handlersRef.current.onResync?.();
  }, []);

  return { status, refresh };
}
