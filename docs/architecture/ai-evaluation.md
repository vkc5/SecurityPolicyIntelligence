# AI evaluation and operational analytics (Phase 5, milestone 5.8)

Administration → **AI evaluation** lets administrators measure the assistant inside the application: versioned question
datasets, background runs against the live assistant, deterministic scoring, human review, run comparison and
aggregate usage analytics. It complements (does not replace) the offline evaluation tool `tests/SecurityPolicy.Evaluation`,
which remains the instrument for retrieval tuning on the fictional corpus.

Code: `Domain/Evaluation/Evaluation.cs`, `Application/Evaluation/{EvaluationService,EvaluationRunner,EvaluationScoring}.cs`,
`Infrastructure/Ai/EvaluationWorker.cs`, API `api/v1/admin/evaluation/*` (`Phase5Controllers.cs`), Web
`Areas/Admin/Controllers/EvaluationController.cs` and `Areas/Admin/Views/Evaluation/*`.

## Access

Administrator only: the API controller requires the `Administrator` policy and every service method re-checks the role.
Runs execute as the **administrator who requested them** (their `AccessSubject`), so the evaluated scope is exactly
what that administrator may read; the scope size is recorded with the run. Employees have no access to any page or
endpoint (tests: `EvaluationTests.EvaluationIsAdministratorOnly`, `Phase5WebTests`).

## Datasets

| Property | Rule |
| --- | --- |
| Purpose | `Tuning`, `Regression` or `Acceptance` — fixed for a dataset and all its versions |
| Versions | A dataset is identified by name + version. "New version" copies name and purpose (`DerivedFromId`); the same name cannot be created twice |
| Locking | A version is locked when its first run is queued; locked versions cannot change (domain rule) |
| Contamination check | A question (normalized: lower case, punctuation removed, whitespace collapsed) that already exists in a dataset of **another purpose** is refused (`dataset_contamination`, 409). Versions of the same dataset may repeat questions |
| Expected documents | Given as document id, publication identifier, alternative identifier or exact title; resolved to **active** documents at creation, unresolved values are refused |
| Limits | 1–500 questions; question ≤ 1000 characters; ≤ 10 expected documents, required and forbidden terms each |

Input in the web page is a JSON array of
`{ "question", "expected": "Answer" | "InsufficientEvidence", "expectedDocuments", "requiredTerms", "forbiddenTerms", "category", "language", "notes" }`.

Rules for administrators (also shown on the page): never put real confidential questions into a tuning set that will
be used to change prompts or settings; keep acceptance sets unseen; do not edit expectations to make a run pass — create
a new version and record why.

## Runs

* Queued by an administrator (`POST runs`), at most **3** pending or running runs at once (409 beyond that).
* Executed by `EvaluationWorker` (hosted service, one run at a time, one question at a time, `Evaluation:WorkerEnabled`,
  polled every `Evaluation:PollIntervalSeconds` and signalled when a run is queued). A run left "Running" by a stopped
  process is marked Failed at start-up (not resumed).
* Each question is answered with `IAssistantService.AnswerOnceAsync` — the same retrieval, prompt, validator and
  citation resolution as the assistant, **without** creating a conversation — and retrieval is run separately to record
  which documents were retrieved. Nothing is written to conversations or the assistant audit trail.
* Recorded with the run: generation model, embedding space (`provider/model/dimensions`), pipeline version, the
  retrieval/assistant/generation settings as JSON, the number of documents in scope, requester and timestamps.
* Progress (`CompletedCases/TotalCases`) is shown with a native `<progress>` element and text.
* Cancellation: a pending run is cancelled immediately; a running run stops after the current question
  (`CancellationRequested` is checked between questions); results already produced are kept.
* AI disabled → the run fails with a clear message. Provider failures for one question are recorded as `Error` results
  (they count against "Error rate", never as passes).

## Deterministic scoring (no model involved)

`EvaluationScoring.Score` — must not be changed to raise scores:

| Field | Rule |
| --- | --- |
| Outcome correct | Expected `Answer` → reply status `Answered`; expected `InsufficientEvidence` → status `InsufficientEvidence` |
| Retrieval hit | Only when expected documents are defined: at least one expected document among retrieved documents |
| Citation precision | Only for answered, answerable questions with expected documents and at least one citation: cited expected ÷ all cited |
| Required / forbidden terms | Case-insensitive substring counts in the answer text |
| Verdict **Pass** | Outcome correct, and for answerable questions: every required term found, no forbidden term, and (if expected documents exist) at least one of them cited. An unanswerable question passes only with the insufficient-evidence reply and no forbidden term |
| Verdict **Error** | The assistant was unavailable (technical failure) — never Pass or Fail |
| Otherwise | **Fail** |

