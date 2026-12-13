# Phase 5 handover — Security Implementation and Feature Completion

Date 2026-12-04. **Phase 5 is implemented but not accepted.** The migration has **not** been applied to the development
database, and no manual acceptance test has been executed. This is not a production-readiness statement. Phase 6 has
not been started. All changes are uncommitted on `main` (the owner stages, commits and pushes).

## 1. Executive summary

Phase 5 adds:

* security hardening of the existing application (5.2);
* optional TOTP two-factor authentication with recovery codes and an administrator reset (5.12);
* deterministic version comparison with an optional, validated local-AI change summary (5.5);
* advanced keyword, semantic and hybrid document search (5.7);
* in-application notifications with preferences (5.11);
* bookmarks and a richer employee dashboard (5.10);
* an extended administrator dashboard (5.9);
* an administrator AI evaluation workspace: datasets, background runs, deterministic metrics, human review, run comparison, CSV exports and aggregate usage analytics (5.8).

All new features use the existing access policy and retrieval scope. Automated tests cover authorization and leakage for every feature. AI guarantees are documented as either application-enforced or model-dependent (5.3).

Two security items need owner decisions:

* **Malware scanning.** The local ClamAV integration is implemented and tested with a test double, but it is disabled because no scanner is deployed. Uploads are therefore still **not** malware-scanned.
* **MFA enforcement.** MFA is optional; making it mandatory is the owner's decision.

## 2. Milestone status

| Milestone | Status | Notes |
| --- | --- | --- |
| 5.1 Requirements review, gap analysis, RTM, plan | Done | [phase-5-plan.md](phase-5-plan.md) (RTM with end-of-phase status, section 6). The original proposal is **not in the repository**; requirements were taken from the brief |
| 5.2 Security hardening | Implemented – tests pass; malware scanning **partial** | [phase-5-security-assessment.md](../security/phase-5-security-assessment.md), [malware-scanning.md](../security/malware-scanning.md) |
| 5.3 AI security | Implemented (documentation + regression tests) | [ai-security.md](../security/ai-security.md) § Phase 5 |
| 5.4 Approval workflows | **Deferred** (not started) | |
| 5.5 Version comparison | Implemented – tests pass | [phase-5-features.md](phase-5-features.md) |
| 5.6 Governance | **Deferred** | |
| 5.7 Advanced search | Implemented – tests pass | |
| 5.8 AI evaluation dashboard | Implemented – tests pass (import of CLI reports not implemented) | [ai-evaluation.md](../architecture/ai-evaluation.md) |
| 5.9 Administrator dashboard | Implemented – tests pass | |
| 5.10 Employee dashboard + bookmarks | Implemented – tests pass | |
| 5.11 Notifications | Implemented – tests pass | |
| 5.12 MFA (TOTP) | Implemented – tests pass; optional | |
| 5.13 .NET 10, 5.14 reliability, 5.15 UI redesign | **Deferred** | |
| Manual acceptance | **Not executed** | [phase-5-manual-acceptance-tests.md](phase-5-manual-acceptance-tests.md) |

## 3. Technical changes

* **Domain:**
  * `Notifications/` (Notification, NotificationPreference);
  * `Evaluation/` (dataset, case, run, result);
  * `Identity/MfaLoginChallenge`;
  * `DocumentBookmark`;
  * malware-scan fields on `DocumentVersion`;
  * 20 new audit actions.
* **Application:**
  * `Auth/MfaService`, `Auth/Totp` (TOTP, Base32, recovery codes); `AuthService` two-step login;
  * `Documents/{BookmarkService, VersionComparisonService, TextDiff}`;
  * `Search/DocumentSearchService`;
  * `Notifications/NotificationService` (publisher + user service);
  * `Evaluation/{EvaluationService, EvaluationRunner, EvaluationScoring}` (+ analytics);
  * `Security/MalwareScanning`;
  * extended `DashboardService`;
  * `DocumentDeletionService` also removes bookmarks and notifications and redacts evaluation answers.
* **Infrastructure:**
  * `Security/Phase5Security.cs` (ClamAV adapter, disabled scanner, Data Protection MFA protector);
  * `Ai/EvaluationWorker.cs`;
  * EF configurations; migration `20261204150934_Phase5SecurityAndFeatures` (additive).
* **API:**
  * `Phase5Controllers.cs`; MFA endpoints;
  * login `202` challenge;
  * request body limits (`Security/RequestBodyLimits.cs`);
  * four new rate-limit policies.
* **Web:**
  * pages: MFA sign-in step, Security (local QR via QRCoder), Search, Compare, Notifications (+ preferences), Saved documents, Administration → AI evaluation (datasets, runs, comparison, analytics);
  * notification bell; dashboards; COOP/CORP headers;
  * CSS using design-system tokens; icons.
* **Tests:**
  * `tests/SecurityPolicy.UnitTests/Phase5` (57 tests);
  * `tests/SecurityPolicy.IntegrationTests/Phase5` (24 tests);
  * test containers now also remove their anonymous volume.
* **Dependencies:** QRCoder 1.9.0 (MIT, Web). No other package changes; .NET 9 kept.
* **Documentation:**
  * new: `phase-5-plan`, `phase-5-progress`, `phase-5-features`, `phase-5-manual-acceptance-tests`, this handover, `ai-evaluation`, `phase-5-security-assessment`, `malware-scanning`;
  * updated: `ai-security`, `schema`, `README`, `project-handover`, `CLAUDE.md`.

Details: features, API and configuration in [phase-5-features.md](phase-5-features.md); schema in
[schema.md](../database/schema.md) § Phase 5.

## 4. Testing results

The final run is recorded in [phase-5-progress.md](phase-5-progress.md) § Test results. Summary:

