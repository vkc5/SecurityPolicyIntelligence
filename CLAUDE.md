# CLAUDE.md — Security Policy Intelligence (VirtuThinko W.L.L.)

Internship project: employees will ask questions about security policies and get AI answers with verifiable
citations from documents they are authorized to read. **Never disclose content from documents a user cannot access.**
Start with `docs/development/project-handover.md` for the current state.

## Current phase

Phases 1–3 implemented (pipeline `spi-pipeline-3.0` since 2026-12-03, includes local OCR). Phase 4 implemented 2026-12-01, awaiting owner acceptance:
fully **local** AI (Ollama in Docker: `bge-m3` embeddings, `gemma4:e4b-it-qat` answers), pgvector, embedding jobs,
hybrid retrieval, validated citations, conversations, AI Assistant + Administration → AI and indexing. Start with
`docs/development/phase-4-handover.md`. Phase 4 refinement (2026-12-02, awaiting owner acceptance): query understanding,
conversational follow-ups, document-aware retrieval, structured answers, chat UI — see
`docs/development/phase-4-refinement-report.md`. Phase 4 final (2026-12-03, awaiting owner acceptance): publication identifiers,
local OCR (Tesseract out of process), attribution and requested-publication handling — see
`docs/development/phase-4-final-handover.md`. Arabic retrieval/answer optimization is deferred (keep Arabic support).
Phase 5 implemented 2026-12-04, **not accepted** (owner migration `Phase5SecurityAndFeatures` + manual acceptance pending): hardening,
optional TOTP MFA, version comparison, advanced search, notifications, bookmarks, dashboards, administrator AI evaluation — see
`docs/development/phase-5-handover.md`. 5.4, 5.6, 5.13–5.15 deferred.
Phase 6 (system testing and evaluation) completed 2026-12-13, **not accepted**: CI fix + workflow, 6 defects fixed (unstaged),
GitHub Actions not yet verified on GitHub — see `docs/development/phase-6-handover.md`. Do not start Phase 7 without the owner.
Hybrid AI enhancement implemented 2026-12-20, **not accepted** (migration `HybridAiProviders` applied to the dev DB 2026-12-20 with approval; minimal real
DeepSeek smoke test passed, fictional data only): administrator-selectable Local / Hybrid mode, DeepSeek for answer generation only — see
`docs/development/hybrid-ai-integration-handover.md`.

## Phase 4 rules

- Local AI only (owner decision) — **superseded for answer generation by the Hybrid AI decision (2026-12-20)**: Ollama stays
  loopback-only with no cloud model names; embeddings stay local. Development and tests still never send real company
  documents anywhere; evaluate only with fictional + public NIST documents.
- Every retrieval path is restricted to the scope from `RetrievalScopeResolver` (`FilterReadable`, active documents,
  current version, active result) inside the SQL; re-authorize citations on every display; unreadable → hidden/404.
- Model output is untrusted: only server-issued evidence labels, server-resolved locations, `AnswerValidator`; render as
  encoded text. Never log or audit questions, answers or chunk text.
- Vectors are compared only within one embedding space (`provider/model/dimensions`). Retrieval changes must be
  re-measured with `tests/SecurityPolicy.Evaluation` (tune on the tuning split only; never edit labels to raise scores).
- Test providers only with `Ai:AllowTestProviders` (tests). Integration tests use `pgvector/pgvector:pg17-trixie`.
- Query understanding output (`QueryPlan`) is untrusted and may only steer ranking inside the scope: titles map to
  scope entries only when the conversation refers to them; never let a plan, history or carried chunk widen the scope.
  Conversation context = visible answers only; an answer that used a hidden answer as context is hidden too.
- Answers render only through `AnswerRenderer` (encoded text, fixed tags, `**bold**` only). Small talk/help replies are
  fixed texts (`ConversationalReplies`), never model text. Do not copy held-out evaluation phrasings into prompts.
- Publication identifiers are administrator metadata (`Documents.PublicationIdentifier`, `AlternativeIdentifiers`); recognition
  (`PublicationIdentifiers`) is generic and limited to the caller's scope — never add publication-specific rules. Keep them
  distinct from control identifiers, system version numbers and requirement values; the validator may only set aside the
  identifiers of *cited* documents. An unavailable/unreadable named publication gets the fixed reply, never a substitute.
- OCR runs only in `SecurityPolicy.OcrWorker` (separate process: time/memory limits, cancellation kills it); never parse
  untrusted PDFs with native code in the API process. OCR text keeps provenance (`OcrConfidence` on blocks/chunks) and is
  labelled in citations; confidence is an indicator, not a guarantee. Never use an external OCR service.
