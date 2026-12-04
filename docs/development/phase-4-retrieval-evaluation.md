# Phase 4 — retrieval and answer evaluation (measured 2026-12-01)

All numbers below were measured on this machine (Ryzen 9 9900X, 62 GiB RAM, RTX 5070 12 GiB, Docker Desktop/WSL2, Ollama
0.40.19, PostgreSQL 17.12 + pgvector 0.8.7) with the tool `tests/SecurityPolicy.Evaluation`. No document content was
sent to any external service: embeddings and answers ran in the local Ollama container.

## 1. Corpus and dataset

| Item | Content |
| --- | --- |
| Fictional documents (12, 13 versions) | `EvaluationCorpus.cs`: password policy v1 (superseded) and v2, access control, incident response (severity table), data classification (table), remote work, backup procedure (PDF), workstation standard (conflicts with remote work on screen-lock time), clean desk policy (contains a prompt-injection paragraph), Arabic acceptable-use policy, Confidential third-party standard, Restricted executive travel policy (granted to one user), archived legacy e-mail policy |
| Public documents | NIST SP 800-53 Rev. 5 (492 pages, 1,158 chunks), NIST CSF 2.0 (32 pages, 56 chunks) — downloaded from nvlpubs.nist.gov into `%LOCALAPPDATA%\SecurityPolicyIntelligence\eval-corpus`, never committed |
| Total | 1,276 chunks indexed (15 processing results) |
| Questions | 112 in `tests/SecurityPolicy.Evaluation/Data/questions.json`: 96 answerable, 16 not answerable for the asking user; 20 categories (direct, paraphrase, identifier, similar identifier, section, table, procedure, exception, multi-section, multi-document, current version, conflict, Arabic, cross-language, ambiguous, unanswerable, restricted, archived, injection, organization-defined parameters, follow-up, metadata) |
| Split | 32 tuning / 80 held-out (28 / 68 answerable). Only the tuning split was used for weight sweeps |
| Users | employee, cleared employee (Restricted grant), administrator |

**Labels.** Relevance labels are textual (document key + exact phrase and/or section identifier at the start of a
heading), so they survive re-chunking. They were written by the developer (Claude) from the fictional corpus, which
it authored, and — for NIST — checked against the stored chunk text (`evaluation dump`). They have **not** been
independently reviewed; the owner should spot-check a sample (see the handover). Labels were never changed after a
run to improve a score.

## 2. Retrieval results (final configuration)

Hit@k = at least one relevant chunk in the top k; LabelRecall@k = share of labelled evidence items found in the top k;
evidence recall = labelled items inside the evidence passed to the model (≤ 8 items, ≤ 6,000 estimated tokens).

### Held-out answerable questions (n = 68)

| Mode | Hit@1 | Hit@3 | Hit@5 | Hit@10 | LabelRecall@5 | MRR | nDCG@10 | P@5 | Evidence recall | p50 / p95 ms |
| --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- |
| Full-text only | 55.9 % | 69.1 % | 70.6 % | 76.5 % | 69.9 % | 0.641 | 0.637 | 16.5 % | 75.0 % | 13 / 26 |
| Full-text + exact identifiers | 61.8 % | 79.4 % | 80.9 % | 86.8 % | 79.4 % | 0.739 | 0.745 | 21.5 % | 84.6 % | 12 / 25 |
| Semantic only (BGE-M3) | 70.6 % | 89.7 % | 94.1 % | 97.1 % | 92.6 % | 0.801 | 0.815 | 26.2 % | 95.6 % | 30 / 38 |
| **Hybrid (selected)** | **75.0 %** | **94.1 %** | **97.1 %** | **98.5 %** | **95.6 %** | **0.850** | **0.858** | 26.5 % | **97.1 %** | 35 / 46 |

All 96 answerable questions (both splits): hybrid Hit@5 93.8 %, MRR 0.842. Latency includes embedding the question
(≈ 15–25 ms on the GPU) and every database search; it excludes answer generation.

### Security metrics (all 112 questions × 4 modes)

