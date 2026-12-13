# Phase 5 — Requirements review, gap analysis and implementation plan (Milestone 5.1)

Prepared 2026-12-04 at the start of Phase 5. **This is a plan, not evidence of completion**: implementation status is
tracked in [phase-5-progress.md](phase-5-progress.md) and the final state in [phase-5-handover.md](phase-5-handover.md).

## 1. Sources reviewed

| Source | Status |
| --- | --- |
| Original project proposal | **Not in the repository.** The requirements below come from the owner's Phase 5 brief (section 4 "Original Project Requirements"), which summarises the proposal. The proposal document should be added to the thesis appendix by the owner. |
| `CLAUDE.md`, `README.md`, `docs/development/project-handover.md` | Read |
| Phase 2–4 verification, refinement and handover reports, `phase-4-final-handover.md`, `phase-4-manual-acceptance-tests.md`, `phase-4-refinement-report.md`, `document-processing-configuration.md`, `ai-configuration.md` | Read |
| Architecture (`architecture`, `authorization-model`, `authentication-flow`, `rag-pipeline`, `hybrid-retrieval`, `ocr`, `publication-identifiers`), `security-design.md`, `ai-security.md`, `schema.md`, `design-system.md` | Read |
| Source code: Domain, Application, Infrastructure, Api, Web, OcrWorker; tools (DatasetTool), tests (unit, integration, evaluation, benchmarks) | Read (all controllers, services, policies, retrieval, assistant, contracts, views used below) |
| Git status at start | Clean working tree on `main` (last commit `9e5c971 Phase 4 - AI integration`); nothing uncommitted to preserve |
| Live development database (read-only queries) | All six migrations applied including `Phase4PublicationIdentifiersAndOcr`; 100 documents (all **Active** — the brief mentions one archived document; none is archived now, so nothing was changed), 108 versions (8 documents with historical editions), 2 users, 5 conversations, 91 documents with publication identifiers, every current version on `spi-pipeline-3.0` |

## 2. Classification legend

**Verified** = implemented and verified by automated tests and/or recorded measurements · **Needs verification** =
implemented, owner acceptance pending · **Partial** · **Missing** · **Deferred** · **Blocked**.
Source: **P** = original proposal objective, **O** = optional proposal feature, **E** = newly approved Phase 5
enhancement, **Ph1–4** = earlier phase scope.

## 3. Requirements traceability matrix

