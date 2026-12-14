# Phase 6 — Owner acceptance guide (6.13)

For the owner. This guide says **what is left for you to do and in which order**; it does not repeat the detailed test
cases, which stay in their guides:

* Phase 4: `phase-4-manual-acceptance-tests.md` (116 required + 12 Arabic regression tests, AT-001 … AT-128)
* Phase 5: `phase-5-manual-acceptance-tests.md` (66 tests, P5-…)

**Nothing has been accepted on your behalf.** The developer pre-ran everything that could be automated (results below) so
that you can concentrate on what needs a person: judging answers, real devices, real e-mail and sign-off.
Record results in the "Actual result" columns of the guides, with date and initials.

## Step 0 — Before you start (≈ 30 minutes)

| # | Action | Why |
| --- | --- | --- |
| 0.1 | Review the unstaged changes (`git status`, `git diff`) — list in `phase-6-handover.md` § 3 | Nothing was committed |
| 0.2 | Commit and push; open the Actions tab and confirm the "Foundation CI" run is green (all steps, artifact `test-results` uploaded, summary shows 0 failed and only the allowed OCR skip) | GitHub Actions is **not yet verified** on GitHub-hosted runners |
| 0.3 | Confirm migration `Phase5SecurityAndFeatures` is applied to the development database (a read-only check on 2026-12-13 found the Phase 5 tables present) | Phase 5 features need it; Phase 6 applied no migration |
| 0.4 | Start API and Web with the Development launch profiles; sign in as administrator | — |

## Step 1 — High priority (needed for acceptance)

| # | What | Where | Developer pre-run (Phase 6) | What only you can judge |
| --- | --- | --- | --- | --- |
| 1.1 | Phase 4 **Critical** and **High** acceptance tests | Phase 4 guide | All 9 Critical tests passed their security criteria; AT-042 judged *partial* (misleading attribution, no leak). High: 25 pass, 1 partial, 8 fail | Whether the answers are correct and useful; whether AT-042 is acceptable |
| 1.2 | Restricted-document tests with your own employee account (AT-041–047, AT-118) | Phase 4 guide | 0 restricted citations, grant and revoke effective immediately | Confirm with your real accounts and grants |
| 1.3 | Two-factor authentication with a real authenticator app (P5-MFA-01…15) | Phase 5 guide | Automated tests pass; set-up page renders a local QR, no external request | Scanning, codes, recovery codes, lockout, administrator reset. **Do not record keys or codes anywhere** |
| 1.4 | Uploads through the browser (P5-SEC-03, P5-REG-02; a fictional DOCX and a scanned PDF) | Phase 5 guide | Processing times measured from history (ER § 7) | That upload, processing, OCR badge and indexing work end-to-end. Remember: **uploads are not malware-scanned** |
| 1.5 | Access denied for employees on administrator pages (P5-SEC-06) | Phase 5 guide | 16/16 role checks passed | Visual confirmation |

## Step 2 — Medium priority

| # | What | Where | Developer pre-run | Note |
| --- | --- | --- | --- | --- |
| 2.1 | Remaining Phase 4 Medium/Low tests | Phase 4 guide | Developer review: 87 pass / 2 partial / 18 fail of 107 (CSV in `docs/evaluation/phase-6/acceptance/`) | The CSV has empty reviewer columns for your verdicts; use it as a worksheet |
| 2.2 | Real e-mail (invitation, password reset, notification e-mail) | Phase 5 guide (P5-MFA-13, notifications) | Not run (no approved test mailbox) | Use an approved test mailbox only; do not change SMTP settings for this |
| 2.3 | Phone and tablet use (AT-109) | Phase 4 guide | Edge at 390/820/1440 px: 86/86 page views clean after P6-D06 | Use a real phone; check touch targets and the menu |
| 2.4 | AI evaluation pages (P5-EVAL-…) | Phase 5 guide | Dataset, 2 runs, review, comparison and CSV verified with the real model (ER § 5.3) | Re-run with a dataset of your own |
| 2.5 | Search, comparison, bookmarks, notifications (P5-SRCH, P5-CMP, P5-DASH, P5-NTF) | Phase 5 guide | Search p95 ≤ 141 ms; pages render at 3 widths | Usefulness of results |

## Step 3 — Low priority / information

| # | What | Note |
| --- | --- | --- |
| 3.1 | Arabic regression track (AT-079 … AT-085, AT-128) | Developer pre-run 3/10; optimisation is deferred by your decision |
| 3.2 | Response-time feel (AT-110) | Warm p50 4.4 s / p95 9.2 s; first question after the models were unloaded 10.7 s; with 10 simultaneous users answers queue (p95 55 s) |
| 3.3 | Screen reader spot check | Not automated |

## Sign-off

| Item | Decision | Date / initials |
| --- | --- | --- |
| GitHub Actions green on GitHub-hosted runners | | |
| Phase 4 acceptance (required track) | | |
| Phase 5 acceptance | | |
| Phase 6 defect fixes (P6-D01 … P6-D06) reviewed | | |
| Known limitations accepted for the next phase (malware scanning not active, MFA optional, Arabic quality, .NET 9) | | |
