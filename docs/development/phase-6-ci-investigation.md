# Phase 6 — GitHub Actions failure: investigation and resolution (Milestone 6.0)

Date 2026-12-13. Failing run: workflow **Foundation CI**, job `verify`, commit `d4fb201` ("Phase 5 — Security and
Feature Completion"), step "Unit and HTTP integration tests" (`dotnet test --no-build --configuration Release --filter
"Category!=Database" --logger trx`): HTTP integration tests 17 total, 8 passed, 9 failed.

**Status: fixed and verified locally on Linux. A GitHub-hosted run has not yet been executed** — it requires the owner
to commit and push (instructions in § 7). Do not treat CI as green until that run passes.

## 1. How the failure was obtained

* The GitHub CLI is not installed and the repository is private (the public API returns *Not Found*), so the hosted log
  could not be downloaded.
* The failure was **reproduced exactly** in a disposable Linux container (`mcr.microsoft.com/dotnet/sdk:9.0`, SDK
  9.0.321 — the same `9.0.x` feature band that `global.json` `latestPatch` resolves to on the runner), from a clean
  copy of the source without `bin/obj`, using the CI commands verbatim: **17 total, 8 passed, 9 failed**, including
  `ApiTests.OpenApiIsDevelopmentOnly(environment: "Development", expected: OK)`.
* On Windows the same command passed (17/17), also with User Secrets hidden — so secrets were not the cause.

## 2. The nine failing tests

| Test | Symptom on Linux |
| --- | --- |
| `ApiTests.OpenApiIsDevelopmentOnly(Development, OK)` | `ObjectDisposedException` (`IServiceProvider`) |
| `ApiTests.OpenApiIsDevelopmentOnly(Production, NotFound)` | 500 instead of 404 |
| `ApiTests.ReadinessReflectsDependencyWithoutLeakingConfiguration(ready: True)` | `ObjectDisposedException` |
| `ApiTests.ReadinessReflectsDependencyWithoutLeakingConfiguration(ready: False)` | 500 instead of 503 |
| `ApiTests.LivenessRemainsHealthyWhenDatabaseUnavailable` | `ObjectDisposedException` (`TestServer`) |
| `ApiTests.UnhandledExceptionsReturnSafeProblemDetails` | `ObjectDisposedException` |
| `ApiTests.InvalidControllerRequestReturnsValidationProblem` | `ObjectDisposedException` (`TestServer`) |
| `WebTests.HomepageCommunicatesWithRealApiPipeline(ready: True)` | `ObjectDisposedException` |
| `WebTests.HomepageCommunicatesWithRealApiPipeline(ready: False)` | 500 instead of 200 |

The 8 passing tests do not start the API host or finish before it stops.

## 3. Root cause (confirmed)

The detailed Linux log shows, for every API host started by these tests:

```
BackgroundService failed … Npgsql.NpgsqlException … at EvaluationRunner.RecoverInterruptedAsync (EvaluationRunner.cs:75)
  at EvaluationWorker.ExecuteAsync (EvaluationWorker.cs:51)
The HostOptions.BackgroundServiceExceptionBehavior is configured to StopHost … the IHost instance is stopping.
```

* Phase 5 added `EvaluationWorker` (`src/SecurityPolicy.Infrastructure/Ai/EvaluationWorker.cs`). At start it calls
  `RecoverInterruptedAsync` (marks runs interrupted by a restart as failed) **outside** its error handling, which only
  caught `OperationCanceledException`.
* The database-independent HTTP tests (`ApiFactory`) deliberately point the connection string at an unreachable
  endpoint (`127.0.0.1:1`) and replace only the readiness check. The other workers (processing, indexing, retention,
  email) catch, log and retry database errors; the evaluation worker did not. Its exception escaped `ExecuteAsync`, and
  .NET's default `StopHost` behaviour stopped the whole API host mid-test → disposed services and 500 responses.
* **Production impact (defect P6-D01, High):** the same happens to the real API if PostgreSQL is unavailable for a
  moment when the API starts (for example API started before the database container is ready): the API stops.

## 4. Why it passed locally and failed on GitHub Actions

Timing, not configuration. On **Windows**, a TCP connection to a closed localhost port is retried by the OS for about
two seconds before it is refused; with the test connection's 1-second timeout, Npgsql was still waiting when the short
tests finished, so the host was never stopped during a test. On **Linux** the refusal is immediate, so the worker failed
within milliseconds of startup and stopped the host while the tests were still sending requests. The 8/9 split is a
race between test duration and the host stopping. The earlier Phase 5 statement "all tests pass" was true on Windows
only; the Linux CI environment had not been reproduced.

## 5. Corrective changes

| File | Change |
| --- | --- |
| `src/SecurityPolicy.Infrastructure/Ai/EvaluationWorker.cs` | Recovery moved inside the worker loop: a failure is logged (exception type only) and retried after the poll interval; no run is claimed until recovery has succeeded. The worker can no longer stop the host. No behaviour change when the database is available |
| `tests/SecurityPolicy.UnitTests/Phase6/WorkerResilienceTests.cs` (new) | Deterministic regression test (independent of OS timing): recovery fails twice, the worker survives, retries and claims runs only after recovery succeeded; a disabled worker never touches the database. **Verified to fail on the original code** (restored temporarily from `git show HEAD`) and to pass with the fix |
| `tests/SecurityPolicy.IntegrationTests/Phase4/OcrPipelineTests.cs` | `RealOcrTests.WorkerDll` used a hard-coded `bin/Debug` path, so under the Release CI build the real-OCR test always skipped even where OCR is installed; it now follows the test assembly's configuration |
| `src/SecurityPolicy.Infrastructure/SecurityPolicy.Infrastructure.csproj` | New **High** advisory GHSA-jhxf-6qff-p2jg (CVE-2026-128145, .NET JSON/CBOR denial of service, published 2026-12-10) affects `Microsoft.Bcl.Cryptography` 10.0.0–10.0.15, pulled in transitively by MailKit 4.18.2 → MimeKit → System.Security.Cryptography.Pkcs. Pinned to the patched **10.0.16** (no MailKit major upgrade). Defect P6-D02 |
| `.github/workflows/ci.yml` | See § 6 |
| `scripts/ci/check-test-results.py` (new) | Parses the TRX files: fails on any failed test, on a run without results, and on **any skipped test that is not explicitly allowed**; writes a summary to the job page |

The test hosts were **not** changed to hide the problem: `ApiFactory` still starts every real background worker
against an unreachable database, which now exercises the corrected behaviour.

## 6. Workflow changes (`.github/workflows/ci.yml`)

| Item | Before | After |
| --- | --- | --- |
| Actions | `checkout@v4`, `setup-dotnet@v4` (Node 20, deprecated) | `checkout@v7`, `setup-dotnet@v6`, `upload-artifact@v7` — each verified in its official `action.yml` to run on `node24`; `setup-dotnet@v6` still supports `global-json-file`; the `checkout@v7` change (fork-PR guard) affects only `pull_request_target`/`workflow_run`, which this workflow does not use. .NET stays 9 (`global.json`) |
| Fonts | — | `fonts-dejavu-core` installed: four Arabic/Unicode PDF unit tests (`[UnicodeFontFact]`) were **silently skipped on Linux** before |
| Formatting | not checked | `dotnet format whitespace --verify-no-changes` |
| Vulnerabilities | not checked | `dotnet list package --vulnerable --include-transitive`, fails if any is reported |
| Database tests | step existed (never reached in the failed run) | unchanged command; `SPI_REQUIRE_DOCKER=true` (Docker missing = failure, never skip); disposable `pgvector/pgvector:pg17-trixie` containers created by the tests |
| Results | `--logger trx` only, not uploaded | TRX per step, result check (`check-test-results.py`), job summary, artifact `test-results` (14 days), diagnostics on failure |
| Other | timeout 20 min | timeout 60 min; superseded runs of the same ref are cancelled |

**Allowed skip (documented, visible in the job summary):** `RealOcrTests.AScannedPageIsRecognizedLocallyWithPageMappingAndConfidence`
— real Tesseract OCR; the TesseractOCR package ships Windows native binaries only and the language data comes from
`scripts/Initialize-Ocr.ps1`. It is run locally with `SPI_REQUIRE_OCR=true` (see the Windows run in the progress
record). All other OCR behaviour (unavailable engine, failures, mixed PDFs) is covered on Linux by tests that do not
need the native engine. Real-model AI evaluation is not run in CI (no GPU, no models on hosted runners); it is a
documented local procedure.

## 7. Verification

| Run | Environment | Result |
| --- | --- | --- |
| Original CI command, original code | Linux container, Release | 17 total, 8 passed, **9 failed** (reproduction) |
| Original CI command, original code | Windows, Release | 17/17 passed (explains the local green) |
| `WorkerResilienceTests` | Windows | fails on the original worker, passes on the fix |
| Full updated workflow, all steps | Linux replica: `docker:27-dind` (a genuine Linux Docker engine, like a hosted runner) + `dotnet/sdk:9.0` sharing its network; source cloned from the repository (LF) plus the uncommitted changes | restore ✔, Release build ✔ 0 warnings, formatting ✔, vulnerable packages ✔ none, unit **457/457**, HTTP **17/17**, database **160 passed + 1 allowed skip**; result check: **634 passed, 0 failed, 1 allowed skip** |
| Full updated workflow again after all Phase 6 changes (P6-D05/D06, new tests) | Same Linux replica | unit **460/460**, HTTP **17/17**, database **160 + 1 allowed skip**: **637 passed, 0 failed, 1 allowed skip**; format and vulnerability steps clean |
| Full suite with `SPI_REQUIRE_DOCKER=true`, `SPI_REQUIRE_OCR=true` | Windows, Debug | **638 passed, 0 failed, 0 skipped** (final) |

Note on the replica: a plain container with `--network host` could not reach the random loopback ports that the tests
publish (Docker Desktop publishes them on the Windows host), which made all database tests fail in a first attempt.
That is a limitation of the local harness, not of CI; Docker-in-Docker removes it. Both helper containers were removed
with their volumes; the development containers were not touched.

### Owner steps to verify on GitHub

```powershell
git status                      # review the Phase 6 changes
git add -A; git commit -m "Phase 6: fix CI (evaluation worker startup), workflow update, testing and evaluation"
git push
# GitHub → Actions → Foundation CI → the new run: every step green, "Test result check" summary shows
# 0 failed and only the RealOcrTests allowed skip; the test-results artifact contains the TRX files.
```

Remaining CI limitations: no real OCR engine, no local AI models, no browser tests on the hosted runner; Windows-only
behaviour is not exercised in CI (local runs cover it).
