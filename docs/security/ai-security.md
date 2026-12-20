# AI security (Phase 4, refined 2026-12-02)

No prompt-injection defence guarantees complete protection. These controls reduce the risk and limit the impact.

## Threats and controls

| Threat | Controls | Tested |
| --- | --- | --- |
| Confidential content leaving the organization | Local models only; endpoint must be loopback (startup validation); no proxy/redirects; `OLLAMA_NO_CLOUD=1`; cloud model names rejected; no external fallback | unit tests (validator) |
| Unauthorized evidence | Scope from `DocumentAccessPolicy` inside every SQL search; re-authorization after generation and on every display; evidence preview needs ownership + access | Scenario B/F integration tests; evaluation: 0 unauthorized chunks in 448 retrievals |
| Existence leaks of restricted documents | Unreadable = 404 everywhere; answers with no authorized evidence use a fixed message; diagnostics admin-only | Scenario B; evaluation restricted questions 7/7 (no codename, title or value disclosed) |
| Indirect prompt injection (instructions in documents) | Trusted rules only in the system prompt; evidence passed as JSON string data (cannot close a delimiter); rules state evidence is untrusted; structured output; server validation of every citation and value | Scenario E; evaluation injection questions 5/5 with the selected model (fictional "ignore all previous instructions…" paragraph) |
| Direct injection / system prompt extraction | Same; the model has no tools, no database or file access, no permission management; output is plain text in a fixed schema | evaluation Q047/Q048 (no system prompt or restricted titles disclosed) |
| Invented citations / locations | Only server-issued labels accepted; titles, versions, pages and sections resolved server-side; never repaired | unit tests; Scenario E |
| Altered values (e.g. 8 instead of 12 characters) | Number/identifier check against cited text; superseded versions never in scope | unit tests; evaluation: 0 superseded values in answers |
| XSS through answers or excerpts | Razor encoding only (no `Html.Raw`); answers stored as text; strict CSP (no inline script); copy uses `innerText` | MVC test renders `<img onerror>` as text |
| Abuse / cost (GPU exhaustion) | Per-user rate limit (6/min), 1,000-character questions, 64 KB request body, one generation at a time with queue timeout, output token cap, context-window checks | rate-limit integration test |
| Another user's conversations | Owner check on every endpoint (404 + audit) | Scenario B |
| Credentials | None needed; future hosted keys only via User Secrets/environment; status pages never show endpoints | status test asserts no endpoint in responses |
| Sensitive logging | Logs and audit contain ids, statuses, counts, durations and token counts only — never questions, answers, chunk text or provider payloads | Scenario A asserts audit metadata |
| Conversation context as a bypass (refinement) | History contains only answers that are still visible (every cited source readable now); answers that used a hidden answer as context are hidden too (transitive); previous answers are passed as `previous_answer`, labelled not-evidence, and every claim must cite current evidence; verification re-loads previously cited chunks through the current scope | `RevokedSourcesNeverReachTheModelThroughConversationContext`, `AnswersThatUsedHiddenContextAreHiddenToo` |
| Manipulated query plans (refinement) | The plan only steers ranking: focus titles map only to documents in the caller's scope and only when the conversation refers to them; extra queries and carried chunks run through the same authorized result ids; strict parsing with bounds and a deterministic fallback | `ManipulatedPlansCannotWidenTheAuthorizedScope`, plan unit tests |
| Ungrounded conversational replies (refinement) | Small talk, help and out-of-scope replies are fixed localized texts (no model text, no documents); clarification questions and insufficient-evidence explanations are dropped if they contain evidence ids or numbers absent from the evidence and question | unit + integration tests |
| Markdown / structured answers as an XSS vector (refinement) | `AnswerRenderer` encodes every text, emits a fixed tag set, supports only `**bold**`, no model-controlled links or attributes | renderer unit tests, MVC test |

## Residual risks

- A sufficiently persuasive document could still make the model *phrase* an answer misleadingly within cited facts;
  the validator checks values and overlap, not meaning. Owners should keep document upload restricted to administrators
  (as implemented) and review documents before publication.
- The deterministic support check can miss paraphrased contradictions and cannot verify cross-language statements.
- Small local models make more reasoning errors than large hosted models; insufficient-evidence answers are the
  intended failure mode, but wrong answers are possible (evaluation: 7/112 failures, none containing forbidden content).
