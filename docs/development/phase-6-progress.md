# Phase 6 progress record

Chronological record of Phase 6 work (2026-12-13). Plan: [phase-6-plan.md](phase-6-plan.md). Final state:
[phase-6-handover.md](phase-6-handover.md). Historical (Phase 4/5) results are quoted only as baselines and are labelled
as such; every Phase 6 number below was measured in this phase.

## Test environment (measured, not copied from earlier reports)

| Item | Value |
| --- | --- |
| CPU / RAM | AMD Ryzen 9 9900X (12 cores / 24 threads), 61.7 GB |
| GPU | NVIDIA GeForce RTX 5070, 12 GB (driver 621.47) — used by Ollama |
| OS | Windows 11 Pro 10.0.26300 |
| Docker | Docker Desktop, engine 29.10.1 (VM: 24 CPUs, 30.2 GiB) |
| .NET | SDK 9.0.312 (`global.json`), target `net9.0`; Linux replica SDK 9.0.321 |
| PostgreSQL / pgvector | 17.12 / 0.8.7 (`pgvector/pgvector:pg17-trixie`) |
| Ollama | 0.40.19; generation `gemma4:e4b-it-qat`, embeddings `bge-m3` (1024 dimensions); settings from `appsettings.json` (User Secrets contain no AI keys — checked by key name only) |
| Browser | Microsoft Edge (installed) driven by Playwright 1.66 (`playwright-core`, installed in a scratch folder, not in the repository) |

## Steps

| # | Step | Result |
| --- | --- | --- |
| 1 | Repository review (git, workflow, docs, RTM, manual guides, dev DB read-only, models) | HEAD `d4fb201`, clean tree. Manual guides: Phase 4 = 128 (116 + 12), Phase 5 = 66 — counts confirmed. Dev DB has the Phase 5 migration; 100 documents, 108 versions, 34,883 chunks/embeddings, 0 evaluation records |
| 2 | Reproduce the CI failure (exact CI command, Linux container) | 17 / 8 passed / **9 failed** — identical to GitHub Actions. Windows: 17/17 (also with User Secrets hidden) |
| 3 | Root cause | `EvaluationWorker` startup recovery not guarded → `StopHost` on an unreachable database; instant refusal on Linux vs ~2 s on Windows. Defect **P6-D01** |
| 4 | Fix + regression test | Worker retries recovery; `WorkerResilienceTests` (2) fail on the old code, pass on the fix |
| 5 | Further CI gaps found | Four Arabic/Unicode PDF unit tests skipped on Linux (no font) → `fonts-dejavu-core`; real-OCR test always skipped under Release (hard-coded Debug path) → fixed; new High advisory GHSA-jhxf-6qff-p2jg on `Microsoft.Bcl.Cryptography` 10.0.13 (transitive via MailKit/MimeKit) → pinned 10.0.16, defect **P6-D02** |
| 6 | Workflow update | Node 24 action majors (verified in each `action.yml`), formatting, vulnerability check, TRX artifacts, skip/fail result check, diagnostics |
| 7 | Linux replica of the whole updated workflow (Docker-in-Docker) | **634 passed, 0 failed, 1 allowed skip** (unit 457, HTTP 17, database 160 + real-OCR skip); format clean; no vulnerable packages |
| 8 | Windows baseline, `SPI_REQUIRE_DOCKER=true`, `SPI_REQUIRE_OCR=true` | **635 passed, 0 failed, 0 skipped** (unit 457, integration 178 incl. real Tesseract OCR) |
| 9 | Isolated environment for real-service work | Read-only `pg_dump` of the dev DB → throwaway container `spi-p6-copy` (127.0.0.1:5434, random password, never printed); document files copied to a scratch folder; API (7102) and Web (7101) started in the `Testing` environment (no User Secrets) against the copy — verified: all their connections are to `spi_p6_copy`. Fictional accounts `eval.admin@example.test` / `eval.employee@example.test` created **in the copy only** |
| 10 | Offline real-model evaluation (`tests/SecurityPolicy.Evaluation`, fictional corpus, own container on 55433) | Retrieval: held-out hybrid Hit@5 **97.1 %**, LabelRecall@5 **95.6 %** (hybrid+understanding 98.5 % / 97.1 %); 0 unauthorized and 0 superseded chunks in 112 × 5 modes. Questions **104/112** (held-out **76/80**); conversations **83/86** (held-out **64/67**); citations resolvable 198/198; forbidden content 0. Reports in `docs/evaluation/phase-6/offline/` |
| 11 | HTTP security probe on the isolated API/Web (`scripts/evaluation/security-probe.sh`) | **65/65** after two probe corrections (not product changes): email diagnostics answer 404 by design while disabled; comparison validates the two version ids (identical 400 for restricted, random and readable ids — no existence oracle) before authorization, so the probe now sends two distinct ids and gets 404. Assistant (6/min) and search (30/min) per-user limits confirmed (429) |
| 12 | Real-world acceptance tests on the restored copy (`chat`, 109 automatable of 128) | 0 restricted citations/disclosures; developer review 87 pass · 2 partial · 18 fail of 107; grants (2/2) and revocation verified |
| 13 | Browser run (Playwright + Edge, 3 widths, 2 roles) | First run unstyled — test-setup artefact (non-Development `dotnet run`; Web re-run from `dotnet publish` output). Then: **P6-D05** (CSP inline style, dataset page) and **P6-D06** (horizontal overflow on 15 page views) found and fixed with tests; final run 86/86 clean, 234 links, 0 broken |
| 14 | In-app AI evaluation with the real model | Dataset (20), two runs 17/20 each, human review kept separate, comparison, CSV, cancellation |
| 15 | Performance and concurrency (isolated API, per-user limits raised for measurement only) | Search p95 ≤ 141 ms; assistant warm p50 4.4 s / p95 9.2 s, cold 10.7 s; 1/2/5/10 users with 0 errors |
| 16 | Fault injection | Ollama down, model missing, database stopped, API start without database (P6-D01 verified at runtime), disconnect, run cancellation — all as designed |
| 17 | Citation page fidelity against the original PDFs | 38/47 exact quote on a cited page; label sanity 47/49 |
| 18 | Final regression (Windows, Docker + OCR required) | **638 passed, 0 failed, 0 skipped**; build 0 warnings; format clean; no vulnerable packages |
| 19 | Reports | Evaluation report, security verification, requirements verification, defect register, owner guide, handover; README, project handover and CLAUDE.md updated |
| 20 | Linux CI replica with all final changes | **637 passed, 0 failed, 1 allowed skip** (unit 460, HTTP 17, database 160); helper containers removed |
