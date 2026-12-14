# Phase 6 — Requirements verification (6.1)

Requirements R01–R35 from the traceability matrix in `phase-5-plan.md` (built from the owner's brief; the original proposal is
not in the repository). Each requirement is re-classified with **Phase 6 evidence**. Classes:

* **Verified** — automated tests pass **and** Phase 6 exercised the running system (real models, restored library, browser).
* **Verified (automated)** — automated tests pass; not separately exercised in Phase 6.
* **Partial** — works with documented gaps.
* **Not implemented** / **Deferred** (owner decision) / **Open (owner)** — needs the owner.

No requirement is owner-accepted by this document. Evidence references: ER = `phase-6-evaluation-report.md`,
SV = `phase-6-security-verification.md`, DR = `phase-6-defect-register.md`.

| ID | Requirement | Phase 6 class | Phase 6 evidence | Gaps / owner action |
| --- | --- | --- | --- | --- |
| R01 | Structured knowledge base (categories, metadata, versions) | Verified | Restored library (100 documents, 108 versions, 11 categories) browsed in Edge; version history and comparison pages (ER § 9) | Owner acceptance |
| R02 | Categorization, ownership, access levels | Verified | Restricted vs Internal visibility, grant/revoke (SV § 2) | — |
| R03 | Secure authentication | Verified | Probe: generic 401, rate limit, cookie flags, CSRF, token never in browser (SV § 1) | Real e-mail flows: owner guide |
| R04 | Role-based authorization, deny by default | Verified | 9 anonymous + 16 role checks (SV § 1) | — |
| R05 | Upload, extraction, indexing (PDF/DOCX, OCR, embeddings) | Verified (automated) + measured | Full suite incl. real Tesseract OCR; recorded processing times (ER § 7); OCR documents answered and cited (ER § 6) | Upload through the browser: owner guide. **Uploads are not malware-scanned** |
| R06 | AI question answering with RAG | Verified | Questions 104/112, conversations 83/86; real-world developer review 87/107 pass (ER § 5) | Owner acceptance (Phase 4 guide) |
| R07 | Verifiable citations | Verified | 198/198 resolvable; page fidelity against original PDFs 38/47 exact quote, spot checks of the rest supportive (ER § 6) | — |
| R08 | Evidence-based answers, explicit insufficient evidence | Verified | Unanswerable declined 15/16 (offline); fixed replies for unavailable publications (AT-062/063/117/118) | Some answerable questions declined (AT-038, 116, 119) |
| R09 | Assessment of answer accuracy | Verified | In-app runs with the real model, review, comparison, CSV (ER § 5.3); offline CLI | CLI report import not implemented (not approved) |
| R10 | Assessment of retrieval and model suitability | Verified | Retrieval per mode, held-out Hit@5 97.1 % vs target 90 % (ER § 4) | — |
| R11 | Protection against unauthorized access | Verified | 0 unauthorized chunks (112 × 5 modes); 0 restricted citations in 103 employee answers; 12 restricted-document HTTP checks (SV) | — |
| R12 | Prompt-injection protection | Partial | Injection tests passed or failed safe (ER § 5; SV § 2) | Model-dependent part remains (by design, documented) |
| R13 | Prevention of information leakage | Verified | Answer-text scan, existence oracle check, log hygiene under faults (SV §§ 1–3) | — |
| R14 | Technical documentation | Partial | Phase 6 documents added; handover updated | Final documentation phase |
| R15 | Prompt library | Not implemented | — | Final documentation phase |
| R16 | Human review guidelines | Partial | In-app human review verified (does not overwrite automated verdicts) | Full guideline document: final documentation phase |
| R17 | Recommendations for future improvements | Partial | Phase 6 handover backlog | — |
| R18 | Semantic / hybrid search | Verified | Search latency p95 69/93/141 ms (keyword/semantic/hybrid); keyword fallback when the model is unavailable; permission-filtered results and counts (ER §§ 7–8, SV) | — |
| R19 | Version comparison | Verified (automated) + browser | Comparison page rendered for a multi-version document; restricted comparison 404 | AI change-summary quality not measured |
| R20 | Approval workflows | Deferred (5.4) | — | Owner |
| R21 | AI evaluation dashboard | Verified | Dataset, two runs, review, comparison, analytics pages, CSV (ER § 5.3, § 9) | — |
| R22 | Security hardening review | Verified | 67/67 probe checks; P6-D02 and P6-D05 fixed (SV) | Production hardening items (SV § 6) |
| R23 | Malware scanning | **Partial — not active** | Integration disabled, no scanner deployed (owner decision 2026-12-13) | **Uploaded documents are not malware-scanned** |
| R24 | Administrator dashboard | Verified | Rendered in Edge at three widths after P6-D06; values consistent | — |
| R25 | Employee dashboard | Verified | Rendered at three widths; 28 ms p50 | — |
| R26 | Bookmarks | Verified (automated) + browser | Bookmarks page rendered; restricted bookmark 404 (SV) | — |
| R27 | Notifications (+ e-mail, preferences) | Verified (automated) + browser | Pages rendered; preferences saved in web test | Real e-mail delivery: owner guide (approved test mailbox) |
| R28 | Two-factor authentication | Verified (automated) | MFA tests pass; set-up page renders a local QR (no external request) | Real authenticator app: owner guide; enforcement not enabled |
| R29 | Answer feedback | Verified (automated) | Unchanged | — |
| R30 | Document governance | Deferred (5.6) | — | Owner |
| R31 | .NET 10 upgrade | Deferred (5.13) | net9.0 kept | Owner (.NET 9 support ends) |
| R32 | Reliability / maintenance | Partial | Health endpoints, worker retry and recovery verified under faults; P6-D01 fixed (ER § 8) | Backups, monitoring (deferred 5.14) |
| R33 | UI redesign | Deferred (5.15) | Responsive defects fixed (P6-D06) without redesign | Owner |
| R34 | Phase 4 manual acceptance | **Open (owner)** | Developer pre-run of the 109 automatable tests (ER § 5.2) as preparation | Owner must execute and sign off |
| R35 | Arabic support and RTL | Verified (support); quality limited | RTL rendering verified; Arabic answers 3/10 on the Arabic track | Optimisation deferred by the owner |

## Summary

Verified (running system): 17 · Verified (automated, plus browser or measurements where noted): 6 (R05, R19, R26–R29) ·
Partial: 6 (R12, R14, R16, R17, R23, R32) · Not implemented: 1 (R15) · Deferred: 4 (R20, R30, R31, R33) · Open (owner): 1 (R34).
Total 35.
