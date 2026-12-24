# Stage 1 Production-Mode Dry Run — Recorded Results

> **Recorded run — historical.** Results below are from one past disposable run and may
> predate later fixes (including the `tempRemoved: false` cleanup artifact, since fixed).
> Rerun `node scripts/production-dry-run.mjs --write-doc` to refresh; without the flag the
> script prints results and does not overwrite this file. The SMTP/email sections
> below are historical: email/SMTP was removed by product decision on 2026-12-24
> (manual one-time reset links instead); the current script checks that flow.

Recorded at 2026-12-23T06:33:34.839Z. Isolated disposable SQLite database and loopback-only SMTP; published Release output on 127.0.0.1:5090. No external service, live DB, or real message was used.

## Production fail-fast matrix

| Case | Exit code | Observed outcome |
| --- | --- | --- |
| missing-database | 3762504530 | startup_refused (expected message matched) |
| pending-migrations | 3762504530 | startup_refused (expected message matched) |
| jwt-missing | 3762504530 | startup_refused (expected message matched) |
| jwt-short | 3762504530 | startup_refused (expected message matched) |
| jwt-development-default | 3762504530 | startup_refused (expected message matched) |
| jwt-placeholder | 3762504530 | startup_refused (expected message matched) |
| jwt-weak-variety | 3762504530 | startup_refused (expected message matched) |
| simulated-online-enabled | 3762504530 | startup_refused (expected message matched) |
| demo-mode-true | 3762504530 | startup_refused (expected message matched) |
| email-base-url-http | 3762504530 | startup_refused (expected message matched) |
| email-base-url-local | 3762504530 | startup_refused (expected message matched) |
| email-capture-provider | 3762504530 | startup_refused (expected message matched) |
| smtp-missing-host | 3762504530 | startup_refused (expected message matched) |
| smtp-placeholder-creds | 3762504530 | startup_refused (expected message matched) |
| smtp-tls-disabled-remote | 3762504530 | startup_refused (expected message matched) |

## Security boundary
```json
{
  "csp": "default-src 'self'; script-src 'self'; style-src 'self' 'unsafe-inline'; img-src 'self' data: blob:; font-src 'self' data:; connect-src 'self' ws: wss:; object-src 'none'; base-uri 'self'; frame-ancestors 'none'; form-action 'self'",
  "xContentTypeOptions": "nosniff",
  "xFrameOptions": "DENY",
  "hstsOnPlainHttp": false,
  "hstsViaTrustedProxyHttps": true,
  "corsAllowedOrigin": "https://app.example.test",
  "corsHubAllowed": true,
  "corsDisplayAllowed": true,
  "corsDisallowedOriginRejected": true,
  "untrustedForwardedProtoIgnored": true,
  "dataProtectionKeyFiles": 1
}
```

## Admin bootstrap
```json
{
  "weakPasswordRejected": true,
  "firstRunCreated": true,
  "secondRunIdempotent": true,
  "demoAccounts": 0,
  "systemAuditSanitized": true
}
```

