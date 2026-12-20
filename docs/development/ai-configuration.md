# AI configuration and operations (Phase 4)

Everything runs locally; no API key is required. Section `Ai` in `src/SecurityPolicy.Api/appsettings.json` (all
defaults, `Enabled: false`); `appsettings.Development.json` sets `Ai:Enabled: true`. Override with environment variables
(`Ai__Generation__Model=...`) or User Secrets. The application works fully with AI disabled (documents, processing,
search by title); the assistant then reports "not enabled".

## 1. Hardware and software

| | Minimum | Tested |
| --- | --- | --- |
| GPU | Optional. NVIDIA with ≥ 8 GiB VRAM for the default models; CPU-only works but generation takes tens of seconds | RTX 5070 12 GiB, driver 610.88, Docker Desktop WSL2 GPU support |
| RAM | 16 GiB (CPU mode needs ≈ 8 GiB free for the models) | 62 GiB |
| Disk | ≈ 8 GB for the two default models (`ollama_models` volume) | |
| Docker | Compose v2; NVIDIA Container Toolkit / Docker Desktop GPU support for acceleration | |

Nothing is tied to this machine: the compose files, model names and limits are configuration.

## 2. Start the local AI runtime

```powershell
powershell.exe -NoProfile -ExecutionPolicy RemoteSigned -File scripts\Initialize-LocalAi.ps1          # GPU if usable
powershell.exe -NoProfile -ExecutionPolicy RemoteSigned -File scripts\Initialize-LocalAi.ps1 -CpuOnly
```

The script starts only the `ollama` service (`docker compose [-f docker-compose.gpu.yml] --profile ai up -d --no-deps
ollama`), pulls `bge-m3` and the configured generation model, runs a fictional embedding probe and checks that
PostgreSQL offers pgvector. It never touches the database container. Manual equivalent:

```powershell
docker compose -f docker-compose.yml -f docker-compose.gpu.yml --profile ai up -d --no-deps ollama
docker exec securitypolicy-ollama ollama pull bge-m3
docker exec securitypolicy-ollama ollama pull gemma4:e4b-it-qat
docker exec securitypolicy-ollama ollama ps        # PROCESSOR should read "100% GPU"
```

## 3. pgvector on the existing database (done on this machine 2026-12-01)

`docker-compose.yml` now uses `pgvector/pgvector:pg17-trixie` (same PostgreSQL 17.12 build on Debian trixie as
`postgres:17`, plus pgvector 0.8.x) with the same `postgres_data` volume. Procedure used (repeat on another machine):

```powershell
# 1. backup (protected folder, contains password hashes)
$u = (docker exec securitypolicy-postgres printenv POSTGRES_USER).Trim()
docker exec securitypolicy-postgres pg_dump -U $u -d securitypolicy_app_db -Fc -f /tmp/pre-phase4.dump
docker cp securitypolicy-postgres:/tmp/pre-phase4.dump "$env:LOCALAPPDATA\SecurityPolicyIntelligence\backups\"
# 2. verify the backup restores (any disposable pgvector container) and compare table counts
# 3. recreate only the database container with the new image (volume reused, ~10 s downtime, stop API/Web first)
docker compose up -d --no-deps postgres
docker exec securitypolicy-postgres psql -U $u -d securitypolicy_app_db -c "select version()"
```

Rollback of the image: set `image: postgres:17` again and `docker compose up -d --no-deps postgres` — possible only
**before** the Phase 4 migration created the `vector` extension; afterwards restore the backup into a pgvector container.

## 4. Apply the migration (owner step — not yet applied to the live database)

```powershell
$env:ASPNETCORE_ENVIRONMENT='Development'
dotnet ef database update --project src/SecurityPolicy.Infrastructure --startup-project src/SecurityPolicy.Api
```

`Phase4AiRetrieval` is additive: extensions `vector` and `pg_trgm`, five new tables, a stored generated `SearchVector`
column and two GIN indexes on `DocumentChunks` (chunk text is not modified), a partial HNSW index. Measured on two
restored copies of the live database: 2.3–2.5 s, all row counts unchanged. Backup taken immediately before:
`%LOCALAPPDATA%\SecurityPolicyIntelligence\backups\securitypolicy_app_db-pre-phase4-migration-20261201T194600Z.dump`
(SHA-256 4BF081A8…0819). Verify afterwards:

```powershell
docker exec securitypolicy-postgres psql -U $u -d securitypolicy_app_db -c "select extname, extversion from pg_extension"
docker exec securitypolicy-postgres psql -U $u -d securitypolicy_app_db -c 'select count(*) from "DocumentChunks" where "SearchVector" is not null'
```

