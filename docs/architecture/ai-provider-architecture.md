# AI provider architecture (Phase 4)

## Decision

Fully local AI (owner decision, 2026-12-01): no API keys, no paid services, no external transmission, no automatic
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