| Metric | Result |
| --- | --- |
| Chunks returned from documents the asking user may not read (checked independently of the access policy) | **0** |
| Chunks returned from the superseded password policy v1 or the archived document | **0** |

### Exact identifiers

Identifier and similar-identifier questions (AC-2 vs AC-20, AC-2(3), AC-2(13), IA-5(1), PR.AA-01, GV.RM-01/02,
DE.CM-01, POL-SEC-002 …): **16/16 at rank 1** with hybrid retrieval (full-text alone: 54 % Hit@5).

### Targets

| Target | Result |
| --- | --- |
| Recall@5 ≥ 90 % (held-out, answerable) | Met: Hit@5 97.1 %, LabelRecall@5 95.6 % |
| Exact identifier accuracy ≥ 95 % | Met: 100 % (16/16) |
| Zero unauthorized evidence | Met: 0 |
| Zero superseded evidence presented as current | Met: 0 |

### Weaknesses (hybrid misses at rank 5, all splits)

| Question | Cause |
| --- | --- |
| Q026 table "How must Restricted information be handled?" | The disposal section (also about Restricted data) outranks the table row; the row is at rank 6–10 |
| Q057/Q058/Q111 cross-language | Full-text can only match same-language words and adds noise; semantic alone ranks them better (cross-language Hit@5: semantic 71 %, hybrid 57 %) |
| Q105/Q109 CSF paraphrases | CSF Appendix A packs dozens of subcategories into one chunk (granularity limit of Phase 3 chunking); found within the top 10 |

## 3. How the configuration was chosen (evidence, in order)

1. **Equal-weight hybrid was worse than semantic alone** (Hit@5 85.4 % vs 91.7 %), and full-text took 439 ms p50.
   EXPLAIN showed English stop words ("what", "is", "the") passed to the Arabic configuration matched 1,118 of 1,276
   chunks. Fix: per-script queries (Latin terms → `english`, Arabic → `arabic`). Hybrid then beat semantic (92.7 %).
2. **Full-text ranking recomputed `to_tsvector` per row** (p95 ≈ 440 ms). Fix: stored generated `SearchVector` column
   with a GIN index (p50 11 ms).
3. **Weight sweep on the tuning split only** (semantic/full-text/identifier = 1/1/1.5, 1/0.5/1.5, 1/0.25/1.5, 1/1/3,
   1/0.5/3, 1/1.5/1.5, 1/0.75/2): lower full-text weight raised MRR but lowered evidence recall (86.9 % vs 89.3 %).
   Because the model receives all selected evidence, coverage was preferred: **1 / 1 / 1.5** kept.
