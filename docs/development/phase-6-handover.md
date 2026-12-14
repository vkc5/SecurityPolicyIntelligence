# Phase 6 handover — System testing and evaluation

Date: 2026-12-13. Status: **testing and evaluation complete; owner review, commit, GitHub Actions verification and
manual acceptance pending.** Phase 6 is not accepted, and nothing here claims production readiness. Phase 7 has not
been started.

## 1. What was done

| Milestone | Outcome | Document |
| --- | --- | --- |
| 6.0 CI failure of `d4fb201` | Root cause: the evaluation worker stopped the API host when the database was unreachable at start-up (instant on Linux). Fixed with regression tests. Workflow updated (Node 24 action majors, Release build, formatting, vulnerability check, unit/HTTP and database tests, TRX artifacts, skip/fail result check, diagnostics). Linux replica green | `phase-6-ci-investigation.md` |
| 6.1 Requirements | R01–R35 re-classified with Phase 6 evidence | `phase-6-requirements-verification.md` |
| 6.2–6.7, 6.9–6.12 Testing and evaluation | Full suite 638/0/0; retrieval, answers, citations, conversations with the real local models; performance and bounded concurrency; fault injection; browser run | `phase-6-evaluation-report.md` |
| 6.8 Security | 67/67 checks, 0 leaks, grant/revoke, dependency scan | `phase-6-security-verification.md` |
| Defects | P6-D01 … P6-D06 found and fixed (2 High, 3 Medium, 1 Low) | `phase-6-defect-register.md` |
| 6.13 Manual acceptance | Consolidated owner guide with priorities and developer pre-run results | `phase-6-owner-acceptance-guide.md` |
| Record | Chronology and environment | `phase-6-progress.md`, `phase-6-plan.md` |

## 2. Key results (all measured in Phase 6)

* Retrieval held-out hybrid Hit@5 97.1 %, LabelRecall@5 95.6 % (target ≥ 90 % met); 0 unauthorized / superseded chunks.
* Answers (fictional corpus) 104/112 (held-out 76/80), conversations 83/86 (held-out 64/67) — in line with the Phase 4/5 baselines.
* Real-world library (restored copy, 107 automatable acceptance tests): developer review 87 pass · 2 partial · 18 fail; 0 restricted
  citations or disclosures; Arabic regression track 3/10 (optimisation deferred).
* Assistant warm p50 4.4 s / p95 9.2 s; 1–10 concurrent users without errors (generation serialized, ~12 answers/min).
* Search p95 69/93/141 ms (keyword/semantic/hybrid); pages p95 ≤ 34 ms.
* Faults (Ollama down, model missing, database down, start-up without database, disconnects, run cancellation) handled as designed.
* Browser (Edge, three widths, two roles): 86/86 page views clean after fixes.

## 3. Changes in the working tree (unstaged, not committed)

Code and configuration:

| File | Change | Defect |
| --- | --- | --- |
| `src/SecurityPolicy.Infrastructure/Ai/EvaluationWorker.cs` | Recovery inside the guarded loop, retried until it succeeds | P6-D01 |
| `src/SecurityPolicy.Infrastructure/SecurityPolicy.Infrastructure.csproj` | Pin `Microsoft.Bcl.Cryptography` 10.0.16 | P6-D02 |
| `src/SecurityPolicy.Web/Areas/Admin/Views/Evaluation/CreateDataset.cshtml` | Validation summary only when invalid (no inline style) | P6-D05 |
| `src/SecurityPolicy.Web/wwwroot/css/site.css` | `.table-wrap` positioned, `minmax(0, 1fr)` grid tracks, wrapping card headers | P6-D06 |
| `.github/workflows/ci.yml` | Rewritten workflow | 6.0 |
| `tests/SecurityPolicy.IntegrationTests/Phase4/OcrPipelineTests.cs` | OCR worker path follows the build configuration | P6-D04 |
| `tests/SecurityPolicy.IntegrationTests/Phase5/Phase5WebTests.cs` | No inline styles on evaluation pages; error summary on invalid input | P6-D05 |
| `tests/SecurityPolicy.UnitTests/Phase6/WorkerResilienceTests.cs` (new) | 2 tests | P6-D01 |
| `tests/SecurityPolicy.UnitTests/Phase6/ResponsiveLayoutCssTests.cs` (new) | 3 guard tests | P6-D06 |
| `scripts/ci/check-test-results.py` (new) | TRX check used by CI (fails on failures, missing results, unexpected skips) | 6.0 |
| `scripts/evaluation/*` (new) | Security probe, acceptance converter and scorer, citation page check, performance script | Evidence tooling |

Documentation: `docs/development/phase-6-*.md` (8 files), `docs/evaluation/phase-6/` (raw evidence, ~7 MB of which ~4 MB are
screenshots — omit the screenshots from the commit if the repository should stay small). `README.md`,
`project-handover.md` and `CLAUDE.md` were updated to point to Phase 6.

No migration was added, no database was reset, nothing was re-processed or re-indexed, no model or framework was changed,
no external service was used, and malware scanning remains disabled.

## 4. Owner actions, in order

1. Review the diff; commit and push (the developer did not stage, commit or push).
2. Confirm the GitHub Actions run is green — **not verified yet**. If it fails, the uploaded `test-results` artifact and the
   job summary show which tests; `phase-6-ci-investigation.md` § 7 has the reproduction steps.
3. Confirm that `Phase5SecurityAndFeatures` is applied to the development database (a read-only check on 2026-12-13 found the
   Phase 5 tables present; Phase 6 applied no migration).
4. Manual acceptance following `phase-6-owner-acceptance-guide.md` (Phase 4 and Phase 5 guides).
5. Decide on the open items in § 6.

## 5. Notes for operators

* Run non-Development environments from `dotnet publish` output. With `dotnet run` from the build output in a non-Development
  environment, `MapStaticAssets` answers compressed CSS requests with an empty body (no static-web-assets manifest), so pages
  appear unstyled. Development (launch profile) and published output are correct.
* Assistant capacity on this hardware is ~12 answers/minute; beyond ~20 simultaneous questions the 120 s queue timeout would be
  reached (estimate). `Ai:Assistant:RequestsPerMinutePerUser` is validated to 1–600.
* The development container still holds older dump files from the owner's own earlier work in `/tmp` (not created in Phase 6,
  not touched).

## 6. Open items and recommendations (not done — need the owner)

| Item | Recommendation |
| --- | --- |
| Malware scanning not active | Uploaded documents are **not** malware-scanned. Decide whether to deploy the local scanner before any production use |
| MFA optional | Decide on enforcement for administrators at least |
| Answer quality gaps | Comparisons declined (AT-054/055), validation refusing valid answers (AT-119), ambiguity handling (AT-068), challenged answers turned into "conflict" (AT-071). Investigate with tuning data only — never with the acceptance questions |
| Arabic quality | 3/10 on the Arabic track; optimisation deferred by the owner |
| Database outage returns 500 | Consider 503 with `Retry-After` for database-unavailable errors (observation) |
| Production hardening | Database TLS, least-privilege roles, backups, monitoring, secrets management, .NET 9 end of support (unchanged from Phase 5) |
| Deferred features | 5.4, 5.6, 5.13–5.15 unchanged |

## 7. Clean-up performed

The isolated API/Web were stopped, the throwaway containers `spi-p6-copy`, `spi-eval-postgres` and `spi-p6-dind` were
removed together with their own anonymous volumes, and the database dump and document copies in the scratch folder were
deleted. The fictional evaluation accounts existed only in the removed copy. The development database and its volume
were not touched.