- Evaluate with `tests/SecurityPolicy.Evaluation` (`questions.json` and `conversations.json`); `chat`/`explain` accept
  `--connection` only for restored copies (port 5433 and the dev databases are refused).

## Phase 5 rules

- MFA stays optional (no enforcement without owner approval). Authenticator keys only via `IMfaSecretProtector`, recovery codes only as
  hashes; administrators never see keys or codes; never log or audit codes. Login with MFA issues no session before the second factor.
- Malware scanning: local only (`IMalwareScanner`, loopback clamd), disabled until the owner approves deploying a scanner; never claim
  uploads are scanned while `MalwareScanning:Enabled=false`; file-signature validation is not malware scanning.
- New features reuse `DocumentAccessPolicy` / `RetrievalScopeResolver`: bookmarks never grant access, notifications are re-authorized on
  display, comparison needs Download level, search applies scope before results and counts and never shows scores. Historical versions
  stay out of normal RAG; the AI change summary is never stored.
- Evaluation: administrator only; deterministic scoring rules in `docs/architecture/ai-evaluation.md` must not be changed to raise scores;
  human review never overwrites automated verdicts; analytics are aggregates only (no access to private conversations); CSV exports go
  through `Csv.Field` (formula injection).
- Request bodies are limited to 1 MiB unless the endpoint has `[LargeRequestBody]`.

## Hybrid AI rules (2026-12-20)

- Owner decision: company approval to send passages of all classifications to DeepSeek (`deepseek-flash`) for **answer
  generation only**. Embeddings stay Ollama `bge-m3` (no cloud embeddings, no re-index, one index). Approval never widens
  authorization: only passages from the caller's `RetrievalScopeResolver` scope may be sent.
- Local mode makes **zero** external requests and never falls back to an external provider. Fallback DeepSeek → Ollama is
  administrator-controlled, off by default, Hybrid only, labelled with the actual provider.
- Generation goes through `IGenerationRouter` → `IGenerationSession` with one captured `GenerationProfile` per operation/run;
  no provider conditionals in controllers or views.
- DeepSeek key only from User Secrets / `Ai__DeepSeek__ApiKey`; never in the DB, appsettings, logs, responses, audit or UI.
  Never ask the owner for the key; never print User Secrets.
- Every billable attempt reserves its maximum cost through `IAiUsageLedger` before dispatch; usage rows hold metadata only.
  Never weaken the budget, never spend credit automatically: real DeepSeek calls (smoke tests, paid evaluations) only with
  the owner's explicit approval. Tests mock HTTP.

## Architecture (Clean Architecture, acyclic)

Domain ← Application ← Infrastructure; Api = composition root (references Application, Infrastructure, Contracts);
Web (MVC/Razor) references **only Contracts** and talks to the API via `PortalApiClient` — never to PostgreSQL or file
storage. Business rules live in Application services/Domain, not controllers or views. API returns Contracts DTOs only.

## Stack

C# / .NET 9 (SDK 9.0.312 via global.json — keep net9.0; upgrade only on request), ASP.NET Core MVC + Web API,
EF Core 9 + Npgsql, PostgreSQL 17 (Docker Compose), ASP.NET Core Identity, MailKit (Gmail SMTP), PdfPig, Open XML SDK,
xUnit. Plain CSS design system, no front-end framework or build.

## Commands

```powershell
dotnet restore --configfile NuGet.Config; dotnet build --no-restore
$env:SPI_REQUIRE_DOCKER='true'; dotnet test --no-build          # Docker required for Category=Database
$env:ASPNETCORE_ENVIRONMENT='Development'
dotnet ef migrations add <Name> --project src/SecurityPolicy.Infrastructure --startup-project src/SecurityPolicy.Api --output-dir Persistence/Migrations
dotnet ef database update --project src/SecurityPolicy.Infrastructure --startup-project src/SecurityPolicy.Api
dotnet run --project src/SecurityPolicy.Api --launch-profile https   # https://localhost:7002
dotnet run --project src/SecurityPolicy.Web --launch-profile https   # https://localhost:7001
dotnet format whitespace --verify-no-changes
powershell -File scripts\Initialize-LocalAi.ps1                    # Ollama + models (GPU if available)
powershell -File scripts\Initialize-Ocr.ps1                        # Tesseract language data + OCR worker self-test
dotnet run --project tests/SecurityPolicy.Evaluation -- setup|retrieval|rag|teardown --out C:\temp\spi-eval
```

## Database conventions