## End-to-end cash-only flow
```json
{
  "migrations": {
    "applied": [
      "20261219110358_Round3Baseline",
      "20261219112536_Round3AuditLogs",
      "20261219143408_Round4Notifications",
      "20261219205607_Round5APaymentArchitecture",
      "20261221200522_Round6AClinicQueues",
      "20261222111050_Round6EDisplayAuth",
      "20261222155125_Round7ADoctorWorkspace",
      "20261223035544_Round7BCaseManagement"
    ],
    "round7aTables": 4,
    "round7aTriggers": 4,
    "round7bTables": 5,
    "ok": true
  },
  "sessionWindow": {
    "todaySessionId": 56,
    "bookingSessionId": 56,
    "bookingStartMinutes": 540,
    "lateNightShift": false
  },
  "onlineCheckoutDisabled": {
    "book": 503,
    "payOnline": 503,
    "error": "online_payments_disabled"
  },
  "queue": {
    "ticket": 1,
    "entryId": 1,
    "waitEstimate": {
      "queueStatus": "Open",
      "entryStatus": "Waiting",
      "ticketNumber": 1,
      "patientsAhead": 0,
      "minWaitMinutes": 0,
      "expectedWaitMinutes": 0,
      "maxWaitMinutes": 0,
      "confidence": "none",
      "generatedAtUtc": "2026-12-23T06:33:04.1710533Z",
      "queueVersion": 1,
      "timezone": "Africa/Cairo"
    }
  },
  "display": {
    "paired": true,
    "liveUpdated": true,
    "currentTicket": 1,
    "revokedLater": true,
    "revocationDeniedSnapshot": true
  },
  "doctorWorkspace": {
    "noteFinalized": true,
    "addendumAdded": true,
    "caseCreated": true,
    "followUpScheduled": true,
    "bookedAppointmentId": 2
  },
  "caseManagement": {
    "worklistFilters": true,
    "caseUpdateConcurrency": true,
    "milestoneCancelled": true,
    "brief": true,
    "presets": 5,
    "receptionBooked": true,
    "cancelReconciled": true,
    "patientBooked": true,
    "doubleBookRejected": "follow_up_not_schedulable",
    "fulfilledChained": true,
    "noShowReconciled": true,
    "wrapUp": true,
    "closedReopened": true,
    "timeline": {
      "items": 26,
      "history": 5
    }
  },
  "cashCollection": {
    "paid": true,
    "appointmentId": 1
  },
  "auditReporting": {
    "auditTotal": 68,
    "actionsVerified": 26,
    "cashCollected": 250,
    "onlineDeposits": 0,
    "cashPaymentRowVerified": true,
    "round7bRows": {
      "cases": 1,
      "milestones": 3,
      "histories": 5,
      "encounterLinks": 1,
      "noteLinks": 1,
      "followUpEvents": 11
    }
  },
  "sanitizedErrors": {
    "invalidLogin": 401,
    "malformedJson": 400,
    "noStackSqlOrPaths": true
  },
  "markerLeakScan": {
    "views": 10,
    "migrations": 0,
    "passed": true
  }
}
```

## Loopback SMTP / email
```json
{
  "bookingReceipt": {
    "received": true,
    "to": "patient.stage1@clinic.test",
    "multipart": true,
    "arabicRtl": true
  },
  "passwordReset": {
    "received": true,
    "trustedHttpsUrl": true,
    "singleUse": true,
    "oldPasswordRejected": true,
    "newLoginOk": true
  },
  "cashReceipt": {
    "received": true,
    "arabicRtl": true
  }
}
```

## Auth rate limits
```json
{
  "permitLimit": 3,
  "login429": true,
  "limitedProtectedRoutes": [
    "/api/auth/register",
    "/api/auth/forgot-password",
    "/api/auth/reset-password",
    "/api/display/pair",
    "/api/display/session"
  ],
  "retryAfterHeader": true,
  "auditRows": 3
}
```

