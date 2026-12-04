# Phase 4 progress log

Newest entries at the bottom. Each milestone records objective, decisions, files, database changes, tests (actual
results), limitations and next steps. Plan: [phase-4-plan.md](phase-4-plan.md). Resume point:
[phase-4-handover.md](phase-4-handover.md).

## 4.0 Baseline, plan and local AI runtime — done (2026-12-01)

- **Objective:** verify the starting point; agree providers; prepare a local GPU AI runtime.
- **Baseline:** see the plan (322/322 tests, 0 warnings, pgvector absent from the live container).
- **Decisions:** fully local AI (owner); Ollama hosts both BGE-M3 and the generation model (one GPU runtime with model
  scheduling and Blackwell/CUDA 13 support; no native ONNX/TEI dependency inside the .NET processes). Ollama is an
  opt-in Compose profile `ai`, bound to 127.0.0.1, image pinned to `ollama/ollama:0.40.19`, `OLLAMA_NO_CLOUD=1`
  (cloud-routed models disabled), q8_0 KV cache and flash attention to save VRAM, at most 2 loaded models
  (embedding + generation), 1 parallel request (one GPU).
- **Files:** `docker-compose.yml` (ollama service + volume), `docker-compose.gpu.yml` (new, NVIDIA reservation),
  `docs/development/phase-4-plan.md`, this file.
- **Verified:** `docker compose -f docker-compose.yml -f docker-compose.gpu.yml --profile ai up -d --no-deps ollama`
  → Ollama 0.40.19 reports `library=CUDA compute=12.0 RTX 5070 total=11.9 GiB available=10.8 GiB`; the postgres
  container was not touched.
- **Candidate models pulled:** `bge-m3`, `qwen3.5:9b-q4_K_M`, `gemma4:12b-it-qat`, `gemma4:e4b-it-qat`, `qwen3:8b`
  (library checked 2026-12-01: 27B+ tags do not fit 12 GiB next to BGE-M3).

## 4.1–4.4 AI options, providers, schema, indexing, hybrid retrieval — implemented (2026-12-01)

- **Code (new):** Domain `Ai/Indexing.cs` (EmbeddingJob, ChunkEmbedding), `Ai/Conversations.cs`; Contracts `Ai/AiContracts.cs`;
  Application `Ai/` (AiOptions + validator, provider abstractions, TokenBudget, AiStatusService), `Indexing/`
  (EmbeddingIndexer, IndexingService), `Retrieval/` (QueryAnalyzer, Ranking, RetrievalService), `Assistant/` (AnswerPrompt,
  AnswerValidator, AssistantService); Infrastructure `Ai/` (OllamaProviders, TestProviders, PostgresSearchIndex,
  EmbeddingQueue + workers), `Persistence/Configurations/AiConfigurations.cs`; Api `Controllers/AiControllers.cs`.
- **Targeted Phase 3 change:** `DocumentProcessor.PublishAsync` adds the embedding job in the publication transaction
  (configurable `Ai:Indexing:AutoIndexPublishedResults`). No chunking/extraction change; pipeline stays `spi-pipeline-2.1`.
- **Migration `Phase4AiRetrieval` (additive):** extensions `vector`, `pg_trgm`; tables EmbeddingJobs, ChunkEmbeddings,
  Conversations, ConversationMessages, MessageCitations; partial HNSW index for `ollama/bge-m3/1024`; stored generated
  `DocumentChunks.SearchVector` (english+arabic tsvector, GIN); trigram GIN on chunk text. Tested on a restored copy of the
  live database (2.3 s, all counts preserved). **Not yet applied to the live database.**
- **Live DB:** backup `%LOCALAPPDATA%\SecurityPolicyIntelligence\backups\securitypolicy_app_db-pre-phase4-20261201T154339Z.dump`
  (SHA-256 EBB58C45…6CE2, restore verified, counts identical); container switched to `pgvector/pgvector:pg17-trixie`
  on the same volume (counts identical, PostgreSQL 17.12, `vector 0.8.7` available).