| ID | Requirement | Src | Existing implementation (files) | Existing tests | State at start of Phase 5 | Gap / proposed action | Pri |
| --- | --- | --- | --- | --- | --- | --- | --- |
| R01 | Structured cybersecurity knowledge base (categories, metadata, versions) | P | `Domain/Documents/Document.cs`, `DocumentService`, `CategoryService`, Admin Documents/Categories views | Phase2 `DocumentTests`, Phase4 `CategoryDeletionTests` | Verified | None — preserve | — |
| R02 | Document categorization, ownership, access levels (classification + grants) | P | `DocumentAccessPolicy`, permissions page | Phase2 `AuthorizationTests`, `DocumentTests` | Verified | None — preserve; reuse the policy in every new feature | — |
| R03 | Secure authentication (Identity, lockout, sessions, reset, invitations, verification) | P | `AuthService`, `SessionService`, `AccountService`, Web `AccountController` | Phase2 `AuthenticationTests`, `AccountFlowTests`, `WebFlowTests` | Verified (owner accepted Phase 2) | 5.2 review; 5.12 adds MFA | High |
| R04 | Role-based authorization (Administrator / Employee), deny by default | P | `RequireAuthenticatedSessionConvention`, `Administrator` policy, service re-checks | `AuthorizationTests` | Verified | Apply to every new endpoint; add regression tests | High |
| R05 | Upload, extraction and indexing (PDF/DOCX, OCR, chunks, embeddings) | P | Phase 3/4 pipeline, `SecurityPolicy.OcrWorker` | Phase3/Phase4 processing, OCR, indexing tests | Verified (tests); owner acceptance pending | None — preserve pipeline `spi-pipeline-3.0` | — |
| R06 | AI question answering with RAG | P | `AssistantService`, `RetrievalService`, `QueryUnderstanding` | Phase4 assistant/conversation tests; evaluation tool | Needs verification (manual acceptance pending) | Preserve; reuse for evaluation runs | — |
| R07 | Verifiable source citations | P | `MessageCitation`, `ResolveCitationsAsync`, Source page | `AssistantScenarioTests`, `AssistantWebTests` | Needs verification | Preserve | — |
| R08 | Evidence-based answers, explicit insufficient-evidence replies | P | `AnswerValidator`, fixed replies | `AnswerUnitTests`, scenarios | Needs verification | Preserve | — |
| R09 | Assessment of AI answer accuracy (correctness, citations, unsupported answers) | P | Offline CLI `tests/SecurityPolicy.Evaluation` (fictional corpus; reports as files) | Evaluation runs recorded in Phase 4 reports | Partial — no in-application recording, review or comparison | **5.8** evaluation datasets, runs, metrics, human review, comparison, exports | High |
| R10 | Assessment of retrieval and model suitability | P | Evaluation CLI `retrieval`/`rag` modes, `phase-4-retrieval-evaluation.md` | — | Partial (CLI only) | **5.8** retrieval accuracy metric + imported CLI runs | Med |
| R11 | Protection against unauthorized access | P | Access policy, 404 on unreadable, retrieval scope inside SQL | Many integration tests | Verified for Phases 1–4 | **5.2** review; every Phase 5 feature gets authorization tests | Critical |
| R12 | Protection against prompt injection | P | Evidence-as-data prompt, server labels, validator, fixed replies | Injection scenarios (Phase 4) | Partial (model-dependent part acknowledged) | **5.3** regression tests + documentation of enforced vs model-dependent guarantees | High |
| R13 | Prevention of information leakage | P | Re-authorized citations, hidden answers, no content in logs/audit | Scenario/visibility tests | Verified | **5.3**/**5.11**/**5.10**: notifications, bookmarks, search and comparison must not leak | Critical |
| R14 | Technical documentation | P | `docs/**` | — | Partial (complete for Phases 1–4) | Update for Phase 5; final consolidation in the final documentation phase | Med |
| R15 | Prompt library | P | Prompts in code (`AnswerPrompt`, `QueryUnderstanding`), described in `rag-pipeline.md` | — | Partial — no standalone prompt library document | **Remains for the final documentation phase** (Phase 5 adds the change-summary prompt and documents it) | Low |
| R16 | Human review guidelines | P | — | — | Missing | **5.8** in-app human review workflow + reviewer guidance in `docs/architecture/ai-evaluation.md`; full guideline document in the final documentation phase | Med |
| R17 | Recommendations for future improvements | P | Limitations sections in handovers | — | Partial | Maintained in the Phase 5 handover; final document later | Low |
| R18 | Semantic or hybrid search | O | Hybrid retrieval inside the assistant only | Retrieval unit/integration tests | Partial — no standalone search | **5.7** advanced document search reusing `ISearchIndex` and `RetrievalScopeResolver` | High |
| R19 | Document version comparison | O | Version history only (`_VersionTable`) | — | Missing | **5.5** | High |
| R20 | Document approval workflows | O | — | — | **Deferred (5.4)** | Not implemented in Phase 5 | — |
| R21 | AI evaluation dashboard | O | — | — | Missing | **5.8** | High |
| R22 | Security hardening review | E | Phase 1–4 controls (`security-design.md`) | — | Partial | **5.2** findings and fixes (section 4) | High |
| R23 | Malware scanning of uploads | E/Ph2 | Not implemented (documented) | — | Missing | **5.2** evaluation; local scanner integration point, approval needed before deploying a scanner (section 4) | High |
| R24 | Administrator dashboard | E | `DashboardService.GetAdministratorAsync`, `Dashboard/Administrator.cshtml` | `WebTests` (render) | Partial (users, documents, processing, audit) | **5.9** versions, restricted counts, roles, MFA, recent docs, OCR/indexing, AI overview, evaluation link | Med |
| R25 | Employee dashboard | E | `Dashboard/Employee.cshtml` (counts, recent documents) | — | Partial | **5.10** conversations, categories, recently updated, bookmarks, notifications, search | Med |
| R26 | Document bookmarks | E | — | — | Missing | **5.10** | Med |
| R27 | In-application notifications (+ email, preferences) | E | Email infrastructure only | — | Missing | **5.11** | Med |
| R28 | Two-factor authentication (TOTP, recovery codes) | E | Identity token providers registered (`AddDefaultTokenProviders`), unused | — | Missing | **5.12** | High |
| R29 | Answer feedback (positive/negative) | E (5.8) | `ConversationMessage.Feedback`, Assistant view buttons | — | **Already implemented** | Reuse in operational analytics; no duplicate | — |
| R30 | Document governance (owners workflow, review dates) | E | Owner/ classification fields only | — | **Deferred (5.6)** | Preserve existing fields | — |
| R31 | .NET 10 LTS upgrade | E | net9.0 | — | **Deferred (5.13)** | Keep net9.0 | — |
| R32 | Reliability/maintenance (backup, health monitoring) | E | Health endpoints, manual backup procedure | — | **Deferred (5.14)** | Reuse existing health/status only | — |
| R33 | Application-wide UI redesign | E | Design system | — | **Deferred (5.15)** | New pages follow the design system | — |
| R34 | Phase 4 manual acceptance (116 required + 12 Arabic) | Ph4 | `phase-4-manual-acceptance-tests.md` | — | **Needs verification (owner)** — not completed | Preserve; never edit the independent questions | — |
| R35 | Arabic support and RTL | Ph4 | `dir="auto"`, Arabic FTS config, bilingual replies | Arabic unit/evaluation categories | Verified (regression); optimisation **deferred** | Preserve; new text views use `dir="auto"` | — |

