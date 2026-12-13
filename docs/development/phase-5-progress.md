# Phase 5 progress record

Chronological record of Phase 5 work (2026-12-04). Plan and RTM: [phase-5-plan.md](phase-5-plan.md). Final state:
[phase-5-handover.md](phase-5-handover.md).

## Steps

| # | Step | Result |
| --- | --- | --- |
| 1 | Baseline before any change: build, full test suite | 398 unit + 151 integration tests passed, 0 skipped |
| 2 | 5.1 requirements review, gap analysis, RTM, plan | `phase-5-plan.md`; original proposal not in the repository (noted) |
| 3 | Domain model and one additive migration `Phase5SecurityAndFeatures` (file-scoped namespaces) | 3 columns, 8 tables, 18 indexes; snapshot consistent (`HasPendingModelChanges` false in tests) |
| 4 | 5.2 hardening: request body limits, rate limits, headers, malware-scanning integration (disabled), audit events | See security assessment F1–F12 |
| 5 | 5.12 MFA (TOTP, recovery codes, two-step login, administrator reset, Web pages with local QR) | |
| 6 | 5.5 version comparison and AI change summary | |
| 7 | 5.7 advanced search | |
| 8 | 5.11 notifications, 5.10 bookmarks and employee dashboard, 5.9 administrator dashboard | |
| 9 | 5.8 AI evaluation (datasets, worker, scoring, review, comparison, CSV, analytics) | |
| 10 | Migration rehearsal on a restored copy of the development database (throwaway container on 127.0.0.1:5434) | Up, down to Phase 4, up: succeeded; counts unchanged. Development database untouched (still at `Phase4PublicationIdentifiersAndOcr`) |
| 11 | Regression run with all Phase 5 production code | 398 unit + 151 integration passed (no existing test needed changes beyond the test harness settings) |
| 12 | Phase 5 unit and integration tests | Found and fixed: body limit not enforced when the server provides no size feature (now enforced independently); API CSV without `no-store`; test-container volume leak; test-side issues (status codes, lockout budget, name clash) |
| 13 | Cleanup | Rehearsal container, its anonymous volume (verified by creation time, size and the `rehearsal` role) and the dump file deleted. Development containers and named volumes untouched |
| 14 | `dotnet format`, vulnerability and secrets scans | Migration file line endings normalized (LF, no BOM); clean; no vulnerable packages; no secrets |
| 15 | Documentation and manual acceptance guide | See handover § 3 |

## Test results (final run, 2026-12-04)

Command: `$env:SPI_REQUIRE_DOCKER='true'; dotnet test --no-build` after `dotnet build --no-restore` (0 warnings, 0 errors).

| Project | Passed | Failed | Skipped |
| --- | --- | --- | --- |
| SecurityPolicy.UnitTests | 455 (398 existing + 57 Phase 5) | 0 | 0 |
| SecurityPolicy.IntegrationTests | 175 (151 existing + 24 Phase 5), 4 min 43 s | 0 | 0 |

Phase 5 integration test classes: `MfaTests` (7), `FeatureTests` (7), `EvaluationTests` (5), `Phase5WebTests` (2),
`MalwareScanningFailClosedTests` (1), `MalwareScanningFailOpenTests` (1), `MigrationTests` (1).
Phase 5 unit test classes: `MfaUnitTests`, `TextDiffUnitTests`, `EvaluationUnitTests`, `Phase5MiscUnitTests`.

Not run: `tests/SecurityPolicy.Evaluation` (offline model evaluation — the models and retrieval settings are unchanged,
so no new retrieval or answer-quality measurement was made) and `tests/SecurityPolicy.Benchmarks`.

Other checks: `dotnet format whitespace --verify-no-changes` clean; `dotnet list package --vulnerable --include-transitive`
no vulnerable packages.