## Browser CSP / RTL / LTR
```json
{
  "consoleErrors": [],
  "pageErrors": [],
  "scenarios": [
    {
      "label": "public-home-ar",
      "dir": "rtl",
      "lang": "ar",
      "overflow": false
    },
    {
      "label": "public-home-en",
      "dir": "ltr",
      "lang": "en",
      "overflow": false
    },
    {
      "label": "display-pair-ar",
      "dir": "rtl",
      "lang": "ar",
      "overflow": false
    },
    {
      "label": "display-pair-en",
      "dir": "ltr",
      "lang": "en",
      "overflow": false
    },
    {
      "label": "patient-dashboard-ar",
      "dir": "rtl",
      "lang": "ar",
      "overflow": false
    },
    {
      "label": "patient-booking-ar",
      "dir": "rtl",
      "lang": "ar",
      "overflow": false
    },
    {
      "label": "patient-dashboard-en",
      "dir": "ltr",
      "lang": "en",
      "overflow": false
    },
    {
      "label": "patient-booking-en",
      "dir": "ltr",
      "lang": "en",
      "overflow": false
    },
    {
      "label": "admin-dashboard-ar",
      "dir": "rtl",
      "lang": "ar",
      "overflow": false
    },
    {
      "label": "admin-dashboard-en",
      "dir": "ltr",
      "lang": "en",
      "overflow": false
    },
    {
      "label": "admin-dashboard-en-mobile",
      "scrollWidth": 390,
      "innerWidth": 390
    },
    {
      "label": "doctor-workspace-ar",
      "dir": "rtl",
      "lang": "ar",
      "overflow": false
    },
    {
      "label": "doctor-case-worklist-ar",
      "dir": "rtl",
      "lang": "ar",
      "overflow": false
    },
    {
      "label": "doctor-workspace-ar-mobile",
      "scrollWidth": 390,
      "innerWidth": 390
    },
    {
      "label": "doctor-workspace-en",
      "dir": "ltr",
      "lang": "en",
      "overflow": false
    },
    {
      "label": "doctor-case-worklist-en",
      "dir": "ltr",
      "lang": "en",
      "overflow": false
    },
    {
      "label": "doctor-case-thread-en",
      "dir": "ltr",
      "lang": "en",
      "overflow": false
    },
    {
      "label": "reception-followups-ar",
      "dir": "rtl",
      "lang": "ar",
      "overflow": false
    },
    {
      "label": "reception-followups-en",
      "dir": "ltr",
      "lang": "en",
      "overflow": false
    },
    {
      "label": "reception-followups-en-mobile",
      "scrollWidth": 390,
      "innerWidth": 390
    },
    {
      "label": "patient-followups-ar",
      "dir": "rtl",
      "lang": "ar",
      "overflow": false
    },
    {
      "label": "patient-dashboard-followups-en",
      "dir": "ltr",
      "lang": "en",
      "overflow": false
    },
    {
      "label": "patient-dashboard-followups-en-mobile",
      "scrollWidth": 390,
      "innerWidth": 390
    }
  ],
  "expectedUnauthorizedProbes": [
    "Failed to load resource: the server responded with a status of 401 (Unauthorized)"
  ],
  "ok": true,
  "overflowErrors": []
}
```

## Backup / off-host / restore drill
```json
{
  "localWalSafeBackup": "ehgezly-20261223-083333.db",
  "offhostVerified": true,
  "offhostSha256": "3656aa0a34afdd75fd266f3be604b76557ada4738a66c2a1a94d0e09ec028feb",
  "restoreDrillOk": true,
  "migrations": [
    "20261219110358_Round3Baseline",
    "20261219112536_Round3AuditLogs",
    "20261219143408_Round4Notifications",
    "20261219205607_Round5APaymentArchitecture",
    "20261221200522_Round6AClinicQueues",
    "20261222111050_Round6EDisplayAuth",
    "20261222155125_Round7ADoctorWorkspace",
    "20261223035544_Round7BCaseManagement"
  ],
  "migrationsOk": true,
  "integrity": "ok",
  "fkViolations": 0,
  "triggersOk": true,
  "round7aImmutability": {
    "noteInserted": true,
    "noteUpdateRejected": true,
    "noteDeleteRejected": true,
    "addendumInserted": true,
    "addendumUpdateRejected": true,
    "addendumDeleteRejected": true
  },
  "round7bCaseManagement": {
    "caseInserted": true,
    "defaultsRoutine": true,
    "defaultVersionOne": true,
    "historyInserted": true,
    "milestoneInserted": true,
    "milestonePending": true
  },
  "cleanedUp": true
}
```

## Log redaction
```json
{
  "mainHost": {
    "scannedSecrets": 23,
    "leaked": 0,
    "bytes": 1127
  },
  "rateHost": {
    "leaked": 0,
    "bytes": 455
  },
  "browserHost": {
    "leaked": 0,
    "bytes": 506
  }
}
```

## Cleanup
```json
{
  "port5090Closed": true,
  "hostsStopped": true,
  "tempRemoved": false,
  "tempRoot": "C:\\Users\\mohamed\\AppData\\Local\\Temp\\ehgezly-stage1-dryrun-UYJ9GS"
}
```

Real Caddy/nginx/Docker daemons were not run in this environment; proxy templates and the Dockerfile were reviewed only and remain NOT VERIFIED until executed on the target host.