Recovery if anything goes wrong: `dotnet ef database update Phase3RefinementStructure` (Down drops only the Phase 4
objects) or restore the backup with `pg_restore --clean`.

## 5. Run and index

```powershell
dotnet run --project src/SecurityPolicy.Api --launch-profile https   # https://localhost:7002
dotnet run --project src/SecurityPolicy.Web --launch-profile https   # https://localhost:7001
```

New uploads, versions and reprocessing are indexed automatically. Existing documents: **Administration → AI and
indexing → Index missing** (batch size ≤ 500). After renaming or recategorising documents: **Re-index outdated**.

## 6. Recovering failed indexing

- Failed job (provider down, model missing): fix the cause (`scripts\Initialize-LocalAi.ps1`), then **Retry** on the job
  or **Index missing** for all. Vectors written before the failure are reused.
- Stuck "Running" job after a crash: recovered automatically when its lease expires (≤ 3 minutes) and retried.
- Wrong dimensions / model change: set `Ai:Embedding:Model` and `Dimensions`, restart, run **Index missing** (new space).
  For spaces other than `ollama/bge-m3/1024` add a partial HNSW index by migration before the collection exceeds
  `ExactSearchMaximumChunks`.

## 7. Settings reference (defaults)

| Key | Default | Notes |
| --- | --- | --- |
| `Ai:Enabled` | false (Development: true) | master switch |
| `Ai:AllowTestProviders` | false | automated tests only |
| `Ai:Ollama:BaseUrl` / `AllowNonLoopbackEndpoint` | http://127.0.0.1:11434 / false | non-loopback needs explicit risk acceptance |
| `Ai:Ollama:MaximumRetries` / `RetryBaseDelayMilliseconds` | 3 / 500 | exponential back-off + jitter |
| `Ai:Embedding:Model` / `Dimensions` / `MaximumInputTokens` / `BatchSize` / `TimeoutSeconds` | bge-m3 / 1024 / 8192 / 16 / 120 | |
| `Ai:Generation:Model` / `ContextTokens` / `MaximumOutputTokens` / `TimeoutSeconds` / `EnableThinking` / `Temperature` | gemma4:e4b-it-qat / 16384 / 1536 / 180 / false / 0 | alternative: gemma4:12b-it-qat (≥ 16 GiB VRAM) |
| `Ai:Indexing:*` | worker on, auto-index on, poll 5 s, lease 180 s, 5 attempts, retry 30 s doubling, 1 concurrent job, batch ≤ 500 | |
| `Ai:Retrieval:*` | see [hybrid-retrieval.md](../architecture/hybrid-retrieval.md) | tuned on the evaluation set |
| `Ai:Assistant:*` | question ≤ 1,000 chars, 6 requests/min/user, 1 concurrent generation, queue 120 s, 2 history turns, 1 correction, retention 180 days, 200 conversations/user | |
| Web `Api:AssistantTimeoutSeconds` | 420 | MVC → API timeout for questions |
| Compose `OLLAMA_IMAGE_TAG`, `OLLAMA_PORT`, `OLLAMA_KEEP_ALIVE`, `PGVECTOR_IMAGE_TAG` | 0.40.19, 11434, 30m, pg17-trixie | optional `.env` overrides |

## Refinement settings (2026-12-02)

| Setting | Default | Meaning |
| --- | --- | --- |
| `Ai:Assistant:QueryUnderstandingEnabled` | `true` | One local-model call per message to interpret it in its conversation (intent, follow-up resolution, language, named documents, search queries). `false` = deterministic fallback (Phase 4 behaviour, no small-talk/clarification detection). |
| `Ai:Assistant:QueryUnderstandingMaximumOutputTokens` | 400 | Output cap of that call. |
| `Ai:Assistant:HistoryTurns` | 3 (was 2) | Earlier question/answer pairs used as context (visible answers only). |
| `Ai:Retrieval:AdditionalQueryWeight` | 0.7 | RRF weight of the plan's extra queries (the question has 1). |
| `Ai:Retrieval:FocusBoost` | 1.6 | Score multiplier for chunks of documents the question names. |
| `Ai:Retrieval:MaximumUnfocusedEvidence` | 2 | With named documents, evidence anchors allowed from other documents. |
| `Ai:Retrieval:MaximumSupportingEvidence` | 3 | With a pinned identifier section, other anchors allowed. |
| `Ai:Retrieval:MaximumCarriedEvidence` | 4 | Previously cited chunks carried into a verification follow-up. |

