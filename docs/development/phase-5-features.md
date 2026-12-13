# Phase 5 features, API and configuration

Reference for the features added in Phase 5 (milestones 5.5, 5.7, 5.9, 5.10, 5.11, 5.12). Security hardening (5.2)
and AI security (5.3) are in `docs/security/phase-5-security-assessment.md`, `docs/security/malware-scanning.md` and
`docs/security/ai-security.md`; AI evaluation (5.8) in `docs/architecture/ai-evaluation.md`. Not implemented in
Phase 5 (owner decision): 5.4 approval workflows, 5.6 governance, 5.13 .NET 10, 5.14 reliability, 5.15 UI redesign.

## 5.12 Optional two-factor authentication (TOTP)

* **My profile → Security** (`/Security`): set up with the current password → QR code (generated **locally** by the web
  host with QRCoder; secret never sent to an external QR service) and manual key → confirm with a current code → ten
  recovery codes shown **once** (copy/print; never shown again, never visible to administrators).
* Sign-in: password step → `202` with a challenge (no session) → `/Account/LoginMfa` accepts a 6-digit code or a recovery
  code → session. The challenge lasts `Mfa:ChallengeLifetimeMinutes` (5), allows 5 attempts and becomes invalid when the
  security stamp changes. Wrong codes count toward Identity lockout (5 attempts / 15 min).
* Codes: RFC 6238 (SHA-1, 6 digits, 30 s, ±1 step); a code for the last accepted step or earlier is refused (replay).
* Turn off / new recovery codes: current password **and** a current code (or a recovery code).
* Administrator → Users → user: shows whether MFA is on; **Reset two-factor authentication** (administrator password +
  optional reason) removes the authenticator and recovery codes, ends the user's sessions, notifies the user and is
  audited. Administrators cannot see keys or codes. An administrator cannot reset their own MFA this way.
* Turning MFA on or off revokes the user's other sessions. A password reset does **not** turn MFA off.
* MFA is **optional**; organization-wide enforcement was not introduced (needs owner approval).
* Storage: Identity user tokens (`AspNetUserTokens`, provider `[SPI.Mfa]`): authenticator key encrypted with ASP.NET Core
  Data Protection, pending setup key (expires after `Mfa:SetupLifetimeMinutes`, 15), recovery codes as SHA-256 hashes,
  last accepted time step. Challenges in `MfaLoginChallenges` (SHA-256 of the token only).

## 5.5 Version comparison

* Document page → **Compare versions** (needs **Download** access; for others the page/endpoint is "not found").
* Deterministic, no model: the extracted blocks (headings, paragraphs, list items, table rows) of the two versions are
  aligned with Myers' O(ND) algorithm on whitespace-normalized text; similar removed+added pairs (word similarity ≥ 0.5)
  become **modified** with a word-level diff. Beyond 2000 block edits the remainder is shown as removed+added and the
  result is flagged **approximate**.
* Side-by-side view with old/new locations (page, section), `<del>`/`<ins>` markup **plus text labels** ("Removed",
  "Added", "Modified" — not colour only), statistics (blocks added/removed/modified/unchanged, words added/removed),
  numbered changes with previous/next navigation, **changes-only** mode (unchanged runs collapsed), paging (100 rows,
  ≤ 200).
* Warnings: identical files, different pipeline versions, OCR-derived text (recognition errors can look like changes),
  approximate alignment; a version without extracted text is shown as "not comparable" with the reason.
* Arabic and mixed text: word diff on Unicode letters/digits; text rendered with `dir="auto"`.
* Archived documents: administrators only (employees lose access). Permanently deleted documents: not found.
* **Optional AI summary** (button; only when AI is enabled): the first 40 changes (600 characters per side) of the two
  versions are sent to the local model as labelled data; statements without a valid change label are dropped; result
  shown with an "AI-generated, may be wrong" notice; never stored; never used by the assistant. Historical versions are
  still never retrieved by normal assistant conversations.

