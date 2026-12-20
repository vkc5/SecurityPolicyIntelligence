# AI provider architecture (Phase 4, Hybrid AI 2026-12-20)

> **Hybrid AI update (2026-12-20).** The owner obtained company approval to use an external AI service for answer
> generation for all document classifications. The application now has two administrator-selectable modes: **Local AI**
> (everything below, unchanged) and **Hybrid AI** (DeepSeek writes answers; embeddings, retrieval, authorization and
> validation stay local). See [Hybrid AI](#hybrid-ai-local-and-hybrid-modes-2026-12-20) at the end of this document.
> The approval does not change user authorization: DeepSeek only receives passages the requesting user may read now.

## Decision (Phase 4)

Fully local AI (owner decision, 2026-12-01; superseded for answer generation by the Hybrid AI decision of 2026-12-20): no API keys, no paid services, no external transmission, no automatic
fallback to an external provider. One local runtime, **Ollama 0.40.19** (Docker, loopback only, `OLLAMA_NO_CLOUD=1`),
serves both models on the GPU:

| Role | Model | Facts | Why |
| --- | --- | --- | --- |
| Embeddings | `bge-m3` (BAAI BGE-M3, 567M, F16, 1.2 GB) | 1,024 dimensions, 8,192-token input (XLM-RoBERTa SentencePiece tokenizer), 100+ languages incl. Arabic | Multilingual dense retrieval with a long input limit, so 800-token chunks plus context are never truncated; measured Hit@5 94 % alone on the evaluation set |
| Generation | `gemma4:e4b-it-qat` (6.1 GB QAT 4-bit) | 128K native context (16,384 configured), JSON-schema constrained output via Ollama `format` | Selected by measurement over qwen3.5:9b, gemma4:12b, qwen3:8b — see [evaluation](../development/phase-4-retrieval-evaluation.md#4-generation-model-selection) |

Ollama was preferred over an in-process ONNX runtime or Text Embeddings Inference: one runtime for both roles with GPU
scheduling (Blackwell/CUDA 13 support detected), no native GPU libraries inside the .NET processes, the same HTTP
contract on any machine (CPU-only fallback via the base compose file).

## Abstractions (Application layer, vendor-neutral)

```
IEmbeddingProvider      Model → EmbeddingModelInfo(Provider, Model, Dimensions, MaximumInputTokens, Space, IsTestProvider)
                        EmbedAsync(inputs, purpose) → vectors (+ provider-reported tokens)
IChatCompletionProvider Model → GenerationModelInfo ; CompleteAsync(system, messages, jsonSchema, maxOutput)
IAiHealthProbe          reachability + model installed (sends no content)
TokenBudget             model-aware limits (see below)
```

Implementations (Infrastructure): `OllamaEmbeddingProvider`, `OllamaChatProvider`, `OllamaHealthProbe` over a typed
`OllamaClient`; deterministic `TestEmbeddingProvider` / `TestChatProvider` / `TestHealthProbe` for automated tests.
Adding Claude, OpenAI or Azure later = one class implementing the interface + a provider name in `AiOptionsValidator`;
retrieval, validation, citations and conversations do not change. A hosted provider must read its key from User
Secrets or environment variables (never appsettings) and would need an explicit owner decision because document text
would leave the machine.

## Safety properties of the transport

- Endpoint must be loopback unless `Ai:Ollama:AllowNonLoopbackEndpoint=true` (startup validation).
- `SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false }`: system proxies and redirects cannot divert prompts.
- Model names ending in `cloud` are rejected; `OLLAMA_NO_CLOUD=1` in the container.
- Bounded retries (`Ai:Ollama:MaximumRetries`, default 3) with exponential back-off and 25 % jitter for 429, 5xx,
  timeouts and connection failures; everything else fails fast. Errors become `AiProviderException(kind, safe message)` —
  response bodies, prompts and endpoints are never logged or returned.
- Embeddings: `truncate=false` and `num_ctx = MaximumInputTokens` (Ollama otherwise loads BGE-M3 with 4,096 tokens);
  count and dimensions of every response are validated; vectors are L2-normalized.
- Generation: the prompt is estimated before sending; after the call, `prompt_eval_count + num_predict > num_ctx` is
  treated as overflow and the answer discarded (Ollama would silently drop the start of the prompt, i.e. the rules).

## Model-aware token handling

- Embedding inputs: the bound *NFKC length + 2* is a strict upper bound for SentencePiece (each token covers ≥ 1
  normalized character; unknown characters become one token). An input above the model limit fails the job with
  `InputTooLong` — never truncated. Provider-reported token counts are stored per job (and per vector for single-input batches).
- Generation prompts: Phase 3 estimate × 1.3 for planning, verified afterwards from the provider-reported count.
- Phase 3's estimated token display is unchanged.

## Test providers

Selectable only with `Ai:AllowTestProviders=true` (validation fails otherwise); their vectors live in their own space
(`test/...`); answers produced with them carry `FromTestProvider` and the UI labels them "Test provider". They exist so
automated tests need no model, network or GPU.

## VRAM budget (RTX 5070, 12 GiB)

Desktop ≈ 2–3 GiB, BGE-M3 ≈ 0.7 GiB loaded, gemma4:e4b ≈ 4–5 GiB with a q8_0 KV cache for 16K tokens (flash attention).
Measured peak for the whole GPU during the final evaluation: 7.9 GiB. `OLLAMA_MAX_LOADED_MODELS=2` keeps both resident;
`OLLAMA_NUM_PARALLEL=1` and `Ai:Assistant:MaximumConcurrentGenerations=1` serialize generation on one GPU.

## Hybrid AI: Local and Hybrid modes (2026-12-20)

### Modes

| Mode | Answer generation | Embeddings / index | External requests |
| --- | --- | --- | --- |
| **Local AI** (default) | Ollama `gemma4:e4b-it-qat` | Ollama `bge-m3`, pgvector | **None.** No fallback to any external provider, ever. |
| **Hybrid AI** | DeepSeek `deepseek-flash` (`https://api.deepseek.com`, Bearer key) | Ollama `bge-m3`, pgvector (unchanged) | Chat completions with the question, visible conversation context and authorized passages only |

Administrators switch modes at runtime (Administration → AI provider settings). No restart, no re-indexing, no change
to stored embeddings or the embedding space; there is one embedding index.

### Architecture

```mermaid
flowchart LR
    subgraph Local["Organization servers (always local)"]
        U[Employee question] --> AS[AssistantService]
        AS --> RS[RetrievalScopeResolver<br/>+ DocumentAccessPolicy]
        RS --> HR[Hybrid retrieval<br/>pgvector + full text]
        HR --> EMB[Ollama bge-m3<br/>embeddings]
        AS --> GR[IGenerationRouter]
        GR -->|captures one GenerationProfile| GS[IGenerationSession]
        GS -->|Local profile| OL[OllamaChatProvider<br/>gemma4]
        GS -->|Hybrid profile| LED[IAiUsageLedger<br/>reserve max cost<br/>advisory lock]
        LED --> DS[DeepSeekChatProvider]
        GS -.->|optional admin fallback<br/>Hybrid only| OL
        AS --> AV[AnswerValidator<br/>+ AnswerRenderer]
        SET[(AiProviderSettings<br/>non-secret)] --> GR
    end
    DS -->|HTTPS, Bearer key from<br/>User Secrets / env var| API[(api.deepseek.com)]
```

### Components

| Component | Layer | Responsibility |
| --- | --- | --- |
| `AiProviderSettings` (table, singleton row) | Domain | Mode, DeepSeek model, thinking, max output tokens, timeout, fallback, spending limit, prices, version (optimistic concurrency), last change and last successful checks. **No key.** |
| `IAiRuntimeSettings` | Application | Reads the row (or configuration defaults before the first save) and builds the local and external `GenerationProfile`s. No cache: every instance sees a change at once. |
| `GenerationProfile` | Application | Provider, model, context, output limit, timeout, thinking, fallback — captured **once per logical operation** (an answer with its query understanding and correction, a change summary, a whole evaluation run). |
| `IGenerationRouter` / `IGenerationSession` | Application | Begins a session with the captured profile; the session implements `IChatCompletionProvider`, so the RAG pipeline is unchanged. Local profiles go straight to Ollama. External profiles: reserve → call → record, bounded retries for transient failures only, one retry for blank JSON-mode content, sticky optional fallback. |
| `IGenerationProvider` | Application interface | `OllamaChatProvider`, `DeepSeekChatProvider`, `TestChatProvider` (tests). Each refuses a profile for another provider. |
| `IAiUsageLedger` (`AiUsageLedger`) | Infrastructure | Own `DbContext`; `pg_advisory_xact_lock` serializes reservations across requests and API instances; in-flight reservations count at their maximum; completion always recorded (even after cancellation). |
| `DeepSeekClient` / `DeepSeekChatProvider` / `DeepSeekConnectionProbe` | Infrastructure | Typed `HttpClient` (no redirects, headers redacted from logs, no client timeout; per-call timeout). Request body built by `BuildRequest`; error mapping by status code; free probe via `GET /models` and `GET /user/balance`. |
| `IAiProviderSettingsService` | Application | Administrator-only get/update/test/usage; Hybrid activation requires a configured key **and** a successful probe, otherwise the previous configuration is kept; every change audited with old and new non-secret values. |
| `AiProviderController` | Api | `GET/PUT api/v1/ai/provider/settings`, `POST api/v1/ai/provider/test`, `GET api/v1/ai/provider/usage` (Administrator policy). |
| Admin → AI provider settings, External AI usage | Web | Settings form, connection tests, budget, usage dashboard; the key is shown only as Configured / Not configured. |

No provider conditional exists in controllers or views: they only see labels (`GeneratedBy`, `ActiveLabel`) and flags
(`ExternalProcessing`).

### DeepSeek request specifics (verified against DeepSeek's documentation, 2026-12-20)

- `POST /chat/completions`, `stream: false`, `max_tokens`, explicit `thinking: {"type": "enabled"|"disabled"}`
  (DeepSeek enables thinking by default, so it is always sent), `temperature` only without thinking (no effect with it).
- DeepSeek has no JSON-schema mode: structured steps send `response_format: {"type": "json_object"}` and append the
  schema to the system prompt (`DeepSeekChatProvider.SchemaInstruction`, which also satisfies DeepSeek's requirement that
  the prompt contains the word "json"). The output is still validated by the unchanged `AnswerValidator`.
- `reasoning_content` is never mapped: chain-of-thought is not returned, stored, logged or shown — only its token count.
- `max_tokens`: without thinking the step's own limit capped by the administrator limit (as in Local mode); with thinking
  the administrator limit (reasoning shares `max_tokens`; at least 2,048).
- `finish_reason`: `length` → truncated (existing handling); `content_filter` → rejected; `insufficient_system_resource`
  / `aborted` → unavailable. Blank content → one bounded retry.
- Keep-alive blank lines before the JSON body are tolerated.

### Error handling

| Condition | Kind | Retried | Fallback (if enabled) |
| --- | --- | --- | --- |
| 401 / 403 | Unauthorized | no | yes |
| 402 | InsufficientBalance | no | yes |
| 429 | RateLimited | yes (bounded, back-off + jitter) | yes |
| 500 / 503 / connection failure | Unavailable | yes | yes |
| 504 / client timeout | Timeout (may have been billed) | yes | yes |
| 400 context length | InputTooLong | no | no |
| 400 / 422 / 404 | Rejected | no | no |
| Spending limit reached | BudgetExhausted (nothing sent) | no | yes |
| Key missing | NotConfigured (nothing sent) | no | yes |

Retries: `Ai:DeepSeek:MaximumRetries` (default 1). Fallback is off by default, administrator-controlled, Hybrid only, sticky
for the rest of the operation, and the answer is labelled "… (local fallback)" with the provider that actually wrote it.
Evaluation runs never fall back (their results would mix models) and stop, keeping partial results, on
BudgetExhausted or InsufficientBalance.

### Usage and cost

Every billable attempt is one `AiUsageRecords` row: time, provider, model, operation, thinking, attempt, status,
reserved and estimated cost, input / output / cache-hit / cache-miss / reasoning tokens, whether usage was reported,
peak pricing, duration, failure kind, evaluation run. **No prompt, answer, question, document text or user.**

- Reservation = maximum cost (every input token a cache miss, the full output limit, peak prices), checked against the
  all-time spending limit (default 5 USD) under the advisory lock, including other in-flight reservations.
- Estimated cost = reported tokens × configured prices (cache hits and misses separately; reasoning tokens are part of
  completion tokens and are only added if a provider reports more reasoning than completion tokens). `AlwaysUsePeakPricing`
  (default on) budgets at peak prices; otherwise the published UTC schedule is used (holidays can only be cheaper).
- Failed attempts cost 0 unless the request may have reached the model (timeouts, broken responses, cancellation), in
  which case the reservation stays counted.
- The dashboard shows the application's estimate; DeepSeek's billing and balance (connection test) are authoritative.