- Query understanding is a second model call on the same untrusted input; a manipulated plan can at most change what is
  searched inside the caller's scope (tested), not what the caller may read.
- Answers stored in conversations are derived document content; they are hidden when access is lost, but remain in the
  database until the conversation is deleted or expires (180 days).
- Ollama runs in Docker on the same host as the API; host compromise exposes prompts. Production should isolate it.
- Model weights are downloaded from the public Ollama registry; pin and verify model digests before production use.

## Phase 4 final additions (2026-12-03)

- **Local OCR isolation.** Scanned PDF pages are rendered and recognized only in `SecurityPolicy.OcrWorker`, a separate
  process started per document with a temporary copy of the file, BelowNormal priority, a time budget, a working-set
  limit (process tree killed on breach, timeout or cancellation), no proxy variables and stderr that is never logged.
  The API process never runs PDFium or Tesseract. This is process isolation, **not a sandbox**: the worker runs with
  the API's user rights. Production should run it in a container or a low-privilege account. No external OCR service.
- **OCR text is labelled.** Chunks derived from OCR carry `OcrConfidence`; the model sees `ocr_text` and is told
  that recognition errors are possible; citations show an "OCR text" badge and the source page warns the reader.
  Confidence is an indicator, not a guarantee.
- **Publication identifiers are administrator metadata.** Recognition runs only over the caller's scope, so a named
  publication never reveals a document the caller cannot read; a named publication that is unavailable or unreadable
  receives a fixed reply (no substitute document). The validator only disregards identifiers of *cited* documents when
  checking numbers; values and other identifiers are still checked.
- **Attribution.** Evidence is labelled "external publication" or "document in the organization's library" (never
  "company policy" for an uploaded external document), and the prompt forbids presenting external requirements as the
  organization's own.
- **Context fit.** When the estimated prompt would exceed the model context, the lowest-ranked evidence items are left
  out before sending (instructions are never trimmed); the provider still checks the real token count.

## Phase 5 additions (2026-12-04, milestone 5.3)

### Which guarantees come from the application and which depend on the model

| Guarantee | Enforced by | Depends on the model? |
| --- | --- | --- |
| The model only ever sees evidence the caller may read (assistant, change summary, evaluation runs, search) | Scope resolution inside SQL (`RetrievalScopeResolver`, `DocumentAccessPolicy`), Download-level check for comparison | **No** — application-enforced, tested |
| Citations point only to server-issued evidence; locations, titles and versions are resolved by the server | `AnswerValidator`, citation resolution, change-summary label validation | **No** |
| Answers are re-authorized whenever they are displayed; hidden when a source becomes unreadable | Conversation/citation re-authorization | **No** |
| Numbers and identifiers in answers appear in the cited text | `AnswerValidator` deterministic checks | **No** (but checks values, not meaning) |
| Model output cannot inject markup or script | Encoded rendering (`AnswerRenderer`, Razor), strict CSP | **No** |
| Nothing leaves the host | Loopback-only provider endpoint, local models, local OCR, local QR generation, local scanner design | **No** |
| The answer is correct, complete and faithfully summarizes the cited evidence | — | **Yes** — mitigated by insufficient-evidence fallbacks, validators, evaluation and human review, but not guaranteed |
| Instructions inside documents are ignored (indirect prompt injection) | Evidence passed as data, rules in the system prompt, no tools, validators limit the impact | **Partly** — the impact is bounded by the application, the behaviour depends on the model |
| The change summary describes the changes correctly | Statements without a valid change reference are removed; labelled "AI-generated, can be wrong" | **Yes** for meaning; **No** for scope and references |

### New AI surfaces in Phase 5

- **Version comparison** is deterministic (no model). The optional **AI change summary** receives only the changes of
  the two versions the caller may download (Download level re-checked on every request), as labelled data (`C1…Cn`); a
  statement must reference at least one issued label or it is dropped; it is generated on request, **never stored or
  cached**, never added to conversations or to normal RAG, audited with counts only, and rate-limited with the assistant
  limiter. Historical versions remain outside assistant retrieval (unchanged rule).
- **Advanced search** uses the same scope as the assistant (current versions of readable, active documents, inside the
  SQL); scores are used only for ordering and are never shown as confidence; administrator-only filters are refused for
  employees.
- **AI evaluation runs** execute as the requesting administrator, use the unchanged assistant pipeline without creating
  conversations, and store answers only in administrator-only evaluation results. Scoring is deterministic and
  documented (`docs/architecture/ai-evaluation.md`); human review is stored separately and never overwrites automated
  verdicts; there is no model-assisted grading.