### Duplicated functionality, incomplete implementations, inconsistencies found

1. **Answer feedback already exists** (Helpful/NotHelpful stored on assistant messages): 5.8 reuses it instead of adding a
   second mechanism.
2. **Evaluation is CLI-only** and writes Markdown/JSON files; results cannot be reviewed or compared in the application.
   5.8 planned an import path for those JSON files. *Not implemented* (see the handover backlog): the in-application evaluation scores its own runs; the CLI keeps its own reports.
3. **Hybrid search exists only inside the assistant.** 5.7 reuses `RetrievalScopeResolver` (authorization) and the
   `ISearchIndex` primitives rather than building a second search stack.
4. The admin dashboard shows *documents* but never *versions*; the brief requires document and version counts to be
   clearly distinguished (5.9).
5. The API's Kestrel body-size limit is the upload limit (50 MiB in Development) for **every** endpoint (5.2 finding F1).
6. `LoginResponse` always contains a session token; MFA needs a second step that issues no session before the second
   factor (5.12).
7. The brief's dataset description mentions one archived document; the live database has none archived now
   (informational, nothing changed).

## 4. Security review findings (input to 5.2/5.3)

| # | Finding | Severity | Action |
| --- | --- | --- | --- |
| F1 | All API endpoints accept request bodies up to the upload limit (50 MiB Development) | Medium | Default 1 MiB per request; only the upload endpoints (and evaluation dataset creation, 4 MiB) get larger limits — *implemented as planned except the size (4 MiB)* |
| F2 | No second authentication factor | High | 5.12 optional TOTP MFA with hashed recovery codes and encrypted authenticator keys |
| F3 | Uploads are not malware-scanned | High | Scanner abstraction with status per version and fail-closed option; a local ClamAV (clamd) adapter, **disabled until the owner approves deploying the scanner** (approval request in the handover) |
| F4 | Expensive administrator operations (upload, reprocess, batch, backfill, indexing batch) have no rate limit | Low | Per-user "administrative operations" limiter |
| F5 | New search, comparison-summary, MFA and evaluation endpoints need limits | Medium | Search per user; MFA per IP + per-challenge attempts + Identity lockout; summary uses the assistant limiter; evaluation runs are queued one at a time |
| F6 | Browser isolation headers (`Cross-Origin-Opener-Policy`, `Cross-Origin-Resource-Policy`) absent | Low | Add to the MVC security headers |
| F7 | Invitation validation reveals "already used" for a known user id without checking the token | Low (needs an unguessable GUID) | Accepted and documented: after acceptance the token can no longer be verified, and the message is needed for usability |
| F8 | Inactive account with the correct password gets a distinct message | Low (requires the password) | Accepted (existing documented decision) |
| F9 | Recovery codes and authenticator keys would be stored in plain text by the default Identity store | Medium (new with 5.12) | *Implemented without a custom store*: Identity user tokens under provider `[SPI.Mfa]`; recovery codes as SHA-256 hashes, authenticator key protected with ASP.NET Core Data Protection |
| F10 | TOTP codes are valid for ±1 time step and Identity does not prevent replay | Medium (new with 5.12) | *Implemented as*: single-use challenges and storage of the last accepted time step — a code for that step or earlier is refused |

