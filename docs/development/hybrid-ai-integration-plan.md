# Hybrid AI provider integration — plan (2026-12-20)

## Goal

Add an administrator-selectable **Hybrid AI** mode in which DeepSeek (`deepseek-flash`) generates answers while
embeddings (`bge-m3`), pgvector, retrieval, authorization, validation and citations stay local, alongside the unchanged
**Local AI** mode (Ollama `gemma4:e4b-it-qat`). Owner decision: company approval for external processing of all
document classifications; authorization is unchanged.

## Constraints (from the owner's specification and CLAUDE.md)

- Local mode: zero external requests for user and automatic work, and no automatic external fallback. Explicit administrator
  actions (DeepSeek connection test, a DeepSeek evaluation run) are the only exceptions.
- Runtime switch without restart or re-indexing; no cloud embeddings, no second index, no embedding changes.
- One captured provider configuration per logical operation and per evaluation run.
- Non-secret settings in PostgreSQL; the key only in User Secrets / environment variables; never in the database,
  logs, browser, responses or exceptions.
- Usage tracking without prompt content; persistent, concurrency-safe spending limit (initially 5 USD) enforced before
  dispatch, counting in-flight reservations; conservative peak pricing; no double-counted reasoning tokens.
- Bounded retries (never for authentication, balance or permanent errors); optional administrator fallback DeepSeek →
  Ollama recording the actual provider.
- Additive migration, rehearsed on a disposable restored copy; not applied to the development database without approval.
- Tests with mocked HTTP only; no paid request without the owner's explicit approval.

## Design

1. **Domain:** `AiProviderSettings` (singleton, versioned), `AiUsageRecord`, `AiOperatingMode`, `AiOperation`;
   `ConversationMessage.GenerationProvider/GenerationFallback`; `EvaluationRun.GenerationProvider/RequestedGeneration/EstimatedMaximumCostUsd`.
2. **Application:** `GenerationProfile`, `IAiRuntimeSettings`, `IGenerationRouter` → `IGenerationSession`
   (implements `IChatCompletionProvider`, so the RAG pipeline keeps its contract), `IGenerationProvider`,
   `IAiUsageLedger`, `ProviderPricing`, `GenerationLimits`, `IAiProviderSettingsService`, evaluation cost estimate.
3. **Infrastructure:** `DeepSeekClient` (typed HttpClient), `DeepSeekChatProvider`, `DeepSeekConnectionProbe`,
   `AiUsageLedger` (advisory lock), Ollama/Test providers adapted to `IGenerationProvider`, EF configuration + migration.
4. **API:** `api/v1/ai/provider/{settings,test,usage}`, evaluation estimate endpoint, per-run provider fields.
5. **Web:** Administration → AI provider settings and External AI usage; evaluation start page with provider choice,
   estimate and confirmation; assistant provider label and Hybrid notice.
6. **Tests:** unit (pricing, limits, labels, validation, request building, response/usage parsing, error mapping,
   session retries/budget/fallback/cancellation) and integration with a recording fake DeepSeek handler (mode switching,
   administrator-only access, key never exposed, Local mode makes no requests, unauthorized passages never sent, budget,
   concurrent reservations, fallback, connection tests, evaluation profile consistency, audit) plus a Web test.
7. **Docs:** architecture (with diagram), configuration, security, handover, manual acceptance tests.

## Out of scope (owner exclusions)

Cloud embeddings, re-indexing, replacing BGE-M3 / PostgreSQL / pgvector / Ollama / Gemma, Arabic optimization, ClamAV,
deferred Phase 5 features, .NET upgrade, unrelated providers or pages, buying credit, paid evaluations, database
resets, Git operations, thesis changes.
