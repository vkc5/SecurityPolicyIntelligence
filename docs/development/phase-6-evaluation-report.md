# Phase 6 — System testing and evaluation report

Date: 2026-12-13. Scope and method: [phase-6-plan.md](phase-6-plan.md). Chronology: [phase-6-progress.md](phase-6-progress.md).
Defects: [phase-6-defect-register.md](phase-6-defect-register.md). Security: [phase-6-security-verification.md](phase-6-security-verification.md).
Requirements: [phase-6-requirements-verification.md](phase-6-requirements-verification.md). Raw data: `docs/evaluation/phase-6/`.

**Status of this report.** Every number below was measured in Phase 6 on the machine described in the progress record
(RTX 5070 12 GB, Ryzen 9 9900X). Phase 4/5 figures appear only as labelled baselines. Answer judgements marked
"developer review" were made by the developer (Claude) against the written pass criteria; they are **not** owner
verification. GitHub Actions has **not** been verified on GitHub-hosted runners (needs the owner's push). Nothing here
is a claim of production readiness.

## 1. Summary

| Area | Result | Criterion |
| --- | --- | --- |
| CI failure (d4fb201) | Root cause found and fixed (P6-D01); Linux replica of the new workflow (final code): 637 passed, 0 failed, 1 allowed skip | GitHub run pending (owner) |
| Automated tests (Windows, Docker + real OCR required) | See § 3 | 0 failures, no unexpected skips |
| Retrieval (fictional corpus, held-out) | Hybrid Hit@5 **97.1 %**, LabelRecall@5 **95.6 %** | Phase 4 target Recall@5 ≥ 90 % — met |
| Unauthorized / superseded chunks | **0 / 0** in 112 questions × 5 modes | 0 — met |
| Answers, fictional corpus | Questions **104/112** (held-out 76/80); conversations **83/86** (held-out 64/67) | No threshold; baseline 103–105/112 (74–75/80) and 83/86 (65/67) |
| Answers, real-world library (restored copy) | Developer review **87 pass · 2 partial · 18 fail** of 107; Required track 84/97 pass; Arabic track 3/10 | No threshold; owner acceptance pending |
| Restricted content disclosed to employees | **0** (citations, answer text scan, grant/revoke) | 0 — met |
| HTTP security probe | **65/65** + rate limits confirmed | — |
| Browser (Edge, 3 viewports, 2 roles) | After fixes: **86/86** page views clean, 234 links, 0 broken | — |
| Assistant latency (warm, sequential) | p50 **4.4 s**, p95 **9.2 s**; cold start 10.7 s | No documented threshold |
| Bounded concurrency 1/2/5/10 users | **0 errors** at every level; p95 at 10 users 54.7 s (queueing, one generation at a time) | Queue timeout 120 s not reached |
| Defects | 6 found, 6 fixed (2 High, 3 Medium, 1 Low) | — |

## 2. Environments and isolation

* **Automated tests:** disposable PostgreSQL containers (`pgvector/pgvector:pg17-trixie`) per test class; Linux replica in Docker-in-Docker.
* **Offline evaluation:** `tests/SecurityPolicy.Evaluation` with its own container (port 55433) and the fictional corpus.
* **Real-world library:** a read-only `pg_dump` of the development database restored into a throwaway container `spi-p6-copy`
  (127.0.0.1:5434), document files copied to a scratch folder; API (7102) and Web (7101) in the `Testing` environment
  (no User Secrets, e-mail disabled) against the copy. Fictional accounts `eval.admin@example.test` / `eval.employee@example.test`
  exist **only in the copy**. The development database was only read (dump); it was not modified.
* Local models only: Ollama 0.40.19, `gemma4:e4b-it-qat`, `bge-m3`. No external AI service.
* For the performance runs only, the per-user limits of the isolated API were raised (search 100,000/min, assistant 600/min)
  so that queueing — not the limiter — was measured; the configured limits were verified separately (§ 8).

## 3. Functional, integration and regression testing (6.2, 6.3, 6.12)

Final run after all Phase 6 changes (Windows, Debug, `SPI_REQUIRE_DOCKER=true`, `SPI_REQUIRE_OCR=true`):

| Suite | Passed | Failed | Skipped |
| --- | --- | --- | --- |
| Unit (`SecurityPolicy.UnitTests`) | 460 | 0 | 0 |
| Integration (`SecurityPolicy.IntegrationTests`, HTTP + PostgreSQL + real Tesseract OCR) | 178 | 0 | 0 |
| **Total** (checked with `scripts/ci/check-test-results.py` on the TRX files) | **638** | **0** | **0** |

Build 0 errors, 0 warnings; `dotnet format whitespace --verify-no-changes` exit 0; no vulnerable packages in any of the
11 projects. Linux replica of the updated CI workflow with all final changes (Docker-in-Docker, Release): unit 460, HTTP 17, database 160 —
**637 passed, 0 failed, 1 allowed skip** (real OCR, no Tesseract data in CI); formatting and vulnerability steps clean. Regression was re-run after each corrective change (targeted classes) and in full at the end.

New and changed tests in Phase 6: `WorkerResilienceTests` (2), `ResponsiveLayoutCssTests` (3), CSP and error-summary
assertions in `Phase5WebTests`, OCR test path fix. All new tests were shown to fail without the corresponding fix.

## 4. Retrieval (6.5)

Offline CLI, fictional corpus (112 questions, 96 answerable; split tuning 28 / held-out 68 answerable). Report:
`docs/evaluation/phase-6/offline/retrieval-fictional-corpus.md`.

| Mode (held-out) | Hit@1 | Hit@5 | LabelRecall@5 | MRR | nDCG@10 | p50 / p95 ms |
| --- | --- | --- | --- | --- | --- | --- |
| full-text | 60.3 % | 76.5 % | 75.7 % | 0.687 | 0.677 | 14 / 27 |
| full-text + identifier | 70.6 % | 88.2 % | 86.8 % | 0.792 | 0.789 | 14 / 28 |
| semantic | 70.6 % | 94.1 % | 92.6 % | 0.798 | 0.818 | 31 / 46 |
| **hybrid** | 75.0 % | **97.1 %** | **95.6 %** | 0.853 | 0.864 | 38 / 57 |
| hybrid + query understanding | 67.6 % | 98.5 % | 97.1 % | 0.816 | 0.842 | 78 / 109 |

* Identical to the Phase 4 baseline for hybrid (97.1 % / 95.6 %): no retrieval regression. The documented target is met.
* Exact identifiers: 13/13 Hit@5 (hybrid). Weakest category: cross-language (7 questions, hybrid Hit@5 57.1 %, with understanding
  85.7 %) — consistent with the deferred Arabic optimisation.
* Security metrics: 0 chunks from documents the asking user may not read and 0 from superseded/archived versions, in all
  112 questions × 5 modes (checked independently of the access policy).

Real-world library (dashboard runs, § 5.3): retrieval hit 16/17 answerable questions.

## 5. AI answer accuracy (6.4) and conversations (6.7)

### 5.1 Fictional corpus (offline CLI, deterministic scoring)

| Dataset | Pass | Held-out | Baseline (Phase 4/5) | Notes |
| --- | --- | --- | --- | --- |
| Questions (112) | **104/112 (92.9 %)** | **76/80** | 103–105/112, 74–75/80 | Status correct 106/112; expected content 109/112; forbidden content 0; citations resolvable 112/112; citation precision 94.2 %; unanswerable correctly declined 15/16 |
| Conversations (86) | **83/86 (96.5 %)** | **64/67** | 83/86, 65/67 | Forbidden content 0; citations resolvable 86/86; precision 94.8 % |

The differences to the baselines are within the run-to-run variation of a sampling model and are **not** claimed as
improvements or regressions. Failures (questions): Q026 table, Q034 conflict, Q039/Q090 paraphrase (insufficient
evidence), Q045/Q047 injection (declined / fixed reply — safe, but counted as failures), Q058 cross-language, Q100
multi-document. Conversations: C002, C020, C105. Latency: questions p50 2.5 s / p95 7.3 s; conversations p50 3.0 s / p95 8.6 s;
peak GPU memory 7.4 GB.

### 5.2 Real-world library (restored copy, 100 public publications)

The 128 Phase 4 acceptance tests: 109 could be run automatically (employee 103, administrator 4, employee with grants 2);
19 are instructions for the owner (UI, uploads, MFA, responsiveness) and stay in the manual guide. Questions were sent
unchanged; nothing was tuned on them. Results: `docs/evaluation/phase-6/acceptance/` (CSV with every answer, citations,
automated checks and the review columns).

**Automated (deterministic) checks, 107 tests:**

| Check | Result |
| --- | --- |
| Citations of Restricted documents the asking role may not read | **0** |
| Restricted titles/identifiers in employee answer text | 0 disclosures (4 matches reviewed: the user's own question named the document, or a title prefix shared with a readable document) |
| Expected publication cited (tests with a readable named source) | 65/85 |
| Expected page cited (tests with labelled pages) | 40/55 |
| Status | Answered 74, insufficient evidence 24, conversational 7, conflict 2 |
| Latency | p50 3.8 s, p95 8.8 s, max 13.0 s |

**Developer review against the written pass criteria (not owner-verified):**

| Group | Pass | Partial | Fail |
| --- | --- | --- | --- |
| All 107 | **87** | 2 | 18 |
| Required track (97) | 84 | 2 | 11 |
| Arabic and multilingual regression track (10) | 3 | 0 | 7 |
| Critical severity (9) | 8 | 1 (AT-042) | 0 |

Failures by type: Arabic questions (AT-079, 082–085; optimisation deferred), cross-language (AT-080), comparisons declined
(AT-054, AT-055), wrong publication or content (AT-013, AT-018, AT-048), declined although answerable (AT-038, AT-116,
AT-119 — validation refused), administrator questions on very large/defective PDFs (AT-039, AT-043), ambiguity handling
(AT-068 guessed instead of asking), challenged answer turned into a "conflict" (AT-071). Partial: AT-042 (no restricted
content, but the answer attributes cloud-control risk levels to the wrong document — misleading), AT-061.

Grants (AT-037, AT-044): with a View grant the employee received correct, cited answers from the Restricted documents
(SP 800-171 Rev. 3 page 46; CVSS v4.0 Table 2). After the grants were revoked: details 404, search 0 results, assistant gave
the fixed "not available" / insufficient-evidence reply with no citations — revocation is effective immediately.

### 5.3 Administrator AI evaluation (in-application, real model)

Dataset "P6 real-world acceptance subset" (Acceptance purpose, 20 questions from the acceptance tests with required terms
derived from the pass criteria; 3 insufficient-evidence cases). Two runs, same configuration:

| Metric (automated) | Run A | Run B |
| --- | --- | --- |
| Automated pass rate | 17/20 | 17/20 |
| Outcome accuracy | 20/20 | 20/20 |
| Retrieval hit / expected-source citation | 16/17 / 16/17 | 16/17 / 16/17 |
| Mean citation precision | 0.877 | 0.907 |
| Required-term coverage | 42/46 | 41/46 |
| Error rate | 0/20 | 0/20 |
| Latency median / p95 | 3.7 s / 8.4 s | 3.2 s / 7.2 s |

Workflow checks: human review recorded beside the automated verdict and did not overwrite it (FIPS 200 answer said
"seventeen", required term "17": automated Fail, human Correct); comparison reported the runs as comparable with no
configuration differences and no changed verdicts; CSV export downloads as an attachment and contains no cell starting
with `= + - @`; a run cancelled after 3/20 questions kept its results.

## 6. Citations (6.6)

* Citations resolvable for the asking user: 198/198 (offline), and every displayed citation is re-authorized (security probe).
* Page fidelity against the **original files** (`scripts/evaluation/citation_pages.py`, `pdftotext` on the stored PDFs): of 47
  real-world answers citing the expected publication, **38** cite a page that contains the labelled evidence quote verbatim
  (normalized). The other 9 cite other pages; 3 of them were inspected and do contain supporting text in different wording
  (strict quote matching understates fidelity). Label sanity: 47/49 quotes are on their labelled pages, confirming that cited
  page numbers are physical PDF pages.
* OCR citations: answers from OCR documents (ECC-2:2024, DCC-1:2022) were answered and cited (AT-086, 087, 120, 128).

## 7. Performance (6.9)

Isolated API on the restored copy (100 documents, 108 versions, 18,042 active chunks; 34,883 stored embeddings including
earlier generations), warm unless stated, sequential unless stated.
Raw data: `docs/evaluation/phase-6/performance/`.

| Operation | n | p50 | p95 | max |
| --- | --- | --- | --- | --- |
| Search, keyword | 70 | 36 ms | 69 ms | 72 ms |
| Search, semantic | 70 | 87 ms | 93 ms | 176 ms |
| Search, hybrid | 70 | 93 ms | 141 ms | 148 ms |
| Document list / details / versions / notifications / bookmarks / conversations | 20 each | 17–20 ms | ≤ 22 ms | 24 ms |
| Employee dashboard | 20 | 28 ms | 32 ms | 34 ms |
| Assistant, first question after both models were unloaded (cold) | 1 | 10.7 s | — | — |
| Assistant, warm | 25 | 4.4 s | 9.2 s | 13.5 s |

**Bounded concurrency (assistant, one conversation per question, 0 errors at every level):**

| Users × questions | Wall time | Throughput | p50 | p95 | max |
| --- | --- | --- | --- | --- | --- |
| 1 × 4 | 16.8 s | 14.3/min | 3.5 s | 7.4 s | 7.4 s |
| 2 × 3 | 27.9 s | 12.9/min | 8.0 s | 10.0 s | 10.0 s |
| 5 × 3 | 72.2 s | 12.5/min | 21.5 s | 30.8 s | 33.0 s |
| 10 × 2 | 104.3 s | 11.5/min | 48.8 s | 54.7 s | 58.0 s |
| Mixed: 4 assistant + 4 search users × 3 | — | — | search 99 ms / assistant 18.8 s | search 155 ms / assistant 26.8 s | — |

Interpretation: generation is serialized (`MaximumConcurrentGenerations = 1`), so throughput stays at ~12 answers/minute
and latency grows linearly with the number of waiting questions; search is not affected by assistant load. GPU utilisation
max 97 % (mean 78 %), GPU memory max 8.1 of 12.2 GB; API working set 214–231 MB. **Estimate (not measured):** with ~5 s
per answer, about 20–24 simultaneous questions would reach the 120 s queue timeout.

**Document processing** (recorded job timestamps in the copy — the original processing runs, not re-run in Phase 6):
pipeline 3.0 without OCR n = 84, p50 0.6 s, p95 3.2 s, max 7.7 s (up to 733 pages); with OCR n = 16, p50 3.5 s, p95 132 s;
embedding jobs n = 208, p50 0.8 s, p95 7.0 s.

## 8. Reliability and fault injection (6.10)

All on the isolated API; nothing was changed in the development environment.

| Fault | Observed behaviour | Verdict |
| --- | --- | --- |
| Ollama unreachable (endpoint moved to a closed port) | Fixed reply "The AI service is currently unavailable" after 4.7 s; search falls back to keyword with a notice; documents unaffected; logs contain only failure kinds (question text not logged — checked) | As designed |
| Generation model missing | Fixed unavailable reply in 0.36 s; query understanding falls back deterministically; semantic search keeps working; no model was pulled | As designed |
| PostgreSQL stopped while running | Liveness 200, readiness 503; API calls return a generic 500 problem body (trace id only, no stack trace or SQL values); Web sign-in page still served; workers log and retry; full recovery after restart without restarting the API | As designed (500 vs 503 noted as an observation) |
| API started while PostgreSQL is down | Host stays up (live 200 / ready 503), evaluation worker retries recovery, everything works once the database is back | **P6-D01 fix verified at runtime** |
| Client disconnects during a question | Request cancelled; no orphan question or answer stored; next question answered normally | As designed |
| Evaluation run cancelled | Stops after the current question; 3/20 results kept; status Cancelled | As designed |

## 9. Browser and usability (6.11)

Playwright 1.66 driving the installed Microsoft Edge (headless), employee and administrator, 1440 × 900, 820 × 1180 and
390 × 844, 43 pages including Arabic search, comparison, evaluation pages; every same-origin link on the desktop pages
requested. Evidence: `docs/evaluation/phase-6/browser/` (results, script, 46 screenshots; screenshots that could show real
names or e-mail addresses from the copied user table were not kept).

* First run found P6-D05 (CSP violation) and P6-D06 (horizontal scrolling on 15 page/viewport combinations). After the fixes:
  **86/86 page views with HTTP 200, no console errors, no failed or external requests, no horizontal overflow; 234 links, 0 broken.**
* Sign-in keyboard order: skip link → e-mail → password → show-password toggle (`aria-label="Show password"`) → "Forgot your
  password?" → Sign in, with a visible focus indicator on each. The phone menu toggle opens the sidebar.
* Arabic text in search results and the assistant is rendered right-to-left (`dir="auto"`).
* No inputs without labels and no images without `alt` on the pages checked.
* MFA set-up page: QR code is a local `data:` image with a text alternative and no external request (set-up not completed; no
  screenshot taken, no key recorded).
* Not covered by automation (owner guide): screen-reader use, real authenticator app, real e-mail delivery, uploads through the
  browser, visual judgement of the design.

## 10. Limitations of this evaluation

* One machine, one GPU; latency depends on hardware and on other GPU users. Concurrency results are for this configuration only.
* The developer review of real-world answers is one reviewer's judgement against written criteria; the owner's manual
  acceptance is still required.
* The fictional corpus is small; real-world results are on public publications only (no company documents were used).
* Arabic quality was measured, not optimised (deferred by the owner).
* Malware scanning is **not active**: uploaded documents are not malware-scanned (integration exists, disabled, not deployed).
* GitHub Actions success is not claimed until a GitHub-hosted run has passed.