Everything else reviewed (CSRF: global antiforgery; XSS: Razor encoding, strict CSP, no `Html.Raw` on untrusted
text; SQL injection: EF Core/parameterised Npgsql; open redirects: `IsLocalUrl`; IDOR: 404 for unreadable documents and
others' conversations; path traversal: random storage identifiers; overposting: DTO/view models; cookies: `__Host-`,
Secure, HttpOnly, SameSite; sessions: idle 30 min, absolute 8 h, stamp validation, revocation) was found adequate and is
re-verified by the existing and new tests.

## 5. Phase 5 implementation plan

Order chosen by dependency: the schema is designed once (one additive migration), security foundations first, then
features that the dashboards aggregate, then the dashboards, then evaluation, then verification and documentation.

| Step | Milestone | Depends on | Acceptance criteria |
| --- | --- | --- | --- |
| 1 | **5.1** this plan, RTM, progress record | — | Every requirement classified with action and priority |
| 2 | Schema: one additive migration `Phase5SecurityAndFeatures` (bookmarks, notifications, preferences, MFA challenges, evaluation datasets/cases/runs/results, version scan status) | 1 | Applies on a restored copy of the live database with all row counts unchanged; down migration drops only Phase 5 objects |
| 3 | **5.2** security hardening (F1, F3–F6), audit events | 2 | Tests: oversized JSON body rejected (413), headers present, limiter configured, infected upload rejected and audited (test scanner), scanner unavailable → configurable fail-closed |
| 4 | **5.12** MFA | 2, 3 | Enrollment needs password + valid code; login with MFA issues no session before the second factor; invalid/expired/replayed codes rejected; recovery codes single-use and hashed; disable/regenerate/reset need verification; admin reset audited and cannot reveal secrets; password reset keeps MFA; MVC and API consistent |
| 5 | **5.5** version comparison (+ optional AI summary) | 2 | Download-level access required for both versions; deterministic block diff with added/removed/modified/unchanged, statistics, change navigation, "changes only", large-document paging, OCR/pipeline warnings; AI summary validated against change labels, never cached, never available to normal RAG |
| 6 | **5.7** advanced search | — | Keyword/semantic/hybrid; filters; snippets with highlighting; authorization applied before results, counts and snippets in all modes; current versions only |
| 7 | **5.11** notifications | 2 | Events fan out only to users who can read the document; titles resolved at display time; aggregation during bulk imports; preferences; email without document metadata; failures never break the core operation |
| 8 | **5.10** employee dashboard + bookmarks | 6, 7 | All figures filtered by the caller's access; bookmarks never grant access and hide unreadable documents' metadata |
| 9 | **5.9** administrator dashboard | 7, 10 | Database-backed figures only; documents vs versions distinguished; links to detailed pages |
| 10 | **5.8** AI evaluation dashboard | 2 | Datasets (immutable versions, purpose: tuning/regression/acceptance), bounded background runs with progress and cancellation, deterministic scoring with defined denominators, human review separate from automated results, comparison with incomparability warnings, operational analytics from aggregates only, CSV exports protected against formula injection |
| 11 | **5.3** AI security verification | 5–10 | Regression tests: retrieval/search/comparison/evaluation authorization, conversation isolation and revocation, injection handling; document enforced vs model-dependent guarantees |
| 12 | Verification, migration rehearsal, documentation, manual acceptance guide, handover | all | Full test suite (Docker + OCR required) passes with no skips; build 0 warnings; `dotnet format` clean; vulnerability scan; rehearsal on a disposable copy |

