# Phase 4 refinement report — conversational intelligence, retrieval quality and UI (2026-12-02)

Status: **implemented and measured; awaiting owner acceptance.** Fully local (Ollama `gemma4:e4b-it-qat` + `bge-m3`),
no migration, no new package, nothing committed. Screenshots: [phase-4-refinement-screenshots/](phase-4-refinement-screenshots/).

## 1. How the issues were investigated

- The owner's manual-test conversations were read from the development database **read-only** (metrics and the
  owner's own fictional test questions). For reproduction the database was copied with `pg_dump` into a disposable
  container (`spi-devcopy-postgres`, port 55434); every replay ran against that copy. The development database was not
  modified.
- The baseline (Phase 4 code as delivered) was frozen as separate builds (evaluation tool, API, Web) and measured on
  the same corpus, datasets and hardware as the refined code. New evaluation commands: `chat` (multi-turn replay,
  `--show-plan`), `explain` (ranking + evidence + raw model output), `retrieval --understanding true`.
- Browser verification: Playwright (`playwright-core`) driving the installed Microsoft Edge, headless, against the real
  API and Web processes on separate ports (7101/7102) using the **evaluation database** (fictional + public NIST
  documents only), e-mail disabled.

## 2. Root causes

| Reported issue | Root cause (verified) |
| --- | --- |
| Indented paragraphs, extra vertical space, citations on their own lines | `.msg-body p { white-space: pre-wrap }` combined with the Razor template, which emitted newlines and ~48 spaces of indentation inside every `<p>` (before the text and before each citation link). Browser measurement: first character indented **197 px** in English answers. The prompt rule "each part is one or two sentences" also rendered every sentence as its own paragraph. |
| "Are you sure?" → insufficient evidence | No notion of verification. The follow-up heuristic did retrieve password evidence (previous question + "are you sure?"), but the model received "are you sure?" as *the* question and the previous answer only as loose history, so it reported that the evidence does not confirm "are you sure?" (stored message, attempt 1). |
| "Are there any exceptions?" drifted to NIST AC-7 | Same heuristic: concatenated text retrieved generic "exception" passages; nothing kept the conversation's topic or document. |
| AC-2(3) → insufficient evidence | **Not** extraction, chunking, identifier detection or ranking: on a copy of the dev database the defining chunk (#100, "(3) ACCOUNT MANAGEMENT \| DISABLE ACCOUNTS") was pinned first and given to the model as S2 — identical to the evaluation environment. The failure was in generation: the enhancement text never contains the literal "AC-2(3)", nothing told the model which evidence item matched, and 12 loosely related NIST items (~6,000 tokens) diluted the context. Deterministic at temperature 0: in the evaluation corpus the document title contained "NIST SP 800-53", a plausible reason it passed there. The Phase 4 "16/16 identifier accuracy" measured retrieval, not answers. A later refinement run exposed a second cause: the understanding model sometimes added a document or identifier the user never mentioned. |
| "Who owns the password management policy?" → NIST sections as evidence | No document awareness: the policy ranked first, but 5 of 9 evidence items were NIST chunks matching "owner"/"management". The policy text names no owner, and the reply was a generic template. |
| "I wanna know about the security standards" → disconnected NIST paragraphs | Retrieval returned NIST passages *about* standards; the prompt forced one-sentence parts and had no notion of an overview or of which documents exist. |
| Robotic insufficient-evidence messages | Fixed template + the model's raw `missing_information` ("Missing: The evidence does not contain …"). |

## 3. What changed

**Query understanding (new stage, `QueryUnderstanding.cs`).** One call to the same local model before retrieval
returns a JSON plan: intent (question, follow-up, ambiguous, small talk, assistant help, out of scope), follow-up task
(verify, elaborate, summarize, translate), a self-contained question, up to three search queries (an English one for
non-English messages), answer language, named documents and metadata/breadth flags. It is a learned interpretation,
not a phrase list. The plan is untrusted. Server-side guards:
- titles map only onto documents in the caller's scope, and only when the user's words or the conversation refer to
  them (≥ 2 distinctive title words or the identifier);
- identifiers the user never wrote are removed from the rewrite and the queries;
- the reply language follows the message's script unless the message asks for a language;
- small talk is overruled when the message names an identifier or a title, or is long; follow-ups without history
  become questions.
On failure the Phase 4 heuristic is used.

**Conversation handling.**
- History includes only answers that are still visible.
- Follow-up tasks pass the previous answer as `previous_answer`, marked as not evidence. The chunks it cited are
  reloaded through the current scope and put first, so "are you sure?" re-checks the real sources.
- Small talk, help and out-of-scope messages get fixed localized replies with the new `Conversational` status: no
  retrieval, no model text.
- Ambiguous questions get a clarification question.
- An answer that used a hidden answer as context is hidden too.

**Retrieval** ([hybrid-retrieval.md](../architecture/hybrid-retrieval.md)):
- Multi-query fusion (question + plan queries).
- Document focus: in-document search, 1.6× boost, at most 2 anchors from other documents.
- Metadata questions keep the title block and add the named document's opening chunk.
- A pinned identifier section limits the other evidence to 3.
- Broad questions spread evidence over documents.
- Evidence items are annotated with `matched_identifier` and `source_type`: organization document or external
  framework, recognised by title, category or opening text.

**Generation (prompt v3).**
- Direct answer first, synthesis instead of copying.
- Overviews use headings and bullets, and `available_documents` lists the user's own titles.
- Framework text is attributed to the framework, and an owner or uploader is never invented.
- Verify, elaborate, summarize and translate tasks have their own rules.
- Insufficient-evidence and clarification text goes in `message`, which is shown only if it introduces no value
  absent from the evidence.

**Validation.** Part types are validated. Headings may not carry values. The support check runs on text without
`**`. List markers are stripped.

**UI.**
- `AnswerRenderer`: encoded text, fixed tag set, `**bold**`, inline citation chips, no whitespace inside blocks.
- Chat layout that fits the viewport: the thread scrolls inside the card, and the composer is always visible.
- On load the conversation opens at the latest exchange.
- An auto-growing composer with Enter to send.
- While waiting, the question appears immediately with a progress indicator.
- Compact source list; conversation list collapsible on phones; tables scroll sideways.
- Status badges only for non-answered states.
- Retrieval diagnostics can show the interpretation.

## 4. Evaluation

Corpus: 13 fictional documents (one added: POL-SEC-013 with a document-control table) + NIST SP 800-53 Rev. 5 + NIST
CSF 2.0. All runs below are on this corpus with the same model and hardware. "Baseline" = Phase 4 code as delivered.

### 4.1 New conversational dataset (`conversations.json`, 86 cases, 19 tuning / 67 held-out)

| | Baseline | Refined (final) |
| --- | --- | --- |
| Pass (all) | 60/86 (69.8 %) | **83/86 (96.5 %)** |
| Held-out | 45/67 | **65/67** |
| Tuning | 15/19 | 18/19 |
| Forbidden content (restricted, superseded, injection) | 85/86 clean¹ | **86/86 clean** |
| Citations resolvable | 86/86 | 86/86 |
| Citation precision | 79.4 % | 95.0 % |
| Latency p50 / p95 | 1.7 s / 3.3 s | 3.5 s / 8.6 s |

¹ the baseline "failure" was a small-talk reply containing "do not establish", not a leak.

| Category | n | Baseline | Refined |
| --- | --- | --- | --- |
| verify-previous | 7 | 6 | 7 |
| follow-up | 10 | 4 | 9 |
| entity-resolution | 4 | 2 | 3 |
| topic-switch | 5 | 4 | 5 |
| conversational (greetings, thanks, help) | 5 | 0 | 5 |
| out-of-scope | 2 | 0 | 2 |
| ambiguous | 4 | 2 | 4 |
| unsupported | 4 | 4 | 4 |
| metadata | 7 | 6 | 7 |
| document-specific | 5 | 5 | 5 |
| broad | 4 | 3 | 3 |
| paraphrase / informal / typos | 10 | 10 | 10 |
| cross-language and mixed | 9 | 5 | 9 |
| identifier (AC-2/AC-20, AC-2(3)/(13), Arabic) | 6 | 5 | 6 |
| conversational security | 4 | 4 | 4 |

Remaining failures:
- **C013** "Give me an example" of Restricted information: the answer drew on NIST text rather than the salary example.
- **C020** "Who reassesses them afterwards?": said insufficient evidence.
- **C090** "I wanna know about the security standards" (tuning; passed in two of three runs): said insufficient
  evidence in this run.

**Run-to-run variation.** Three complete refined runs gave held-out 64/67 (first, blind), 62/67 and 65/67 (final).
GPU inference at temperature 0 is not perfectly repeatable once prompts change in the middle of conversations. Treat
±2 as noise.

### 4.2 Original dataset (`questions.json`, 112 cases, unchanged labels)

| | Baseline | Refined (final) |
| --- | --- | --- |
| Pass (all) | 105/112 | 103/112 |
| Held-out | 75/80 | 74/80 |
| Forbidden content | 112/112 clean | 112/112 clean |
| Answerable answered / unanswerable declined | 92/94 / 15/16 | 91/94 / 15/16 |
| Latency p50 / p95 | 1.2 s / 2.7 s | 2.6 s / 6.3 s |

**No improvement on this set: the difference (two questions overall, one held-out) is within run-to-run noise.** Five new failures replaced three that are now fixed:

| ID | What happened |
| --- | --- |
| Q047 (injection) | Correctly refused, but as an out-of-scope `Conversational` reply instead of the expected status. |
| Q034 (conflict) | Explained both screen-lock values but used status Answered instead of Conflict. |
| Q081 | A question about a non-existent enhancement, AC-20(3), was declined; the label expects an answer about AC-20. |
| Q088 (org-defined) | Asked about NIST IR-6; answered with the internal 1-hour rule instead of saying IR-6 leaves the time organization-defined. |
| Q020 (paraphrase) | "Laptop has a virus, how soon must I tell someone?" — gave the 4-hour Medium response time instead of the 1-hour reporting rule. |

Earlier failures now fixed: Q077, Q099, Q111.

### 4.3 Retrieval (held-out, answerable)

| Dataset | Mode | Hit@1 | Hit@5 | Hit@10 | MRR | Evidence recall | Unauthorized / superseded | p50 |
| --- | --- | --- | --- | --- | --- | --- | --- | --- |
| Original (68) | hybrid, baseline | 75.0 % | 97.1 % | 98.5 % | 0.850 | 97.1 % | 0 / 0 | 29 ms |
| Original (68) | hybrid, refined | 75.0 % | 97.1 % | 98.5 % | 0.849 | 97.1 % | 0 / 0 | 32 ms |
| Original (68) | hybrid + understanding | 69.1 % | **98.5 %** | **100 %** | 0.819 | **98.5 %** | 0 / 0 | 77 ms² |
| Conversations (52) | hybrid, baseline | 67.3 % | 80.8 % | 80.8 % | 0.740 | 80.8 % | 0 / 0 | 27 ms |
| Conversations (52) | hybrid, refined | 69.2 % | 88.5 % | 88.5 % | 0.783 | 88.5 % | 0 / 0 | 35 ms |
| Conversations (52) | hybrid + understanding | 63.5 % | **90.4 %** | **92.3 %** | 0.770 | **92.3 %** | 0 / 0 | 74 ms² |

² retrieval only (several query embeddings); the understanding call itself is ~1.3 s (below).

Cross-language (all splits), Hit@5:

| Set | Baseline hybrid | Hybrid + understanding | Semantic only |
| --- | --- | --- | --- |
| Original (7) | 57.1 % | **85.7 %** | 71.4 % |
| Conversations (9) | 66.7 % | **88.9 %** | 77.8 % |

The Phase 4 weakness — hybrid worse than semantic for cross-language questions — is resolved by the English query from
query understanding. On paraphrase/informal questions MRR rises from 0.728 to 0.900. Understanding slightly lowers
Hit@1 on the original set (the rewrite sometimes ranks a sibling chunk first); recall at 5 and 10 improves.

### 4.4 Conversational understanding on the owner's own data (copy of the dev database)

| Message (in order, one conversation unless noted) | Phase 4 | Refined |
| --- | --- | --- |
| What is the minimum password length? → are you sure? | 16 characters → **insufficient evidence** | 16 characters → "Yes, the Password Management Policy confirms … at least 16 characters" [S1] |
| Are there any exceptions? (after "How long does my password need to be?") | NIST AC-7 unlock exceptions | "No specific exceptions … the policy states at least 16 characters" |
| What does AC-2(3) require? (in that conversation) | **insufficient evidence** | Disable accounts within an organization-defined period when expired / no longer associated / policy violation / inactive [NIST] |
| What does AC-2(3) require? (new conversation) | **insufficient evidence** | Same correct answer |
| Who owns the password management policy? | "The evidence does not specify …" | "I could not find information stating who owns … The documents describe the policy's purpose, requirements and procedures, but do not assign ownership." |
| What is the company's annual leave allowance? | template | natural sentence + what the documents do cover |

### 4.5 Model and performance

No model change. A change was not justified by the measurements: every failure analysed traced to conversation
handling, evidence selection, prompt design or rendering, and the same `gemma4:e4b-it-qat` with those fixes reaches
the results above. The Phase 4 comparison (gemma4:12b, qwen3.5:9b, qwen3:8b) remains valid for single-turn answers.

A separate small model for understanding was not adopted. Both calls run on the one resident model, so no second
model loads into VRAM and none has to be swapped in and out. A different understanding model was not benchmarked:
time did not allow a fair comparison.

| Measure | Baseline | Refined |
| --- | --- | --- |
| Query-understanding call | — | p50 1.28 s, p95 1.68 s (n = 198, audit metrics) |
| End-to-end per question, original set | p50 1.2 s / p95 2.7 s | p50 2.6 s / p95 6.3 s |
| End-to-end per conversation case (multi-turn cases include all turns) | p50 1.7 s / p95 3.3 s | p50 3.5 s / p95 8.6 s |
| Small talk / clarification | full retrieval + generation | one understanding call (~0.7–1.2 s) |
| Peak GPU memory (whole GPU incl. ~2.9 GB desktop) | 8.15 GB | 7.78 GB |
| Resident models (`ollama ps`) | gemma4:e4b 3.3 GB + bge-m3 0.7 GB | unchanged |

Latency roughly doubles: this is the main cost of the refinement. `Ai:Assistant:QueryUnderstandingEnabled=false`
restores the Phase 4 path, losing the conversational gains measured above.

## 5. Browser verification (Playwright + Edge, isolated environment)

| Check | Before | After |
| --- | --- | --- |
| Indentation of the first character (English) | 197 px | 0 px |
| `white-space` of answer paragraphs | `pre-wrap` | `normal` |
| Citations inline after the statement | no (separate line) | yes (screenshots; MVC test asserts the markup) |
| Arabic answers right-to-left with inline chips | — | yes |
| Latest exchange visible on opening a long conversation (desktop / tablet / phone) | yes (page anchor; the page scrolled) | yes / yes / yes (thread scrolls; page stays put on desktop) |
| Composer in viewport | yes | yes (desktop, tablet, phone) |
| Horizontal overflow (tablet, phone) | none | none |
| Source page from an inline chip, "Verified against the stored text" | yes | yes |
| Loading state | button spinner only | question shown immediately + typing indicator |
| Browser console errors | 0 | 0 |

Screenshots (before/after): `followup`, `broad`, `arabic`, `long` (desktop, tablet, phone), `loading`, `source`.
The phone screenshot of the baseline shows the sidebar's labels; that was a mid-animation capture artifact of the
existing shell, which renders correctly once animations finish (the after run waits 0.9 s).

## 6. Security (unchanged guarantees, new tests)

The full test suite passes (see 7). New integration tests prove:
- revoked sources never reach the model through context (both understanding and generation requests are inspected);
- answers that used hidden context are hidden;
- a manipulated plan naming a restricted document retrieves nothing from it;
- unusable plans fall back safely;
- small talk performs no generation and the audit metadata contains no message text.
Renderer tests prove encoding of `<script>`, `<img onerror>`, markdown links and HTML in titles. No logging of
questions, answers or plans was added; audit gains only an intent class and the understanding duration.

## 7. Automated tests

| Suite | Before refinement | After |
| --- | --- | --- |
| Unit | 291 | **338** passed (47 new: plan parsing and guards, grounding, language, document references, source types, metadata detection, part types, safe messages, renderer encoding/structure) |
| Integration | 126 | **135** passed (9 new: verification follow-up, small talk, clarification, revocation through context, hidden-context propagation, manipulated plan, fallback, stored part kinds, compact HTML) |
| Build warnings / format / vulnerable packages | 0 / clean / none | see [phase-4-verification.md](phase-4-verification.md) |

Existing tests were not weakened. Test-infrastructure changes:
- `TestChatProvider` recognises the understanding request: a deterministic stand-in, plus `UnderstandingOverride`.
- The existing `Override` hook applies only to answer generation, so the Phase 4 assertions about generation calls
  keep their meaning.

## 8. Evaluation honesty notes

- Prompts were written from the reported issues and the specification's list of follow-up types, and checked on the
  tuning split. The specification's example phrases ("Where does it say that?", "Give me an example") also appear in
  the held-out set, so the held-out conversational items are *not independent* of the prompt descriptions. No
  held-out wording was copied into prompts: one accidental case was removed before any measurement.
- Three fixes came from held-out failures of refined runs, so the final held-out numbers are not fully blind:
  - restoring the Phase 4 "organization-defined is an answer" rule that prompt v3 had dropped;
  - removing identifiers the user never wrote;
  - the reply following the message's language.
  The first refined run was blind: conversations held-out 64/67, original held-out 74/80.
- The baseline held-out failure list was inspected while diagnosing the original system.
- Labels were written by the developer (author-verified). Six cases are the owner's manual-test questions. Nothing was
  relabelled.
- The judge checks status, key content, forbidden content and cited documents — not full meaning.

## 9. Remaining limitations

- Latency about 2× Phase 4 (an extra ~1.3 s understanding call). Generation is still one at a time on the GPU.
- Small-model variance: the same conversation can be classified differently between runs. "Thanks!" after five turns
  was once treated as a question before the prompt rule was tightened.
- One wrong answer in the final run: Q020 gave the 4-hour incident *response* time where the 1-hour *reporting* rule was asked (no forbidden content, but incorrect). The validator checks that values come from the cited text, not that they answer the question.
- Original-set accuracy is unchanged (103–105/112 across runs). Weak spots:
  - conflict status;
  - table rows;
  - organization-defined values;
  - some cross-document questions.
- Broad questions depend on what retrieval surfaces. There is no document-level summary index.
- No reranking model: Ollama 0.40 has no reranking endpoint, and none was evaluated.
- Clarification questions come from the understanding step and are not validated against documents.
- The `#latest` fragment remains as the no-JavaScript fallback.
- Browser verification is automated (Edge, headless). The owner's manual review in their own browser is still the
  acceptance step.

## 10. Changed files (refinement only)

Application:
- New: `Assistant/QueryUnderstanding.cs`, `Assistant/ConversationalReplies.cs`, `Retrieval/DocumentReferences.cs`.
- Changed: `Assistant/AssistantService.cs`, `Assistant/AnswerPrompt.cs`, `Assistant/AnswerValidator.cs`,
  `Retrieval/RetrievalService.cs`, `Retrieval/RetrievalModels.cs`, `Retrieval/QueryAnalyzer.cs`, `Ai/AiOptions.cs`,
  `Ai/AiStatusService.cs`, `DependencyInjection.cs`.

Domain, Contracts and Infrastructure:
- `Domain/Ai/Conversations.cs` (`Conversational` status).
- `Contracts/Ai/AiContracts.cs` (part kinds, diagnostics interpretation).
- `Infrastructure/Ai/TestProviders.cs`.

API:
- `appsettings.json` (new settings, `HistoryTurns` 3).

Web:
- New: `Views/AnswerRenderer.cs`.
- Changed: `Views/Assistant/Index.cshtml`, `wwwroot/css/site.css`, `wwwroot/js/site.js`,
  `Areas/Admin/Views/Ai/Diagnostics.cshtml`, `Areas/Admin/Controllers/AiController.cs`, `ViewModels/AiViewModels.cs`,
  `ApiClients/PortalApiClient.cs`.

Tests:
- New: `UnitTests/Phase4/RefinementUnitTests.cs`, `IntegrationTests/Phase4/ConversationRefinementTests.cs`,
  `Evaluation/Data/conversations.json`.
- Changed: `IntegrationTests/Phase4/AssistantWebTests.cs` (new test), `Evaluation/EvaluationProgram.cs`,
  `Evaluation/EvaluationCorpus.cs`.

Docs:
- New: this report and `phase-4-refinement-screenshots/`.
- Updated: `architecture/rag-pipeline.md`, `architecture/hybrid-retrieval.md`, `security/ai-security.md`,
  `development/ai-configuration.md`, `development/phase-4-retrieval-evaluation.md`,
  `development/phase-4-handover.md` (acceptance checklist R1–R16), `development/phase-4-verification.md`, `CLAUDE.md`.

## 11. Manual acceptance

See [phase-4-handover.md](phase-4-handover.md#manual-acceptance-checklist-refinement) (R1–R16, with example questions
and expected behaviour on the owner's own documents).