## 5.7 Advanced search

* **Search** in the sidebar (`/Search`). Modes: **keyword** (PostgreSQL full-text search over chunks + title/metadata
  match), **semantic** (local `bge-m3` embeddings), **hybrid** (default; reciprocal rank fusion). If semantic search is
  unavailable (AI off, model down, documents not indexed) the search falls back to keyword and says so.
* Filters: category, format (PDF/DOCX), language (English/Arabic), updated from/to, publication identifier, status
  (administrators: Active/Archived/All; employees: Active only), processing status (**administrators only**:
  processed / not processed / failed). Sorting: relevance, newest, oldest, title. Pagination.
* Results: title, category, classification, identifier, format, version, updated date, what matched, a snippet with
  the search words highlighted (encoded text inside `<mark>`) and its page/section. **No score is shown** (similarity is
  not confidence).
* Authorization first: candidates are `FilterReadable` + filters; content search runs only over the assistant's scope
  (current version, active result) intersected with those candidates **inside the SQL**; counts come from authorized
  results only. Historical versions are not searched.
* Limits: query ≤ 300 characters; 200 candidate chunks; semantic mode keeps the 30 closest documents; 30 searches per
  minute per user.

## 5.11 Notifications

* Bell in the header with the unread count; **Notifications** page (all/unread, open, mark read/unread, mark all
  read); **Preferences** (in-app and e-mail per category).
* Categories and events: **Documents** (document added — aggregated while unread, document updated, new version),
  **Access** (access granted), **Security** (password changed, MFA turned on/off, recovery codes regenerated, MFA reset by
  an administrator — always shown in the application), **Operations** (administrators only: processing failed, OCR issue,
  indexing failed).
* Recipients are computed with `DocumentAccessPolicy` per user at publication time; the actor is not notified of their
  own action. Document titles are resolved **when displayed** and only if the user can still read the document; a
  notification about a document that became unreadable disappears (open → not found).
* Repeated events with the same key update one unread notification (count) instead of creating many; no extra e-mail.
* E-mail: fixed texts without document titles, content or identifiers; queued (failures never affect the operation);
  default on for Security only; only sent when e-mail is configured.
* Not implemented (excluded by the brief): approval notifications, review-date reminders, governance workflows.

## 5.10 Employee dashboard and bookmarks

* **Save** / **Saved · remove** on the document page; **Saved documents** page. A bookmark never grants access: adding
  requires current read access; lists show only documents the user can read now and that are active (archived ones
  reappear on restore).
* Dashboard: accessible documents and categories, recently updated documents, documents per category, recent
  conversations (own), saved documents, unread notifications, assistant availability, quick search. Every figure is
  filtered by the user's access.

## 5.9 Administrator dashboard

Database-backed figures only: users (active, pending invitations, administrators/employees, users with MFA), documents
**and versions** (separately), restricted and confidential documents, recently uploaded and recently updated documents,
processing and OCR state, indexing (indexed / pending / failed), AI status and models, answers in the last 7 days,
evaluation datasets and the latest run, security events in the last 7 days, with links to the detailed pages.

## API endpoints added (all under `/api/v1`, JSON, session bearer)

