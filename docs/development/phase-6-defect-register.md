# Phase 6 defect register

Defects found during Phase 6 (2026-12-13). Each entry records how it was found, the evidence, the fix (if any) and the
regression test. "Fixed" means fixed in the working tree (unstaged, not committed) and verified by the tests named;
the owner commits. Severity: Critical / High / Medium / Low.

| ID | Severity | Area | Summary | Status |
| --- | --- | --- | --- | --- |
| P6-D01 | High | Reliability / CI | Evaluation worker stops the whole API host when the database is unreachable at start-up | Fixed, regression tests |
| P6-D02 | High (advisory) | Dependencies | Vulnerable transitive package `Microsoft.Bcl.Cryptography` 10.0.13 (GHSA-jhxf-6qff-p2jg) | Fixed (pinned 10.0.16) |
| P6-D03 | Medium | CI / test coverage | Four Unicode/Arabic PDF unit tests silently skipped on Linux runners (no font installed) | Fixed (workflow installs `fonts-dejavu-core`; result check fails on unexpected skips) |
| P6-D04 | Medium | Test coverage | Real-OCR integration test always skipped in Release builds (worker path hard-coded to `bin/Debug`) | Fixed |
| P6-D05 | Low | UI / CSP | "New evaluation dataset" page rendered an inline `style` attribute that the CSP blocks (console error) | Fixed, regression test |
| P6-D06 | Medium | UI / responsive | 15 of 86 page/viewport combinations scrolled horizontally on phones and tablets (tables, dashboard cards) | Fixed, verified in Edge, guard test |

## P6-D01 — Evaluation worker stops the host on an unavailable database

* **Found by:** GitHub Actions run for `d4fb201` ("Foundation CI", job `verify`): 9 of 17 HTTP tests failed, including
  `OpenApiIsDevelopmentOnly`. Reproduced exactly in a Linux container; passes on Windows.
* **Root cause:** `EvaluationWorker.ExecuteAsync` called `RecoverInterruptedAsync` before its guarded loop. The HTTP tests run
  without a database; on Linux the connection is refused immediately, the exception escapes `ExecuteAsync`, and with
  `BackgroundServiceExceptionBehavior.StopHost` the host stops while requests are in flight. On Windows the refusal takes
  ~2 s, so the tests usually finished first. In production the same defect would take the whole API down whenever the
  database is briefly unavailable during start-up.
* **Fix:** `src/SecurityPolicy.Infrastructure/Ai/EvaluationWorker.cs` — recovery runs inside the guarded loop, is retried
  every poll interval until it succeeds and always precedes the first claimed run; failures are logged with the
  exception type only.
* **Regression tests:** `tests/SecurityPolicy.UnitTests/Phase6/WorkerResilienceTests.cs` (2 tests) — verified to fail on the
  previous code and pass on the fix.
