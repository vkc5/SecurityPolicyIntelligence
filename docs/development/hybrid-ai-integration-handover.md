# Hybrid AI provider integration — handover (2026-12-20)

**Status: implemented, migration applied, real DeepSeek smoke test passed; owner acceptance pending.** With the owner's
approval (2026-12-20) the migration `20261220103052_HybridAiProviders` was applied to `securitypolicy_app_db` after a verified
backup, and a minimal paid smoke test was run with fictional documents (§ 7). The development application runs in **Local**
mode (no settings row stored). GitHub Actions has not run these changes (they are unstaged; the owner commits and pushes).

## 1. What was built

| Area | Result |
| --- | --- |
| Modes | **Local AI** (Ollama `gemma4:e4b-it-qat`; questions and automatic AI work make zero external requests and never fall back to external — explicit administrator DeepSeek tests/evaluation runs excepted, § 7.4) and **Hybrid AI** (DeepSeek `deepseek-flash` for answer generation). Embeddings stay Ollama `bge-m3` in both; no re-indexing, one index. Switched at runtime by administrators, no restart. |
| Architecture | `IGenerationRouter` → `IGenerationSession` with one captured `GenerationProfile` per operation (answer incl. query understanding and correction, change summary, diagnostics, whole evaluation run). Providers behind `IGenerationProvider` (Ollama, DeepSeek, Test). No provider conditionals in controllers or views. Diagram: [ai-provider-architecture.md](../architecture/ai-provider-architecture.md#hybrid-ai-local-and-hybrid-modes-2026-12-20). |
| Settings | `AiProviderSettings` row (non-secret, versioned, audited with old → new values); configuration supplies only the initial defaults and the key. Activation of Hybrid requires the key **and** a successful free connection check, otherwise the previous configuration is kept. |
| Administration → AI provider settings | Mode, active provider/model, embedding provider/model, key Configured / Not configured, last change and administrator, last successful checks, DeepSeek model, thinking (default off), max output tokens, timeout, spending limit, fallback (default off), prices; Test Ollama / Test DeepSeek (free checks; optional tiny billable prompt) showing reachable / authenticated / model available / balance sufficient / balance / failure kind. |
| Usage and budget | `AiUsageRecords` per billable attempt (tokens incl. cache hit/miss and reasoning, estimated cost, duration, outcome, operation, model, evaluation run — no prompt content). Spending limit (initially 5 USD, all-time) enforced **before** dispatch under a database lock, counting in-flight reservations at maximum cost. Dashboard (Administration → AI provider settings → External usage and cost): totals, cache-hit rate, budget, per day (with bars), per operation, per model, per evaluation run, date filter. |
| Errors | 401/403, 402, 429, 5xx, timeouts, context length, invalid requests, content filter, blank JSON content, missing key, budget — mapped to safe messages; bounded retries only for transient failures; optional administrator fallback DeepSeek → Ollama, labelled. |
| Assistant | Subtle label of the provider that actually wrote each answer ("Local AI — Gemma 4", "Hybrid AI — DeepSeek Flash", "… (local fallback)"), kept on historical answers; notice while Hybrid is active. RAG, citations, validation, insufficient-evidence behaviour and Arabic support unchanged; reasoning text is never shown or stored. |
| Evaluation | New start page per run: provider (current setting / Local / DeepSeek) and thinking, without changing the global setting; upper-bound cost estimate vs remaining budget; explicit confirmation for paid runs; the run's profile is stored and used for every question; no fallback inside runs; stops (partial results kept) on budget or balance exhaustion; run pages show provider, external cost, requests and the estimate. |
| Audit | `ai.mode.changed`, `ai.provider_settings.changed`, `ai.provider_settings.rejected`, `ai.provider.connection_tested`; assistant, comparison and evaluation audit metadata include the provider. Never the key, prompts or answers. |

New files: `Domain/Ai/ProviderSettings.cs`, `Application/Ai/{Generation,AiProviderSettingsService}.cs`,
`Contracts/Ai/AiProviderContracts.cs`, `Infrastructure/Ai/{DeepSeekProviders,AiUsageLedger}.cs`,
`Infrastructure/Persistence/Configurations/HybridAiConfigurations.cs`, the migration, `Web/Areas/Admin/Controllers/AiProviderController.cs`,
`Web/Areas/Admin/Views/AiProvider/{Index,Usage}.cshtml`, `Web/Areas/Admin/Views/Evaluation/StartRun.cshtml`, tests under
`tests/*/HybridAi/`. Modified: the assistant, query understanding, version comparison, AI status, evaluation service and
runner (now use sessions), Ollama/Test providers, contracts, EF configuration and snapshot, `appsettings.json` (defaults,
empty key), admin navigation, evaluation and assistant views, `site.css`, documentation.

### Provider-specific adjustments (documented, deliberate)

- DeepSeek has no JSON-schema mode: structured steps use `response_format: json_object` and the schema is appended to
  the system prompt. Output is still validated by the unchanged `AnswerValidator`.
- Thinking is always sent explicitly (`disabled` by default) because DeepSeek enables it by default; temperature is sent
  only without thinking. With thinking, `max_tokens` = the administrator limit (≥ 2,048), since reasoning shares it.
- `Ai:DeepSeek:ContextTokens` = 65,536 bounds the RAG prompt budget for DeepSeek (the model supports 1M; the larger budget
  would only raise cost).
- The spending limit is all-time (cumulative). Raise it deliberately; it is not a monthly allowance.

## 2. Configure the key (you do this; never paste it into a chat)

```powershell
# User Secrets (development). Prompts, so the key is not in your shell history:
$key = Read-Host "DeepSeek API key" -AsSecureString
dotnet user-secrets set "Ai:DeepSeek:ApiKey" ([System.Net.NetworkCredential]::new('', $key).Password) --project src/SecurityPolicy.Api
Remove-Variable key

# Or, for one PowerShell session only (environment variable):
$env:Ai__DeepSeek__ApiKey = [System.Net.NetworkCredential]::new('', (Read-Host "DeepSeek API key" -AsSecureString)).Password

# Check presence without printing it:
dotnet user-secrets list --project src/SecurityPolicy.Api | Select-String -SimpleMatch "Ai:DeepSeek:ApiKey" -Quiet
```

Restart the API afterwards. Also set a spending cap in your DeepSeek account; the application's limit only covers this
application's requests. Review DeepSeek's terms and privacy policy for data retention (the API documentation does not
state it).

## 3. Back up, migrate and verify the development database (owner step)

```powershell
# 0. Stop the API and Web you are running. Build and test first (Docker Desktop running).
dotnet restore --configfile NuGet.Config; dotnet build --no-restore
$env:SPI_REQUIRE_DOCKER='true'; dotnet test --no-build

# 1. Backup (custom-format dump; stays on this machine; contains password hashes)
New-Item -ItemType Directory -Force C:\backup | Out-Null
docker exec securitypolicy-postgres sh -c 'pg_dump -U "$POSTGRES_USER" -d securitypolicy_app_db -Fc -f /tmp/spi-before-hybrid-ai.dump'
docker cp securitypolicy-postgres:/tmp/spi-before-hybrid-ai.dump C:\backup\spi-before-hybrid-ai.dump
docker exec securitypolicy-postgres rm /tmp/spi-before-hybrid-ai.dump

# 2. Optional: review the SQL
$env:ASPNETCORE_ENVIRONMENT='Development'
dotnet ef migrations script 20261204150934_Phase5SecurityAndFeatures 20261220103052_HybridAiProviders --idempotent --project src/SecurityPolicy.Infrastructure --startup-project src/SecurityPolicy.Api -o C:\backup\hybrid-ai.sql

# 3. Apply (additive: two new tables, five nullable/defaulted columns; no data or embedding changes)
dotnet ef database update 20261220103052_HybridAiProviders --project src/SecurityPolicy.Infrastructure --startup-project src/SecurityPolicy.Api

# 4. Verify
docker exec securitypolicy-postgres sh -c 'psql -U "$POSTGRES_USER" -d securitypolicy_app_db -c "SELECT \"MigrationId\" FROM \"__EFMigrationsHistory\" ORDER BY 1 DESC LIMIT 1;" -c "SELECT count(*) AS embeddings FROM \"ChunkEmbeddings\";" -c "SELECT count(*) AS settings_rows FROM \"AiProviderSettings\";"'

# Rollback if needed (drops only the Hybrid AI tables/columns and their data)
# dotnet ef database update 20261204150934_Phase5SecurityAndFeatures --project src/SecurityPolicy.Infrastructure --startup-project src/SecurityPolicy.Api
```

Rehearsal (2026-12-20) on a disposable container restored from a read-only dump of `securitypolicy_app_db`: up and
down both succeeded; documents 100, versions 108, chunks 34,883, embeddings 34,883 (identical id/space hash), messages 54,
audit records 1,413, users 2 — unchanged after up and after down. Historical answers have no provider (shown as the
local model). The development database stayed at `20261204150934_Phase5SecurityAndFeatures`.

## 4. Use it

- **Activate Hybrid:** Administration → AI provider settings → Test DeepSeek (free) → choose *Hybrid AI* → Save.
  Refused (with the reason) if the key is missing or the check fails; the current mode is kept.
- **Return to Local:** choose *Local AI* → Save. Takes effect for the next question; no external request is made in Local mode.
- **Cost:** External usage and cost shows the application's estimate; the connection test shows DeepSeek's account balance.
  Prices are editable (verify them on DeepSeek's pricing page). `AlwaysUsePeakPricing` (on) budgets conservatively.

## 5. Test results (2026-12-20, Windows, Release, `SPI_REQUIRE_DOCKER=true`)

| Check | Result |
| --- | --- |
| Build (whole solution, Release) | 0 errors, 0 warnings |
| Unit tests | **535 passed**, 0 failed, 0 skipped (75 new Hybrid AI tests) |
| Integration tests (disposable pgvector containers) | **189 passed**, 0 failed, 0 skipped (10 new API + 1 new Web) |
| `dotnet format whitespace --verify-no-changes` | clean |
| `dotnet list package --vulnerable --include-transitive` | no vulnerable packages in any project |
| Migration rehearsal (restored copy, up + down) | passed; data and embeddings unchanged |
| Browser (Edge via Playwright, isolated API/Web on a throwaway DB, DeepSeek = loopback fake) | 21 page/viewport combinations (desktop 1440, tablet 820, phone 390): no horizontal overflow, no console/CSP errors, no external requests, key never in the DOM; connection test, Hybrid activation, assistant notice (desktop/phone), return to Local: all passed |

Key integration evidence: Local mode makes no DeepSeek request and records no usage; in Hybrid mode every outgoing
payload is captured and contains the authorized passage but never the restricted document's text or title, the key,
user e-mail or id; thinking is sent as disabled; usage rows match the requests; mode changes and rejections are audited;
stale settings edits are refused; 20 concurrent reservations against a 0.05 USD limit admit exactly 5; a 0 USD limit
blocks the request before it is sent; fallback is off by default and labelled when on; a paid evaluation run needs
confirmation, uses DeepSeek for every question and leaves the global mode unchanged.

## 6. Remaining verification (owner)

1. ~~Apply the migration~~ — done 2026-12-20 (§ 7.1).
2. ~~Configure the key~~ — done by the owner. Run the manual acceptance tests: [hybrid-ai-manual-acceptance-tests.md](hybrid-ai-manual-acceptance-tests.md).
3. ~~Real-API smoke test~~ — done 2026-12-20 with approval (§ 7.2–7.3), estimated 0.0020 USD. Nothing in this repository sends a paid request on its own.
4. GitHub Actions: not verified for these changes. CI needs no key (all DeepSeek traffic is mocked).
5. Owner review of DeepSeek's terms/data retention before production use; production limitations in `CLAUDE.md` still apply.

The evaluation CLI (`tests/SecurityPolicy.Evaluation`) uses the mode stored in the database it connects to; its own
disposable database has no settings row, so it runs Local unless `Ai:DefaultMode=Hybrid` is configured.

## 7. Migration and real DeepSeek smoke test (2026-12-20, owner-approved)

### 7.1 Development database

1. Stopped the running Web application (no API was running).
2. Backup `C:\backup\spi-before-hybrid-ai-20261220T111744Z.dump` (232 MB, custom format, SHA-256 `a68c40c2…6457c0`). Verified by
   restoring it into a disposable pgvector container: content hashes of 24 tables identical to the live database.
3. `dotnet ef database update 20261220103052_HybridAiProviders` — applied; history shows it after `Phase5SecurityAndFeatures`.
4. Per-table row count and content hash (all columns except the five new ones) before vs after, **identical** for all 24 tables:
   users 2, role assignments 2, documents 100, versions 108, permissions 2, categories 11, chunks 34,883, embeddings 34,883,
   extracted blocks 283,922, processing jobs 211/results 208, embedding jobs 208, conversations 7, messages 54, citations 55,
   audit records 1,413, sessions 49, notifications 2. New tables empty; the 54 historical messages have no provider (shown as local).
5. API (`https://localhost:7002`, health ready) and Web (`https://localhost:7001`) started from the updated build and left running.

### 7.2 Smoke environment

Run against a **throwaway** pgvector database (not the development database) with only two fictional DOCX documents
("Harborlight Remote Access Standard", Internal; "Harborlight Vault Key Ceremony Procedure", Restricted with an individual
View grant to a fictional employee), the real key from User Secrets, and a loopback recording proxy in front of
`api.deepseek.com` (records request/response bodies, never headers). Spending limit set to **0.01 USD** as a hard cap.
The environment was removed afterwards; the development database received no test data.

### 7.3 Results

| Check | Result |
| --- | --- |
| Default mode of a fresh installation | Local, Gemma 4, settings not stored, key Configured |
| Test Ollama / Test DeepSeek (free) | Both succeeded; DeepSeek: key accepted, `deepseek-flash` available, balance 5.00 USD; only `GET /models` and `GET /user/balance` sent |
| Billable test prompt | 19 input / 1 output tokens, 0.0000069 USD |
| Local question | Answered by "Local AI — Gemma 4" with a verified citation; **0** requests reached the proxy; no usage row |
| Activate Hybrid (no restart) | Free probe, then "Hybrid AI — DeepSeek Flash" |
| Hybrid question (restricted document, granted) | Correct answer, 2 citations to the right sections, both support-verified, label "Hybrid AI — DeepSeek Flash"; payload: `deepseek-flash`, thinking disabled, JSON mode for structured steps |
| Local → Hybrid → Local → Hybrid without restart or re-indexing | Each switch effective for the next question; embeddings untouched |
| Usage records | 6 rows for 6 chat calls; input, cache-hit, cache-miss, output and reasoning (0) tokens equal DeepSeek's reported usage; every estimate equals the peak-price formula; no reservation left open; dashboard total 0.00198 USD, remaining 0.00802 USD of 0.01 |
| Stored provider labels | 3 DeepSeek and 2 Ollama answers, no fallback |
| **Revocation** (grant removed after the Hybrid answer) | Old answer hidden ("relied on a document you can no longer access"), empty content, no citations; both citations and the document → 404; conversation JSON contains none of 7 marker phrases. Follow-up in the same conversation and a new direct question → Insufficient evidence; the DeepSeek payloads contained **no** marker phrase, no part of the earlier answer (replaced by "(no answer shown)") and not the revoked document's title in the available-document list. The employee's own earlier question text is included as conversation context (user input, not document content). |
| API key exposure | Key and 12/14-character fragments searched in the smoke API log (1.17 M chars), Web log, dev API/Web logs, recorded payloads, rendered pages (employee and administrator), a full data dump of the smoke database including audit records, and the development database's audit metadata: **0 hits**. Logs contain only HttpClient method/URL lines for DeepSeek; no questions, answers or document text |
| UI (Edge) | Assistant shows the Hybrid notice, the per-answer provider label and the hidden-answer notice; administrator pages without console errors |
| Total estimated cost | **0.0020 USD** (peak prices; the run was on a Sunday, so DeepSeek bills off-peak, about half) |

### 7.4 Local mode and explicit administrator actions

In Local mode nothing a user does — questions, follow-ups, version comparison summaries — and nothing automatic contacts
DeepSeek, and there is no fallback to it. Two **explicit administrator actions** are deliberate exceptions:

- **Test DeepSeek** on the provider settings page: free `GET /models` and `GET /user/balance` (always), plus one tiny billable
  prompt only when the checkbox is ticked. Needed to check the key before activating Hybrid. Audited (`ai.provider.connection_tested`).
- **An evaluation run started with provider "DeepSeek"**: sends the evaluation questions and the passages retrieved for the
  run's administrator scope, after the cost estimate is shown and confirmed. Audited (`ai.evaluation.run_requested`) and
  recorded in usage.

The settings page, its confirmation message and the security documentation now say this explicitly (previously the Local
option read "No external AI request is ever made", which was too broad). If you want Local to block these as well, that is
a small change (refuse DeepSeek evaluation runs and the DeepSeek test while Local is active) — not made without your decision.