| Method | Path | Access | Notes |
| --- | --- | --- | --- |
| POST | `auth/login` | anonymous | **Changed**: `200 LoginResponse` or `202 MfaChallengeResponse` |
| POST | `auth/login/mfa` | anonymous | Second step; MFA limiter |
| GET | `profile/mfa` | user | Status |
| POST/GET | `profile/mfa/setup` | user | Begin (password) / show pending setup |
| POST | `profile/mfa/setup/confirm` | user | Returns recovery codes once |
| POST | `profile/mfa/disable` | user | Password + code |
| POST | `profile/mfa/recovery-codes` | user | Password + code; new codes |
| POST | `users/{id}/mfa/reset` | administrator | Administrator password; 204, no secrets |
| GET | `notifications`, `notifications/unread-count` | user | Own notifications, re-authorized |
| POST | `notifications/{id}/open`, `notifications/{id}/read-state`, `notifications/read-all` | user | |
| GET/PUT | `notifications/preferences` | user | Operations category for administrators only |
| GET | `bookmarks` | user | |
| PUT/DELETE | `documents/{id}/bookmark` | user | 404 for unreadable documents |
| GET | `documents/{id}/compare?from&to&changesOnly&page&pageSize&change` | Download access | Search limiter |
| POST | `documents/{id}/compare/summary?from&to` | Download access, AI on | Assistant limiter |
| GET | `search?q&mode&categoryId&format&language&updatedFrom&updatedTo&identifier&status&processing&sort&page&pageSize` | user | Search limiter |
| GET | `dashboard/administrator`, `dashboard/employee` | admin / user | **Extended** with `Details` |
| GET/POST | `admin/evaluation/datasets`, `admin/evaluation/datasets/{id}` | administrator | Creation: 4 MiB body, evaluation limiter |
| GET/POST | `admin/evaluation/runs`, `admin/evaluation/runs/{id}`, `admin/evaluation/runs/{id}/cancel` | administrator | |
| GET | `admin/evaluation/runs/{id}/results`, `admin/evaluation/runs/{id}/results.csv` | administrator | |
| PUT | `admin/evaluation/results/{id}/review` | administrator | |
| GET | `admin/evaluation/compare?baseline&candidate` | administrator | |
| GET | `admin/evaluation/analytics`, `admin/evaluation/analytics.csv` | administrator | Aggregates only |

Contract changes: `CurrentUserResponse`, `ProfileResponse`, `UserSummaryResponse`, `UserDetailsResponse` gain
`TwoFactorEnabled`; `DocumentDetailsResponse` gains `IsBookmarked`; dashboard responses gain `Details` (all with defaults,
backwards compatible). Every endpoint without `[LargeRequestBody]` accepts at most 1 MiB.

## Configuration added (`src/SecurityPolicy.Api/appsettings.json`)

| Section / key | Default | Purpose |
| --- | --- | --- |
| `RateLimiting:MfaPermitsPer5Minutes` | 10 | Per IP: MFA sign-in step and MFA management |
| `RateLimiting:SearchPermitsPerMinute` | 30 | Per user: search and comparison |
| `RateLimiting:DocumentOperationPermitsPerMinute` | 20 | Per user: upload, new version, reprocess/retry/backfill, indexing operations |
| `RateLimiting:EvaluationPermitsPer10Minutes` | 10 | Per user: dataset and run creation |
| `Mfa:Issuer` | VirtuThinko Security Policy Intelligence | Shown in authenticator apps |
| `Mfa:ChallengeLifetimeMinutes` / `SetupLifetimeMinutes` | 5 / 15 | |
| `MalwareScanning:*` | `Enabled=false`, `FailClosed=true`, `127.0.0.1:3310`, 60 s | See `docs/security/malware-scanning.md` |
| `Search:CandidateChunks` / `SemanticDocuments` / `SnippetLength` / `QueryMaximumLength` | 200 / 30 / 280 / 300 | |
| `Evaluation:WorkerEnabled` / `PollIntervalSeconds` | true / 10 | Background evaluation worker |

No configuration was added to the Web host. New Web dependency: **QRCoder 1.9.0** (MIT).

## Database (migration `20261204150934_Phase5SecurityAndFeatures`, additive)

New tables: `DocumentBookmarks`, `Notifications`, `NotificationPreferences`, `MfaLoginChallenges`, `EvaluationDatasets`,
`EvaluationCases`, `EvaluationRuns`, `EvaluationResults`. New columns on `DocumentVersions`: `MalwareScanStatus`
(default `NotScanned`), `MalwareScanEngine`, `MalwareScannedAtUtc`. Details in `docs/database/schema.md`.