* **Not yet verified on GitHub-hosted runners** (needs the owner's push). Details: `phase-6-ci-investigation.md`.

## P6-D02 — Vulnerable transitive package

* **Found by:** `dotnet list package --vulnerable --include-transitive` (added to CI in Phase 6).
* **Evidence:** `Microsoft.Bcl.Cryptography` 10.0.13 (via MailKit → MimeKit), advisory GHSA-jhxf-6qff-p2jg (High).
* **Fix:** direct reference to 10.0.16 in `SecurityPolicy.Infrastructure.csproj` (with a comment). Re-scan clean; build 0 warnings;
  all tests pass. Remove the pin when MailKit/MimeKit depend on a fixed version.

## P6-D03 — Unicode PDF tests skipped on Linux

* **Found by:** comparing per-test TRX results of the Linux replica with Windows (4 `[UnicodeFontFact]` tests skipped on Linux).
* **Fix:** CI installs `fonts-dejavu-core`; `scripts/ci/check-test-results.py` fails the job on any skip outside the documented
  allow-list (only the real-OCR test, which needs Tesseract data that CI does not install).

## P6-D04 — Real-OCR test skipped in Release

* **Found by:** code review of the skip conditions while checking the Release (CI) configuration: the test looked for the OCR
  worker only under `bin/Debug`, so in a Release build it always skipped as "worker not built".
* **Fix:** `tests/SecurityPolicy.IntegrationTests/Phase4/OcrPipelineTests.cs` resolves the worker under the test's own build
  configuration. Verified: passes on Windows in Debug with Tesseract installed.

## P6-D05 — Inline style blocked by the CSP on the dataset page

* **Found by:** Playwright + Microsoft Edge run over all pages (console error on `/Admin/Evaluation/CreateDataset` only;
  `securitypolicyviolation` listener: `style-src-attr` on an `LI` element).
* **Root cause:** `asp-validation-summary="All"` renders `<li style="display:none"></li>` when the model is valid. All other views
  use `ModelOnly`, which renders nothing when valid. Visual impact none (the summary was hidden by `.validation-summary-valid`).
* **Fix:** the view renders the summary only when `ModelState` is invalid.
* **Regression test:** `Phase5WebTests.Phase5PagesRenderAndAdministratorPagesStayProtected` now asserts that no evaluation page
  contains an inline `style` attribute (failed before the fix) and that an invalid submission still shows the error summary.

## P6-D06 — Horizontal scrolling on phones and tablets

* **Found by:** the same browser run (390 × 844 and 820 × 1180): document width up to 1,049 px on a 390 px screen on 15 of 86
  page/viewport combinations (user, document, processing, audit, category, AI and evaluation pages; administrator dashboard;
  employee document library, notification settings, security page).
* **Root causes (three):** (1) `.table-wrap` was not positioned, so the absolutely positioned `.visually-hidden` helper text in table
  cells escaped the scroll container and widened the page; (2) `.grid-2` / `.grid-main` used `1fr` tracks, whose automatic minimum
  grows to the widest content (no-wrap titles, tables); (3) `.card-header` could not wrap a heading and a button.
* **Fix (CSS only, `site.css`):** `.table-wrap { position: relative; … }`, `minmax(0, 1fr)` grid tracks, `.card-header { flex-wrap: wrap }`.
  Tables now scroll inside their own container, as the design system intends.
* **Verification:** browser run repeated after the fix: **86/86 page/viewport combinations without horizontal overflow, console
  errors, failed requests or external requests; 234 links, 0 broken**. Desktop screenshots checked for layout regressions (none).
* **Guard test:** `tests/SecurityPolicy.UnitTests/Phase6/ResponsiveLayoutCssTests.cs` (3 tests; fail on the previous CSS).

## Findings that were investigated and are not defects

| Observation | Conclusion |
| --- | --- |
| `GET /api/v1/email-diagnostics` returns 404 for an administrator | By design while `Email:DiagnosticsEnabled=false` (security probe expectation corrected) |
| Pages unstyled in the first browser run | Test-setup artefact: the isolated Web ran in the `Testing` environment from the build output, where `MapStaticAssets` has no static-web-assets manifest and answers `Accept-Encoding: gzip` requests for CSS with an empty 200. Published output (production layout) and the Development profile serve correctly. Note for operators: run non-Development environments from `dotnet publish` output |
| Dashboard numbers inconsistent in screenshots (e.g. "3 users · 4 active") | Screenshots were taken during the count-up animation; the settled values are consistent (checked after 3 s) |
| Login returns 500 while the database is down | Generic problem body without details, readiness 503, automatic recovery; a 503 would be more precise (observation, not changed) |
| `GET /documents/{id}/compare` returns 400 for a restricted document | Parameter validation (two different version ids) runs first and returns the identical 400 for restricted, nonexistent and readable ids; with two distinct ids a restricted or nonexistent document returns 404. No existence oracle |
EOF