| Check | Result |
| --- | --- |
| Build (`dotnet build --no-restore`) | 0 warnings, 0 errors |
| Unit tests | 455 passed (57 new), 0 failed, 0 skipped |
| Integration tests (`SPI_REQUIRE_DOCKER=true`, disposable pgvector PostgreSQL 17, test AI providers, real OCR worker) | 175 passed (24 new), 0 failed, 0 skipped |
| `dotnet format whitespace --verify-no-changes` | clean |
| `dotnet list package --vulnerable --include-transitive` | no vulnerable packages (11 projects) |
| Migration rehearsal on a restored copy of the development database (100 documents, 108 versions, 34,883 chunks) | up ≈ 1.9 s; 108 versions `NotScanned`; all 8 tables created; row counts unchanged; down to Phase 4 and up again succeeded. Copy, dump and volume deleted afterwards |

Not tested:

* a real ClamAV instance;
* real authenticator apps;
* real e-mail delivery of notifications;
* the AI change summary and evaluation runs with the real local model (tests use deterministic test providers);
* browser rendering and accessibility checks of the new pages.

## 5. Owner instructions (PowerShell)

Run from the repository root.

```powershell
# 0. Build and test (Docker Desktop running)
dotnet restore --configfile NuGet.Config; dotnet build --no-restore
$env:SPI_REQUIRE_DOCKER='true'; dotnet test --no-build

# 1. Back up the development database first (custom-format dump, stays on this machine; contains password hashes)
New-Item -ItemType Directory -Force C:\backup | Out-Null
docker exec securitypolicy-postgres sh -c 'pg_dump -U "$POSTGRES_USER" -d securitypolicy_app_db -Fc -f /tmp/spi-before-phase5.dump'
docker cp securitypolicy-postgres:/tmp/spi-before-phase5.dump C:\backup\spi-before-phase5.dump
docker exec securitypolicy-postgres rm /tmp/spi-before-phase5.dump

# 2. Optional: review the SQL first
$env:ASPNETCORE_ENVIRONMENT='Development'
dotnet ef migrations script 20261203110957_Phase4PublicationIdentifiersAndOcr 20261204150934_Phase5SecurityAndFeatures --idempotent --project src/SecurityPolicy.Infrastructure --startup-project src/SecurityPolicy.Api -o C:\backup\phase5.sql

# 3. Apply the Phase 5 migration (additive; existing versions become NotScanned)
dotnet ef database update 20261204150934_Phase5SecurityAndFeatures --project src/SecurityPolicy.Infrastructure --startup-project src/SecurityPolicy.Api

# 4. Verify
docker exec securitypolicy-postgres sh -c 'psql -U "$POSTGRES_USER" -d securitypolicy_app_db -c "SELECT \"MigrationId\" FROM \"__EFMigrationsHistory\" ORDER BY 1 DESC LIMIT 2;" -c "SELECT \"MalwareScanStatus\", count(*) FROM \"DocumentVersions\" GROUP BY 1;"'

# 5. Run the application and execute docs\development\phase-5-manual-acceptance-tests.md
dotnet run --project src/SecurityPolicy.Api --launch-profile https
dotnet run --project src/SecurityPolicy.Web --launch-profile https

# Rollback if needed (drops only Phase 5 tables/columns and their data)
# dotnet ef database update 20261203110957_Phase4PublicationIdentifiersAndOcr --project src/SecurityPolicy.Infrastructure --startup-project src/SecurityPolicy.Api
```

No reprocessing or re-indexing is needed: the extraction pipeline (`spi-pipeline-3.0`), models and embedding space are
unchanged.

Decisions requested from the owner:

1. **Malware scanner:** approve or decline deploying ClamAV locally on the API host, as described in [malware-scanning.md](../security/malware-scanning.md).
2. **MFA enforcement:** keep MFA optional, or require it (for example for administrators first).
3. **Docker housekeeping:** about 150 dangling anonymous volumes exist. They are left from earlier test runs (fictional data), and the test fix prevents new ones. Delete them only if you choose to, after checking that no named development volume is affected: `docker volume ls -f dangling=true`. I did not delete them.

## 6. Remaining backlog

* Deferred by the owner:
  * 5.4 approval workflows;
  * 5.6 governance (review dates, owner workflows);
  * 5.13 .NET 10 LTS upgrade;
  * 5.14 reliability (backups, monitoring);
  * 5.15 UI redesign.
* Malware scanner deployment (after approval) and a test with the EICAR string.
* Optional: mandatory MFA; WebAuthn/passkeys; "remember this device".
* Evaluation:
  * import of the offline CLI reports;
  * dataset/run deletion and a retention policy;
  * model-assisted grading (deliberately not implemented).
* Final documentation phase: prompt library (R15), full human-review guideline (R16), recommendations (R17).
* Manual acceptance of Phase 4 (still open) and Phase 5.
* Browser and accessibility review of the new pages.
* Production items (unchanged):
  * persistent MVC ticket store and e-mail queue;
  * database TLS and least-privilege roles;
  * backups and monitoring;
  * parser isolation;
  * OCR worker sandboxing;
  * reverse-proxy limits;
  * penetration test.

## 7. Readiness assessment

* **Development/demonstration:** ready for the owner's acceptance testing once the migration is applied.
* **Production:** **not ready.** Blocking items:
  * no active malware scanning;
  * out-of-support .NET 9;
  * in-memory session ticket store and e-mail queue;
  * missing database TLS, least-privilege roles, backups and monitoring;
  * in-process document parsers;
  * no penetration test;
  * MFA not enforced;
  * small local models can answer wrongly.
* **Phase 5 acceptance:** pending. It requires the owner's migration and the manual acceptance tests; nothing in this document marks Phase 5 as accepted.