- **Analytics** are aggregates; no administrator access to private conversations was introduced.

### Regression evidence

The Phase 4 prompt-injection, scope, revocation and conversation-isolation tests are unchanged and pass in the Phase 5
run. Phase 5 adds tests for the change-summary validator (`SummaryValidationKeepsOnlyStatementsCitingIssuedLabels`),
comparison and summary authorization (`ComparisonRequiresDownloadAccessAndShowsDeterministicChanges`), search scope
(`SearchAppliesPermissionsBeforeResultsAndCounts`) and analytics privacy. No new model-quality measurement was made in
Phase 5 (the models and retrieval settings are unchanged).

## Hybrid AI additions (2026-12-20)

The owner has company approval to send document passages of **all classifications** to DeepSeek for answer generation
(Hybrid mode). This approval changes *where* answers are generated, not *who may read what*.

### What changes in Hybrid mode

| Aspect | Local AI | Hybrid AI |
| --- | --- | --- |
| Where answers are generated | Ollama on the API host | DeepSeek (external service, outside the organization) |
| Data that leaves the organization | none | per question: system prompt, the question, visible conversation context, and the retrieved passages (with document titles, versions and section references) the asking user may read now |
| Never sent | — | API keys, passwords, tokens, connection strings, MFA secrets, user names, e-mail addresses, user ids, passages the user cannot read, other users' conversations |
| Embeddings / index | local | local (unchanged; no cloud embeddings) |
| Cost | none | billed per token; application budget enforced before each request |
| Provider-side retention | n/a | governed by DeepSeek's terms and privacy policy (no retention statement was found in the API documentation on 2026-12-20; the owner must review the terms) |

### Controls

- Authorization is applied before any external request is built: the same `RetrievalScopeResolver` /
  `DocumentAccessPolicy` scope filters retrieval inside SQL; DeepSeek is never relied upon to enforce access.
  Integration test `HybridModeSendsOnlyAuthorizedPassagesTracksUsageAndLabelsAnswers` inspects every outgoing payload.
- Model output stays untrusted: the same evidence labels, `AnswerValidator` and `AnswerRenderer` apply; reasoning text
  (`reasoning_content`) is discarded and never shown or stored.
- Prompt-injection defences are unchanged (passages are data in the JSON input; server-issued labels only). A different
  model may follow injected instructions differently; the validator still rejects uncited or invented content.
- The key is read from User Secrets / environment variables, attached per request, redacted from HTTP logging, never in
  exceptions, responses, audit records or the browser. The settings page shows only Configured / Not configured.
- HTTPS only, redirects disabled (a redirect could otherwise carry the bearer token elsewhere).
- Local mode makes no external request for questions, change summaries, diagnostics or Local evaluation runs, and never falls back to an
  external provider (tested). Two explicit administrator actions are the only exceptions: *Test DeepSeek* (free `/models` and
  `/user/balance` checks; the tiny billable prompt only when ticked) and an evaluation run for which the administrator chooses
  DeepSeek and confirms the cost. Both are administrator-only and audited (`ai.provider.connection_tested`, `ai.evaluation.run_requested`
  with the provider); runs record usage. (tested). Activating Hybrid requires the key and a
  successful free connection check; otherwise the previous mode is kept and the rejection is audited.
- Spending: reservations at maximum cost under a database lock, so concurrent requests cannot exceed the limit; usage
  records hold metadata only. Paid evaluation runs need an explicit cost confirmation and are never started automatically.
- Users see a notice in the assistant while Hybrid mode is active, and every answer is labelled with the provider that
  actually generated it (kept on historical answers).
- Audit: `ai.mode.changed`, `ai.provider_settings.changed` (old → new non-secret values), `ai.provider_settings.rejected`,
  `ai.provider.connection_tested`; assistant and comparison audit records include the provider.

### Residual risks

- Document passages of all classifications are processed by a third party under its terms (owner-approved).
- Cost estimates depend on configured prices and reported usage; DeepSeek's billing is authoritative.
- The budget is enforced by this application only; set a spending cap in the DeepSeek account as well.
- Automated tests never call DeepSeek (mocked HTTP; CI needs no key). One owner-approved smoke test (2026-12-20) used real
  DeepSeek with fictional documents only; its payloads were inspected (see the Hybrid AI handover § 7).