No model change: `gemma4:e4b-it-qat` still serves both the understanding and the answer call (one resident model,
no swapping). Measurements: [phase-4-refinement-report.md](phase-4-refinement-report.md).

## Phase 4 final (2026-12-03)

- OCR settings: `DocumentProcessing:Ocr` (disabled in `appsettings.json`, enabled in `appsettings.Development.json`);
  reference and limits in [ocr.md](../architecture/ocr.md). Install language data and self-test with
  `powershell -File scripts\Initialize-Ocr.ps1`.
- Publication identifiers: [publication-identifiers.md](../architecture/publication-identifiers.md).
- Migration `20261203110957_Phase4PublicationIdentifiersAndOcr` (additive; 9 columns, 5 checks) and the complete owner
  procedure: [phase-4-final-handover.md](phase-4-final-handover.md).

## Hybrid AI — DeepSeek (2026-12-20)

Answer generation can use DeepSeek (Hybrid mode) instead of the local Gemma model. Embeddings always stay on Ollama
`bge-m3`; switching modes never re-indexes. Architecture: [ai-provider-architecture.md](../architecture/ai-provider-architecture.md#hybrid-ai-local-and-hybrid-modes-2026-12-20).
Handover and commands: [hybrid-ai-integration-handover.md](hybrid-ai-integration-handover.md).

### API key (server configuration only)

The key is never stored in appsettings, `.env`, PostgreSQL, the browser or logs. Set it yourself on the API host:

```powershell
# Option A — User Secrets (development; prompts so the key is not in your shell history)
$key = Read-Host "DeepSeek API key" -AsSecureString
dotnet user-secrets set "Ai:DeepSeek:ApiKey" ([System.Net.NetworkCredential]::new('', $key).Password) --project src/SecurityPolicy.Api
Remove-Variable key

# Option B — environment variable for the API process only (current session)
$env:Ai__DeepSeek__ApiKey = [System.Net.NetworkCredential]::new('', (Read-Host "DeepSeek API key" -AsSecureString)).Password

# Check only whether it is configured (never prints the value)
dotnet user-secrets list --project src/SecurityPolicy.Api | Select-String -SimpleMatch "Ai:DeepSeek:ApiKey" -Quiet

# Remove it
dotnet user-secrets remove "Ai:DeepSeek:ApiKey" --project src/SecurityPolicy.Api
```

Restart the API after changing the key. The settings page then shows **API key: Configured**.

### Settings reference (`Ai:` section; defaults)

| Setting | Default | Notes |
| --- | --- | --- |
| `DefaultMode` | `Local` | Used only until an administrator first saves the provider settings (then the database row wins). |
| `DeepSeek:BaseUrl` | `https://api.deepseek.com` | HTTPS required (http only for loopback test doubles). |
| `DeepSeek:ApiKey` | empty | User Secrets / `Ai__DeepSeek__ApiKey` only. |
| `DeepSeek:Model` | `deepseek-flash` | Initial value; administrators can change it on the settings page. |
| `DeepSeek:ThinkingEnabled` | `false` | Initial value. Always sent explicitly (DeepSeek defaults to thinking on). |
| `DeepSeek:MaximumOutputTokens` | `4096` | 256–16,384; ≥ 2,048 with thinking. |
| `DeepSeek:TimeoutSeconds` | `120` | 10–600, per request. |
| `DeepSeek:MaximumRetries` | `1` | 0–3, transient failures only. |
| `DeepSeek:RetryBaseDelayMilliseconds` | `1000` | Exponential back-off with 25 % jitter. |
| `DeepSeek:MaximumConcurrentRequests` | `4` | Concurrent external generations per API instance. |
| `DeepSeek:ContextTokens` | `65536` | Prompt budget used by the RAG pipeline for DeepSeek (model supports 1M). |
| `DeepSeek:SpendingLimitUsd` | `5` | Initial all-time application limit; enforced before every request. |
| `DeepSeek:FallbackToLocal` | `false` | Initial value; Hybrid only. |
| `DeepSeek:Pricing:*` | 0.006 / 0.003 cache hit, 0.30 / 0.15 cache miss, 1.20 / 0.60 output (USD per 1M, peak / off-peak); `AlwaysUsePeakPricing=true` | Verify on DeepSeek's pricing page; editable on the settings page. |

The administrator values (mode, model, thinking, output tokens, timeout, fallback, limit, prices) are stored in
`AiProviderSettings` after the first save; the configuration values above are only the initial defaults.
