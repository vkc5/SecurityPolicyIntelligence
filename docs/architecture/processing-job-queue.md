# Processing job queue (Phase 3)

PostgreSQL is the authoritative, durable queue (`DocumentProcessingJobs`). No RabbitMQ/Redis/Hangfire: the volume
is small, the API already depends on PostgreSQL, and a table gives transactional scheduling with uploads, history and
reporting for free. An in-process `IProcessingSignal` only wakes the worker early; losing it loses nothing.

## State machine (Domain: `DocumentProcessingJob`)

```mermaid
stateDiagram-v2
    [*] --> Pending : upload / new version / schedule / retry / reprocess / backfill
    Pending --> Processing : atomic claim (attempt + 1, lease)
    Pending --> Cancelled : administrator (pending only)
    Processing --> Completed : result published (lease held)
    Processing --> RequiresOcr : no extractable PDF text
    Processing --> Failed : permanent failure, or attempts exhausted
    Processing --> Pending : retryable failure with attempts left (after delay)\nlease expired → recovery\ngraceful shutdown → release
    Completed --> [*]
    Failed --> [*]
    RequiresOcr --> [*]
    Cancelled --> [*]
```

Terminal states never change. **Retry** (after Failed/Cancelled) and **reprocess** (after Completed/RequiresOcr)
create a *new job* with the next **generation** and a fresh attempt budget, so the history of every attempt sequence
is kept. Stages (Waiting → Validating → Extracting → Normalizing → Chunking → Persisting → Completed) only move
forward and are reported as reached; no percentages are fabricated. Invalid transitions throw
`InvalidProcessingTransitionException` (unit-tested).

| Action | Allowed when (latest job of the version) | Otherwise |
| --- | --- | --- |
| Schedule | no job yet, document active | 409 `processing_state_conflict` |
| Retry | Failed or Cancelled, document active | 409 |
| Reprocess | Completed or RequiresOcr, document active | 409 |
| Cancel | job Pending | 409 (running jobs cannot be cancelled reliably: the parser may be mid-file) |
| Any request for an archived document | — | 409 `document_archived` |

## Claiming, leases and concurrency

- **Claim** — one statement, autocommit, no transaction held during extraction:
  `UPDATE … SET Status='Processing', AttemptCount+1, LeaseToken=<new GUID>, LeaseExpiresAtUtc=now+LeaseDuration …
  WHERE Id = (SELECT Id … WHERE Status='Pending' AND AvailableAtUtc<=now AND AttemptCount<MaximumAttempts
  ORDER BY AvailableAtUtc, CreatedAtUtc LIMIT 1 FOR UPDATE SKIP LOCKED) RETURNING Id, AttemptCount`.
  Concurrent workers skip rows another worker is claiming (tested with 6 parallel claimers × 12 jobs: each claimed once).
- **Lease heartbeat** — every `LeaseDuration / 3` the worker extends the lease *only if its token still owns the
  job*; if not, it cancels its work (lease lost).
- **Stage updates** are also conditional on the lease token.
- **Publish / fail** — inside a transaction the job row is locked (`SELECT … FOR UPDATE`) and the lease re-checked
  (`HoldsLease(token, now)`). A stale worker (lease expired, recovered or reclaimed) publishes nothing (tested).
- **Duplicate prevention** — filtered unique index `IX_DocumentProcessingJobs_ActivePerVersion` on
  `DocumentVersionId WHERE Status IN ('Pending','Processing')`, plus unique (`DocumentVersionId`, `Generation`).
  Racing requests get 409; backfill inserts one version at a time and skips conflicts.
- **Bounded concurrency** — at most `MaximumConcurrentJobs` jobs per API instance (semaphore). Several API
  instances can share the queue safely (SKIP LOCKED + leases), although only single-instance operation was tested.

## Retry and recovery

| Category | Retryable | Notes |
| --- | :---: | --- |
| DatabaseFailure, StorageFailure, ExtractionTimeout, UnexpectedFailure | yes | Back to Pending after `RetryDelaySeconds × attempt`; Failed when `MaximumAttempts` is reached |
| FileNotFound, IntegrityCheckFailed, UnsupportedFormat, InvalidDocument, PasswordProtected, NoExtractableText, ProcessingLimitExceeded | no | Failed after one attempt |
| RequiresOcr | no | Terminal `RequiresOcr` status |
| ProcessingInterrupted | via recovery | Lease expired (worker crashed); Pending again, or Failed when attempts are exhausted |

- **Crash recovery** — at startup and every `min(LeaseDuration/2, 30 s)` the worker runs `RecoverAbandonedAsync`
  (`SELECT … WHERE Status='Processing' AND LeaseExpiresAtUtc <= now FOR UPDATE SKIP LOCKED`), applies
  `RecoverAbandoned` and audits `processing.recovered`. Verified at runtime by restarting after a simulated crash.
- **Graceful shutdown** — on host stop, running jobs are cancelled and released to Pending *without consuming an
  attempt*; if the release fails the lease expiry recovers them.
- **Restart** — Pending jobs are just rows: a new API process claims them (tested and verified at runtime).
- **Disabled worker** — `DocumentProcessing:Enabled=false` stops claiming; uploads still create Pending jobs.
- No infinite loops: attempts are bounded (1–10), the worker backs off exponentially (up to 60 s) when polling fails
  (e.g. database down or unmigrated), and a Pending job with no attempts left is never claimed.

## Idempotency and atomic publication

Results are staged in memory and published in one transaction: supersede previous active result → insert result,
blocks and chunks → job Completed (with `ResultId`). Either everything becomes visible or nothing does. Processing a
job twice cannot create duplicate active chunks (second run has no lease; tested), and a failed reprocess leaves the
previous generation active (tested with a tampered file).

## Audit events

`processing.scheduled` (upload/new version/schedule, actor = requester), `processing.started` (each attempt, actor
`system`), `processing.completed`, `processing.failed` (with `failureCode`, `attempt`, `willRetry`),
`processing.ocr_required`, `processing.retry_requested`, `processing.reprocess_requested`, `processing.cancelled`,
`processing.backfill_scheduled` (one record per batch with counts), `processing.recovered`. Entity: `Document` +
document id; metadata: version id, job id, generation and safe counts. Never text, file names of chunks, paths or
parser messages. Polling itself is not audited.
