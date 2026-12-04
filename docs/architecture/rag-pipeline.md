# RAG pipeline, citations and conversations (Phase 4, refined 2026-12-02)

Implementation: `Application/Assistant/` (`AssistantService`, `QueryUnderstanding` (`QueryPlanner`), `AnswerPrompt`,
`AnswerValidator`, `ConversationalReplies`), API `AssistantController`, MVC `AssistantController` + `Views/Assistant` +
`Views/AnswerRenderer.cs`. Refinement report: [../development/phase-4-refinement-report.md](../development/phase-4-refinement-report.md).

## Flow of one message

1. MVC posts the message (antiforgery) → API `POST /api/v1/assistant/conversations/{id}/messages` (session token,
   per-user rate limit `Ai:Assistant:RequestsPerMinutePerUser`, 64 KB body limit).
2. Ownership check (another user's conversation = 404, audited); message validated (≤ 1,000 characters).
3. **Conversation context** (`HistoryTurns` = 3): the last question/answer pairs whose answers are still *visible* to the
   caller — every source they cited is readable now **and** no earlier answer they used as context is hidden. Hidden
   answers never reach the model again. The user's message is stored exactly as written.
4. One GPU slot (`GenerationGate`) is taken for steps 5–8, so a request never queues twice.
5. **Query understanding** (one local-model call, JSON schema, ~0.8–1.4 s): intent (`question`, `follow_up`,
   `ambiguous`, `small_talk`, `assistant_help`, `out_of_scope`), follow-up task (`verify`, `elaborate`, `summarize`,
   `translate`), a self-contained question, up to three search queries (an English one for non-English messages),
   answer language, named documents, metadata and breadth flags. The plan is untrusted: parsed strictly, bounded,
   titles mapped only onto documents in the caller's scope **and** only when the user's words or the conversation refer
   to them (`DocumentReferences.IsGrounded`); misclassifications that would drop a real question are corrected (an
   identifier or title means "question"; long messages are never small talk). Model failure → deterministic fallback
   (the Phase 4 follow-up heuristic). Provider outage → "unavailable".
6. Branch: small talk / help / out of scope → fixed localized reply (`Conversational` status, no retrieval, no model
   text, no citations). Ambiguous → the clarification question (`ClarificationNeeded`; dropped if it introduces a value).
7. Retrieval with the plan (`RetrievalRequest`: standalone question, extra queries, focus documents, metadata flag,
   breadth flag, and — for verify/elaborate/summarize/translate follow-ups — the chunks the previous answer cited,
   reloaded only if still in scope). See [hybrid-retrieval.md](hybrid-retrieval.md). No evidence → insufficient
   evidence without calling the model.
8. Generation (prompt v3): trusted rules in the system prompt; JSON data with `user_message`, rewritten `question`,
   `task`, `answer_language`, `previous_answer` (for follow-ups, labelled *not evidence*), `available_documents`
   (titles in the caller's scope, for overviews only) and evidence items (id, title, `source_type` organization
   document / external framework, identifier, version, section, location, `matched_identifier`,
   `cited_in_previous_answer`, exact text). Output schema: `status`, `parts[{type, text, citations[]}]` with types
   paragraph / heading / bullet / numbered / table, `message` (clarification or a short insufficient-evidence
   explanation), `missing_information`.
9. Validation (below); one bounded correction round; still invalid → fixed "couldn't produce a verifiable answer".
10. Re-authorization (scope resolved again); citations to sources that became unreadable are removed.
11. Persist question, answer (plain-text rendering + `{ parts, context }` JSON + metrics) and `MessageCitations`
    (locations and hashes only); audit `ai.assistant.answered` with metadata only (status, intent class, citation
    count, model, retrieval/understanding/generation milliseconds, token counts) — never the message or answer.

## Statuses

`Answered`, `InsufficientEvidence`, `ClarificationNeeded`, `Conflict` (different documents disagree; both cited; no
precedence invented), `Conversational` (fixed reply, no documents used), `Unavailable` (AI runtime down, busy or context
overflow — safe message), `Rejected` (reserved). Statuses are stored as strings; adding `Conversational` needed no
migration.

## Validation (`AnswerValidator`) — structural vs semantic

Structural (must all pass): valid JSON object; known status; ≤ 24 parts, ≤ 1,500 characters each; part types from the
fixed set (unknown → paragraph); list markers and `#` stripped; every citation id is one of the evidence labels given
to the model; statements with values, obligations or deadlines must cite; headings need no citation but may not carry
values absent from the evidence; answers/conflicts need ≥ 1 citation; clarification needs a question; inline labels are
stripped. `message` is shown only if it contains no evidence ids and no number absent from the evidence and question.

Semantic support (deterministic safeguard, not entailment) runs on the text without `**` markers: every number and
identifier in a cited statement must appear in the cited text (enhancements may appear as "(n) …" inside their control
section); same-script statements need ≥ 34 % content-word overlap. Cross-language statements get only the
number/identifier check (marked not verified).

## Rendering (`AnswerRenderer`, MVC)

Parts are rendered to a fixed tag set (`p`, `h3`, `ul`/`ol`/`li`, `table`, `strong`, citation `a`/`span`), every text
HTML-encoded, `**bold**` the only inline markup, links only to server-issued citation ids, `dir="auto"` per block (Arabic
right-to-left, English left-to-right) and **no whitespace inside blocks** — the Phase 4 indentation/line-break bug came
from Razor whitespace inside a `white-space: pre-wrap` paragraph. Citation chips sit inline after the statement and stay
together (`white-space: nowrap` on the group only).

## Citation integrity

| Check | Where |
| --- | --- |
| Cited id existed in the authorized generation context | validator (labels map only to the evidence list) |
| Same document/version/result/generation | the citation stores ChunkId, DocumentId, DocumentVersionId, ResultId, Generation from the evidence |
| User can still access the source | every display and preview (`FilterReadable` / `Evaluate`) |
| Offsets valid and excerpt equals stored text | preview: chunk ContentHash = SHA-256(text) = hash stored with the citation, offsets equal and length matches; otherwise the excerpt is withheld |
| Section appropriate | the section path shown is the chunk's own heading path; the model cannot supply locations |

## Conversations

Owner-only list/create/rename/delete, feedback, history with re-authorized citations. **Revocation:** an answer that
cited a document the user can no longer read is hidden entirely; so is every later answer that used a hidden answer as
conversation context (transitive, evaluated in order); hidden answers are excluded from future context. Retention:
`ConversationRetentionDays` (180). At most `MaximumConversationsPerUser` (200).

## Not implemented (deliberately)

Streaming (validated answers only), answer caching, LLM-as-judge in production, a separate reranking model (Ollama
0.40 has no reranking endpoint; see the refinement report), free-form model text for small talk (fixed replies instead).

## Phase 4 final changes (2026-12-03)

- **Requested publications.** `PublicationIdentifiers.Find` recognizes identifiers named in the question (scope only);
  they join the focus documents and are listed to the model as `requested_publications`. If a standards identifier
  (SP/RFC/FIPS/ISO/IEC/IR/CSWP + number) names nothing in scope, the fixed "not available" reply is returned instead of
  answering from another document. A different revision than the one held adds a fixed note.
- **Focused queries.** Inside focused documents, the documents' titles and identifiers are removed from the search
  text (they occur in every chunk), the original wording is kept as an additional formulation, and extra formulations
  that only name the document are dropped.
- **Evidence fit.** Lowest-ranked evidence is dropped until the estimated request fits the context window; validation
  and citation resolution use exactly the evidence that was sent.
- **Follow-ups after an uncited answer.** "Elaborate/summarize/translate" after an answer without citations gets a fixed
  reply instead of model text without evidence.
- **OCR evidence.** Evidence items carry `ocr_text: true` and citations `IsOcrDerived` / `OcrConfidence`.