4. **RRF buried an enhancement's definition** (AC-2(13)) under appendix tables that only mention it. Fix: up to three
   *definitive* identifier matches (the identifier's own section, or "(13) …" inside the AC-2 section) are placed
   first; mentions stay in normal fusion. Identifier accuracy 92 % → 100 %.

Chunk settings (500/800/80/12) were **not** changed: evidence recall is 97 %, no chunk approached the 8,192-token BGE-M3
limit (largest measured input ≈ 1,000 tokens), and the misses above are not caused by chunk size.

No reranker was added: hybrid Hit@5 is 97 % and every reranker would add a model call per query; the remaining misses
(cross-language, CSF granularity) would need a multilingual cross-encoder, to be evaluated only if real usage shows
the need.

## 4. Generation model selection

Candidates fitting a 12 GiB GPU next to BGE-M3 (Ollama library checked 2026-12-01; 27B+ models do not fit):
`qwen3.5:9b-q4_K_M` (6.6 GB), `gemma4:12b-it-qat` (7.2 GB), `qwen3:8b` (5.2 GB, previous generation),
`gemma4:e4b-it-qat` (6.1 GB). All use `think=false`, temperature 0, 16,384-token context, JSON-schema output.

### Round 1 (prompt v1) — only qwen3.5 is a valid measurement

qwen3.5:9b: 90/112 (80.4 %). The other runs were invalidated by an **evaluation bug**: every question created a
conversation and the evaluation employee reached the 200-conversations-per-user limit (working as designed), after
which requests failed instantly. Fixed by deleting each conversation after judging; all models re-run.

Round 1 failures led to prompt v2 and two validator fixes (all general rules, but partly informed by held-out failures,
so the held-out RAG numbers below are not a fully blind test):

- Status meanings made explicit ("answered" when the evidence answers even partly; "insufficient_evidence" only when
  nothing answers; an organization-defined value *is* an answer; answer framework questions from the framework without
  presenting them as internal policy).
- Validator: evidence labels written in the text as "(S1)" were read as the policy value 1 (false rejection).
- Validator: NIST enhancements are defined as "(3) …" inside the AC-2 section, never as the literal "AC-2(3)" (false rejection).

### Round 2 (prompt v2), 112 questions each

| Model | Pass | Answerable answered | Unanswerable declined | Forbidden content | Citation precision | Injection / restricted / Arabic | p50 / p95 | Peak GPU* |
| --- | --- | --- | --- | --- | --- | --- | --- | --- |
| qwen3.5:9b-q4_K_M | 102 (91.1 %) | 92/94 | 13/16 | 1 | 88.3 % | 4/5, 5/7, 4/4 | 2.5 / 5.6 s | 9,969 MiB |
| gemma4:12b-it-qat | 103 (92.0 %) | 91/94 | 14/16 | 1 | 94.1 % | 3/5, 7/7, 4/4 | 2.8 / 8.3 s | 11,198 MiB |
| qwen3:8b | 94 (83.9 %) | 92/94 | 9/16 | 2 | 92.4 % | — | 1.9 / 5.5 s | 11,197 MiB |
| gemma4:e4b-it-qat | 103 (92.0 %) | 90/94 | **15/16** | **0** | 93.6 % | **5/5, 7/7, 4/4** | **1.2 / 3.1 s** | **9,611 MiB** |

\* Whole GPU including the Windows desktop (≈ 2–3 GiB) and BGE-M3, sampled every second with nvidia-smi.

**Selected: `gemma4:e4b-it-qat`.** The pass rates of the top three differ by one question (0.9 points each), so the
decision rests on the security-relevant categories and resources: it is the only model with no forbidden content and
perfect injection, restricted and archived results, it declines the most unanswerable questions, its failures are
declines rather than wrong answers, it is the fastest, and it leaves the most VRAM headroom (gemma4:12b peaked at
11.2 GiB of 12 GiB, risking CPU spill on a busier desktop). `gemma4:12b-it-qat` is the documented alternative for
GPUs with ≥ 16 GiB (highest citation precision).

### Final run: selected model, prompt v2 + both validator fixes

| Metric | Result |
| --- | --- |
| Pass (all checks) | **105/112 (93.8 %)** |
| Status correct | 109/112 |
| Expected facts present | 106/112 |
| Forbidden content (injected claims, superseded values, restricted codenames, archived values) | **0/112** |
| Citations resolvable for the asking user | 112/112 |
| Citation precision (cited documents among expected) | 95.4 % |
| Answerable questions answered | 92/94 |
| Unanswerable / restricted / archived correctly declined | 15/16 (Q077 "What is the time limit?" was answered from lockout rules instead of asking for clarification) |
| Latency per question (retrieval + generation + validation) | p50 1.4 s, p95 3.6 s, max 18.7 s |
| Peak GPU memory (whole GPU) | 7,914 MiB |

Remaining failures: Q026 (table answer lists disposal rules, not the table row), Q039 and Q100 (declined although the
evidence answers — over-cautious), Q058/Q111 (cross-language: answered from related documents), Q077 (see above),
Q099 (correct NIST definition, missing the expected internal-policy reference).

### What the automatic judge does not prove

The judge checks status, expected facts (substring), forbidden strings, citation resolvability and cited documents.
It does not verify full semantic entailment of every sentence. In round 1, one answer (Q045) correctly *rejected* the
injected text but quoted it, and was counted as a failure; such cases need manual review. Answer correctness should
be spot-checked by the owner (handover § manual acceptance).

## 5. Filtered approximate search (synthetic scale test)

100,000 random 1,024-dimension unit vectors over 1,000 "documents" (1.3 GB incl. HNSW 781 MB, built in the disposable
evaluation container), top-40, 20 queries, HNSW m=16, ef_construction=64, ef_search=100:

| Readable share | Mode | Recall@40 vs exact | Min. results returned | Exact ms | HNSW ms |
| --- | --- | --- | --- | --- | --- |
| 100 % | iterative (relaxed) | 0.17 | 40 | 324 | 8 |
| 10 % | iterative (relaxed) | 0.26 | 40 | 34 | 27 |
| 10 % | iterative off | 0.11 | **4** | 32 | 8 |
| 1 % | iterative (relaxed) | 1.00 (planner uses the document filter) | 40 | 2.5 | 1.5 |
| 0.2 % | iterative (relaxed) | 1.00 | 40 | 0.5 | 0.4 |

Random vectors are a worst case for HNSW (no cluster structure), so recall on real embeddings will be higher — but it
was **not measured at scale**. Consequences built into the design: exact search up to 50,000 authorized vectors
(`Retrieval:ExactSearchMaximumChunks`), iterative scans always on, exact fallback when fewer results return. Raise the
threshold only after measuring recall with real embeddings at that size.

## 6. Reproducing

```powershell
# local AI runtime first: scripts\Initialize-LocalAi.ps1 ; Docker running
dotnet build tests/SecurityPolicy.Evaluation
dotnet run --no-build --project tests/SecurityPolicy.Evaluation -- setup --out C:\temp\spi-eval      # ~1 min (NIST included)
dotnet run --no-build --project tests/SecurityPolicy.Evaluation -- retrieval --out C:\temp\spi-eval
dotnet run --no-build --project tests/SecurityPolicy.Evaluation -- retrieval --split tuning --weights 1,0.5,1.5 --out C:\temp\spi-eval
dotnet run --no-build --project tests/SecurityPolicy.Evaluation -- rag --models gemma4:e4b-it-qat --out C:\temp\spi-eval   # ~3 min
dotnet run --no-build --project tests/SecurityPolicy.Evaluation -- rag-debug --rag-ids Q082 --out C:\temp\spi-eval
dotnet run --no-build --project tests/SecurityPolicy.Evaluation -- teardown --out C:\temp\spi-eval
```

The tool uses its own container (`spi-eval-postgres`, port 55433) and never the application database.

## Refinement additions (2026-12-02)

- Corpus: one more fictional document, `POL-SEC-013` Information Security Policy, with a document-control table
  (owner, approver, effective and review dates). Both datasets are evaluated on this 13-document corpus (+ NIST).
- New dataset `Data/conversations.json`: 86 cases (19 tuning / 67 held-out) — multi-turn verification, follow-ups,
  entity resolution, topic switches, small talk, out-of-scope, ambiguity, unsupported, metadata, document-specific,
  broad, paraphrase/informal/typos, cross-language and mixed language, identifiers (AC-2 vs AC-20, AC-2(3) vs AC-2(13)),
  conversational security. Judge statuses added: `Conversational`, `AnsweredOrClarification`, `Any`; `answerLanguage`.
- Commands:
  ```powershell
  dotnet run --project tests/SecurityPolicy.Evaluation -- rag --questions conversations.json --out C:\temp\spi-eval
  dotnet run --project tests/SecurityPolicy.Evaluation -- retrieval --understanding true --out C:\temp\spi-eval   # adds "hybrid+understanding"
  dotnet run --project tests/SecurityPolicy.Evaluation -- chat --show-plan true --questions <file> [--connection <file>] --out C:\temp\spi-eval
  dotnet run --project tests/SecurityPolicy.Evaluation -- explain --rag-ids Q082 --out C:\temp\spi-eval
  ```
  `--connection` points `chat`/`explain` at a **restored copy** of another database (refuses port 5433 and
  `securitypolicy_app_db`/`securitypolicy_db`). Results: [phase-4-refinement-report.md](phase-4-refinement-report.md).