- **Tests infrastructure:** disposable test containers use `pgvector/pgvector:pg17-trixie`; EF uses the host's
  NpgsqlDataSource (disposed with the host); `ManyServiceProvidersCreatedWarning` logged instead of thrown (tests start
  many hosts). Existing suite after the change: 215 unit + 107 integration passed, 0 failed, 0 skipped.
- **Findings fixed with evidence:** (1) English stop words passed to the Arabic text-search configuration matched 1,118/1,276
  chunks → per-script tsquery (FTS p50 439 → 99 ms); (2) per-row `to_tsvector` in ranking → stored generated column
  (FTS p50 11 ms); (3) RRF buried an enhancement's definition under table mentions (AC-2(13)) → up to 3 definitive
  identifier matches pinned first.

## 4.5 Retrieval evaluation — measured (2026-12-01)

Tool `tests/SecurityPolicy.Evaluation` (setup/dump/retrieval/rag), 112 labelled questions (`Data/questions.json`, 20
categories, tuning/held-out split), 12 fictional documents (13 versions) + NIST SP 800-53 Rev. 5 + CSF 2.0 (1,276 chunks).
Held-out answerable (n = 68), hybrid: Hit@1 75.0 %, Hit@5 97.1 %, Hit@10 98.5 %, MRR 0.850, evidence recall 97.1 %,
identifier questions 16/16 at rank 1, unauthorized 0, superseded 0, p50 29 ms / p95 41 ms. Weights 1/1/1.5 kept (sweep on
the tuning split only; lower lexical weight raised MRR but lowered evidence recall). Details: phase-4-retrieval-evaluation.md (to write).

## 4.6 RAG — in progress

Smoke test (qwen3.5:9b) 3/3 passed. Four-model comparison running: qwen3.5:9b-q4_K_M, gemma4:12b-it-qat, qwen3:8b,
gemma4:e4b-it-qat over all 112 questions. Next: unit/integration tests, MVC UI, docs, live migration, final verification.

## 4.6–4.12 RAG, security, conversations, UI, tests, documentation — done (2026-12-01)

- **RAG:** prompt v2 (status semantics, organization-defined values, framework questions), validator fixes ("(S1)" read
  as a value; enhancements defined as "(n) …" in their control). Model comparison (prompt v2, 112 questions):
  qwen3.5:9b 91.1 %, gemma4:12b 92.0 %, qwen3:8b 83.9 %, gemma4:e4b 92.0 % with 0 forbidden content, perfect
  injection/restricted/archived results, p50 1.2 s, lowest VRAM → **gemma4:e4b-it-qat selected**. Final run 105/112
  (93.8 %). Evaluation bug found and fixed: per-user conversation limit (200) reached by the evaluation user.
- **Filtered ANN:** synthetic 100k-vector test — without iterative scan 10 % selectivity returned 4/40 results; design
  keeps exact search up to 50,000 authorized vectors (see evaluation § 5).
- **UI:** `Views/Assistant` (Index, Source), `Areas/Admin/Views/Ai` (Index, Diagnostics), nav links, CSS, JS (example
  chips, Ctrl+Enter, copy), icons; `Api:AssistantTimeoutSeconds`.
- **Tests:** unit 291 (215 + 76), integration 126 (107 + 19), 0 failed, 0 skipped; format clean; no vulnerable packages.
- **Script:** `scripts/Initialize-LocalAi.ps1` (run and verified).
- **Live DB:** fresh backup `securitypolicy_app_db-pre-phase4-migration-20261201T194600Z.dump` (SHA-256 4BF081A8…0819),
  final migration verified on a fresh restore (2.5 s, counts unchanged). Applying it to the live database was blocked
  for the agent by the auto-mode classifier → **owner step** (phase-4-handover.md). Temporary restore container removed.
- **Docs:** ai-provider-architecture, embedding-indexing, hybrid-retrieval, rag-pipeline, ai-security, ai-configuration,
  phase-4-retrieval-evaluation, phase-4-verification, phase-4-handover; README, CLAUDE.md, schema.md, project-handover updated.
- **Next:** owner applies the migration, indexes existing documents, performs the manual acceptance list; then browser
  review of the new pages.