Application DB `securitypolicy_app_db` (container `securitypolicy-postgres`, port 5433). Never touch `securitypolicy_db`,
never reset databases or delete volumes. Additive migrations only, never applied at startup; convert new migration
files to file-scoped namespaces. UTC `timestamptz`, enums as strings, explicit FKs/checks/indexes, documents and
versions are archived, not deleted — except through the administrator-only permanent deletion of an **archived**
document (`DocumentDeletionService`: typed title confirmation, one transaction, derived answers removed, files deleted
after commit, audited). Category deletion (`CategoryService.DeleteAsync`, typed name) is allowed only when every
document in it is archived and deletes them through `DocumentDeletionService`. Never add another delete path.

## Security requirements

- Every document read path uses `DocumentAccessPolicy` (`FilterReadable` for queries, `Evaluate` for one document);
  unreadable → 404. Processing previews need Download level; employees see only coarse availability.
- Deny by default; administrator endpoints use the `Administrator` policy and services re-check the role.
- Uploaded files are untrusted: no client paths, checksum checks, limits, no DTD/external fetches, no execution.
- Never log or audit passwords, tokens, links with tokens, secrets or document/chunk text. Never print User Secrets.
- No real emails in tests (capturing sender) or verification (`Email__Enabled=false`). Use only fictional documents.
- Malware scanning is NOT active (integration exists, scanner not deployed, disabled) — never claim uploads are scanned.
- Chunk text is the citation source of truth: never alter it or its offsets; context for embeddings goes through
  `EmbeddingInput`. Changing extraction/chunking rules means bumping `PipelineVersion`; never reprocess automatically.

## UI conventions

Follow `docs/design/design-system.md` (VirtuThinko red #C00020/#8A0017, charcoal sidebar, `site.css` tokens, partials
`_EmptyState`, `_Pagination`, `_SortHeader`, `_ProcessingActions`, `@Html.Badge`, `@Html.Icon`). CSP forbids inline
scripts and styles. Admin pages live in the `Admin` area. Untrusted text is rendered encoded (no `Html.Raw`).

## Testing conventions

Unit tests (no I/O) + integration tests with WebApplicationFactory and disposable PostgreSQL (`[DockerFact]`,
`Category=Database`), one fresh database per test class. Fictional documents from `tests/Shared/TestDocuments.cs`.
Do not weaken tests; a run that prints no results is not a pass.

## Git — mandatory

The owner handles all Git/GitHub. Never create branches, stage, commit, push or pull. Read-only git commands only.
Leave changes unstaged. Reference repos (VirtuThinko portals) are read-only.

## Key documentation

`README.md` · `docs/development/{project-handover,setup,phase-2-verification,phase-3-verification,phase-3-refinement,phase-3-production-readiness,document-processing-benchmark,document-processing-configuration}.md` ·
`docs/architecture/{architecture,authorization-model,authentication-flow,document-processing-pipeline,processing-job-queue,document-chunking}.md` ·
`docs/database/schema.md` · `docs/security/security-design.md` · `docs/design/design-system.md` ·
Phase 4: `docs/development/{phase-4-plan,phase-4-progress,phase-4-handover,phase-4-verification,phase-4-retrieval-evaluation,phase-4-refinement-report,phase-4-real-world-dataset-report,phase-4-final-handover,phase-4-manual-acceptance-tests,ai-configuration}.md` ·
`docs/architecture/{ai-provider-architecture,embedding-indexing,hybrid-retrieval,rag-pipeline,ocr,publication-identifiers}.md` · `docs/security/ai-security.md` ·
Phase 5: `docs/development/{phase-5-plan,phase-5-progress,phase-5-features,phase-5-manual-acceptance-tests,phase-5-handover}.md` ·
`docs/architecture/ai-evaluation.md` · `docs/security/{phase-5-security-assessment,malware-scanning}.md` ·
Hybrid AI: `docs/development/{hybrid-ai-integration-plan,hybrid-ai-integration-progress,hybrid-ai-integration-handover,hybrid-ai-manual-acceptance-tests}.md` ·
Phase 6: `docs/development/{phase-6-plan,phase-6-progress,phase-6-ci-investigation,phase-6-evaluation-report,phase-6-security-verification,phase-6-requirements-verification,phase-6-defect-register,phase-6-owner-acceptance-guide,phase-6-handover}.md` · raw evidence `docs/evaluation/phase-6/`

## Known production limitations

.NET 9 out of support; no malware scanning; in-process document parsers (isolate in production); in-memory MVC
ticket store and email queue; MFA optional (not enforced); malware scanner not deployed; development secrets in User Secrets; database TLS, least-privilege roles,
backups, monitoring and dependency reviews outstanding; OCR worker is process-isolated, not sandboxed; OCR text can be wrong
(Arabic-Indic numbers especially); Phase 4: small local models can answer wrongly, prompt-injection
defences are not complete, Ollama runs on the API host, HNSW recall at scale unmeasured, query understanding adds ~1–1.5 s per message.
Do not claim production readiness.