Deferred and not implemented: 5.4, 5.6, 5.13, 5.14, 5.15 (see the handover).

## 6. Status at the end of Phase 5 implementation (2026-12-04)

Updated after implementation. States: **Implemented – tests pass** (automated evidence; owner acceptance pending),
**Partial**, **Not implemented**, **Deferred**. Nothing in Phase 5 is owner-accepted.

| ID | Requirement | State | Evidence / note |
| --- | --- | --- | --- |
| R03/R28 | Authentication + optional TOTP MFA | Implemented – tests pass | `MfaTests` (7), `MfaUnitTests`, `Phase5WebTests`; enforcement not enabled (owner decision) |
| R04/R11/R13 | Authorization and leakage protection in new features | Implemented – tests pass | `FeatureTests`, `EvaluationTests`, `Phase5WebTests` |
| R09/R10/R16/R21 | In-application AI evaluation, metrics, human review, comparison | Implemented – tests pass | `EvaluationTests`, `EvaluationUnitTests`; CLI JSON import **not implemented**; full human review guideline remains for the final documentation phase |
| R12 | Prompt-injection protection | Partial (model-dependent part) | `ai-security.md` Phase 5 section; Phase 4 tests unchanged and passing |
| R14 | Technical documentation | Implemented for Phase 5 | Documents listed in the handover |
| R15 | Prompt library | Not implemented | Final documentation phase |
| R17 | Recommendations | Partial | Handover backlog |
| R18 | Advanced search | Implemented – tests pass | `FeatureTests.SearchAppliesPermissionsBeforeResultsAndCounts`, snippet unit test |
| R19 | Version comparison (+ AI summary) | Implemented – tests pass | `TextDiffUnitTests`, `FeatureTests.ComparisonRequires…`; the summary's model output is not covered by automated quality tests |
| R20, R30, R31, R32, R33 | 5.4, 5.6, 5.13, 5.14, 5.15 | Deferred | Not started |
| R22 | Security hardening | Implemented – tests pass | `phase-5-security-assessment.md` (F1–F12) |
| R23 | Malware scanning | Partial | Integration + tests with a test double; **scanner not deployed, scanning disabled** pending owner approval |
| R24 | Administrator dashboard | Implemented – tests pass | `FeatureTests.BookmarksNeverRevealOrGrantAccess` (dashboard assertions), `Phase5WebTests` |
| R25/R26 | Employee dashboard + bookmarks | Implemented – tests pass | `FeatureTests` |
| R27 | Notifications | Implemented – tests pass | `FeatureTests` (2 notification tests), domain unit tests |
| R29 | Answer feedback | Reused | Counted in analytics |
| R34 | Phase 4 manual acceptance | Still open (owner) | Not affected |
| R35 | Arabic support | Preserved | Arabic diff unit test; no optimisation |
