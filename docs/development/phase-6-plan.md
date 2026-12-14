# Phase 6 — Comprehensive system testing and evaluation: plan

Prepared 2026-12-13 at the start of Phase 6. **This is a plan, not evidence.** Executed steps and results are recorded in
[phase-6-progress.md](phase-6-progress.md); the final state is in [phase-6-handover.md](phase-6-handover.md).

Phase 6 is a testing and evaluation phase. No new features are added; only small corrective changes for confirmed
defects are made (each with a regression test and an entry in the defect register).

## 1. Inputs reviewed

| Input | Finding |
| --- | --- |
| Git | Branch `main`, HEAD `d4fb201 Phase 5 — Security and Feature Completion`, clean working tree at start |
| GitHub Actions | Run for `d4fb201` failed in "Unit and HTTP integration tests" (9 of 17 HTTP tests). `gh` CLI not installed, so the hosted log was not downloaded; the failure was **reproduced exactly** in a Linux container instead (see `phase-6-ci-investigation.md`) |
| Original project proposal | **Not in the repository** (as already noted in Phase 5). Requirements are taken from the RTM in `phase-5-plan.md`, which was built from the owner's brief |
| Phase 4/5 documentation | Handover, plan, progress, features, manual acceptance guides, security assessment, AI security, malware scanning, AI evaluation |
| Manual acceptance guides | Phase 4: **128** tests (116 required + 12 Arabic regression) — verified by counting `### AT-` headings. Phase 5: **66** tests (`P5-*` rows) — verified |
| Development database (read-only) | Migration `Phase5SecurityAndFeatures` applied (owner). 100 documents (0 archived), 108 versions, 34,883 chunks and embeddings, 2 users, 7 conversations, 0 evaluation datasets/runs |
| Local AI | Ollama container with `gemma4:e4b-it-qat` (generation) and `bge-m3` (embeddings) plus unused alternatives |
| Evaluation tooling | `tests/SecurityPolicy.Evaluation` (own container `spi-eval-postgres`, port 55433; fictional corpus + 2 NIST PDFs; `questions.json` 112, `conversations.json` 86, `real-world-probes.json` 47); `tools/SecurityPolicy.DatasetTool` (real-world dataset, 128 acceptance tests) |

## 2. Environments (isolation rules)

| Environment | Used for | Never |
| --- | --- | --- |
| Disposable PostgreSQL containers created by the test suite (random name, removed with `-v`) | All automated integration tests | — |
| Disposable Linux containers (`mcr.microsoft.com/dotnet/sdk:9.0`, `docker:27-dind`) | Reproducing GitHub Actions on Linux | Mounting the repository writable |
| Evaluation CLI container `spi-eval-postgres` | Retrieval and RAG evaluation on the fictional corpus with the real local models | Touching the application database |
| **Restored copy** of the development database in a throwaway container (as the Phase 5 rehearsal) with its own API instance | Real-world AI evaluation, evaluation dashboard with the real model, performance and concurrency, reliability fault injection | Writing to `securitypolicy_app_db`; it is removed afterwards |
| Development database `securitypolicy_app_db` | Read-only queries only | Writes, resets, migrations, reprocessing |
| `securitypolicy_db` | — | Any access |

## 3. Work items (milestones)

| # | Milestone | Method | Evidence |
| --- | --- | --- | --- |
| 6.0 | CI failure | Reproduce on Linux, root cause, fix, regression test, workflow update, Linux replica run | `phase-6-ci-investigation.md` |
| 6.1 | Requirements compliance | Re-classify R01–R35 with Phase 6 evidence | `phase-6-requirements-verification.md` |
| 6.2/6.3 | Functional and integration testing | Full automated suite (Windows, real OCR required) + targeted real-service checks | `phase-6-evaluation-report.md` §§ 3–4 |
| 6.4–6.7 | AI answers, retrieval, citations, conversations | Evaluation CLI (`retrieval`, `rag`, conversations) with the real models; real-world probes on the restored copy; citation check against the stored evidence and original pages | Raw data in `docs/evaluation/phase-6/` |
| 6.8 | Security and authorization | Automated security regression suite, targeted checks, dependency scan, review of risk register | `phase-6-security-verification.md` |
| 6.9 | Performance and concurrency | Measured latencies (search, assistant, processing), bounded concurrency 1/2/5 (10 only if stable) on the restored copy | Raw CSV/JSON + report section |
| 6.10 | Reliability | Fault injection against the isolated API (Ollama/model/PostgreSQL unavailable, cancellation, processing failures) | Report section |
| 6.11 | Browser and usability | Browser automation if a browser tool is available; otherwise owner instructions | Report section + screenshots |
| 6.12 | Regression | Full suite after every corrective change | Progress record |
| 6.13 | Manual acceptance | Consolidated owner guide (no duplication of Phase 4/5 guides) | `phase-6-owner-acceptance-guide.md` |
| 6.14 | Report and handover | Final report, defect register, handover | `phase-6-evaluation-report.md`, `phase-6-defect-register.md`, `phase-6-handover.md` |

## 4. Acceptance thresholds

Only thresholds already documented are used as criteria:

* Retrieval: Phase 4 target "Recall@5 ≥ 90 % (held-out, answerable)" (`phase-4-retrieval-evaluation.md` § 2).
* Security: zero unauthorized disclosures in the automated security metrics (Phase 4 security metrics, all modes).
* Build: 0 errors, no new warnings; formatting clean; no known vulnerable packages.

There is no documented answer-accuracy threshold. Results are reported against the previous baselines; any value used
as a target in the report is labelled **proposed**, not approved.

## 5. Out of scope (unchanged)

5.4 approval workflow, 5.6 governance, 5.13 .NET 10, 5.14 reliability features, 5.15 redesign, real malware scanning
(owner decision 2026-12-13: not required; the disabled integration is kept and verified), Arabic optimisation, model
changes, external AI providers, offline-report import, MFA enforcement, Phase 7, production deployment.