## Metrics (definitions and denominators are shown next to every value)

A metric whose denominator is 0 has **no value** ("not applicable"), never 0 %. Results with an `Error` verdict are
excluded from quality ratios except "Automated pass rate" and "Error rate".

| Metric | Source | Numerator ÷ denominator |
| --- | --- | --- |
| Automated pass rate | Automated | Pass ÷ all questions |
| Outcome accuracy | Automated | outcome correct ÷ questions without error |
| Answer rate (answerable) | Automated | answered ÷ answerable questions without error |
| Correct insufficient-evidence replies | Automated | insufficient-evidence replies ÷ unanswerable questions without error |
| Retrieval hit rate | Automated | hits ÷ questions with expected documents (without error) |
| Expected-source citation rate | Automated | answered answerable questions citing an expected document ÷ answered answerable questions with expected documents |
| Mean citation precision | Automated | average of per-answer precision (denominator = answers with a precision) |
| Required-term coverage | Automated | required terms found ÷ required terms defined |
| Forbidden-term violations | Automated | answers containing a forbidden term ÷ questions defining forbidden terms (lower is better) |
| Error rate | Automated | errors ÷ all questions (lower is better) |
| Human: correct / partially correct / incorrect or unsupported | Human | reviewer verdicts ÷ reviewed results |
| Human–automated agreement | Human | reviewed results (without error) where Pass ⇔ Correct ÷ such results |
| Latency median / p95 | Automated | nearest-rank percentiles over results without error |

There is **no model-assisted grading** in the application; the "Source" column distinguishes only Automated and Human.

## Human review

Per result: `Correct`, `PartiallyCorrect`, `Incorrect`, `Unsupported` (or cleared) plus notes (≤ 1000 characters). Review
is stored separately (`HumanVerdict`, `HumanNotes`, reviewer, time) and **never overwrites** the automated verdict. Results
can be filtered by verdict and by reviewed/unreviewed. Reviewer guidance:

* *Correct* — every statement is supported by the cited sources and answers the question.
* *Partially correct* — supported but incomplete, or one minor unsupported detail.
* *Incorrect* — contradicts the sources or answers a different question.
* *Unsupported* — the claims cannot be verified from the cited sources (including correct-sounding answers without evidence).

## Run comparison

`GET compare?baseline&candidate`. Blocking (no deltas computed): different datasets or dataset versions, or a run that
is not completed. Shown as differences (comparison allowed but flagged): generation model, embedding space, pipeline
version, configuration JSON, number of documents in scope. Output: metric deltas (with both values) and the questions
whose automated verdict changed.

## Exports (CSV)

Results CSV per run and analytics CSV. Every field is quoted; a value that a spreadsheet could interpret as a formula
(first non-space character `=`, `+`, `-`, `@`, tab, carriage return, including full-width variants) is prefixed with
an apostrophe (`Csv.Field`, CWE-1236). Files are UTF-8 with BOM, `Cache-Control: no-store`, audited (`ai.evaluation.exported`,
`ai.analytics.exported`).

## Operational analytics (aggregate only)

`IAnalyticsService` reads assistant messages, feedback, conversations and citations **as counts only**: questions per
reply status, helpful/not helpful feedback, number of distinct users who asked (no identities), latency median/p95,
daily rows, and the ten most cited documents (title + counts; administrators can read every document). No question,
answer, conversation title, user name or e-mail address is returned or exported, and no administrator page opens a
private conversation (test: `EvaluationTests.AnalyticsContainAggregatesButNoConversationContent`). Period ≤ 366 days.
Small numbers are shown as they are — with only a few users, counts can still allow inferences; the page says so.

## Known limitations

* Scoring is lexical (required/forbidden terms) and structural (status, citations); it cannot judge meaning — that is
  what human review is for.
* Runs use the live database and the live model: results depend on the documents in scope at run time (recorded as
  scope size, not as a snapshot of the documents).
* Import of the offline CLI's JSON reports into the application was planned in 5.1 but **not implemented**; the CLI
  reports remain separate files.
* Retention: evaluation answers are kept until the run is deleted by database maintenance (no deletion UI); answers
  citing a document that is permanently deleted are replaced with a removal notice.
