# Hybrid retrieval (Phase 4, refined 2026-12-02)

`IRetrievalService.RetrieveAsync(RetrievalRequest, subject, mode)` (the string overload wraps a plain question) — Application layer; SQL primitives in
`Infrastructure/Ai/PostgresSearchIndex.cs`. Evaluation and tuning: [phase-4-retrieval-evaluation.md](../development/phase-4-retrieval-evaluation.md).

## Pipeline

1. **Validate** (assistant: length ≤ 1,000 characters, control characters removed).
2. **Identity**: the API session (never client input) → `AccessSubject` (user id, roles from the database, administrator flag).
3. **Authorized scope** (`RetrievalScopeResolver`): `DocumentAccessPolicy.FilterReadable` → `Status = Active` (archived
   documents excluded for everyone, administrators included) → current version → active result with chunks. The result
   ids are the only ones any search may touch.
4. **Query analysis** (`QueryAnalyzer`, no AI): exact identifiers (controls `AC-2`, enhancements `AC-2(3)`, framework
   outcomes `PR.AA-01`/`GV.RM`, document ids `POL-SEC-001`, sections `Section 4.2`/`A.5.1`/`البند 3.1`), language,
   whether the question asks for contents/publication details, full-text terms (letters/digits only).
5. **Semantic**: embed the question (BGE-M3) and search `ChunkEmbeddings` of the configured space restricted to the
   scope: exact cosine scan when ≤ 50,000 authorized vectors, otherwise HNSW with `hnsw.iterative_scan = relaxed_order`
   and an exact fallback if fewer than k authorized rows return.
6. **Full-text**: stored generated `DocumentChunks.SearchVector` (`english` ‖ `arabic` tsvector, GIN); Latin terms
   queried through `english`, Arabic through `arabic` (stop words and stemming per language), OR semantics, `ts_rank`.
7. **Exact identifiers**: PostgreSQL regular expressions with boundaries (AC-2 never matches AC-20), accelerated by a
   trigram index; strength: own section 3.0 > enhancement definition inside the parent control 2.8 > ancestor section
   2.0 > text mention 1.0–1.5.
7a. **Refinement — query plan** (from query understanding, see [rag-pipeline.md](rag-pipeline.md)): up to three
   additional queries (e.g. an English translation of an Arabic question, document vocabulary for informal wording) are
   embedded in one batch and searched semantically and by full text; identifiers found in any query are searched.
   **Focus documents** (named in the question — deterministic title/identifier detection — or grounded references from
   the plan) get an extra in-document semantic + full-text search and a 1.6× score boost, and at most 2 evidence
   anchors may come from other documents. **Metadata questions** (owner, approver, effective/review date, version,
   identifier) disable front-matter down-ranking and add the named document's opening chunk (title block). **Verification
   follow-ups** carry the previously cited chunks (reloaded through the same scope) to the front. **Broad questions**
   spread evidence over documents (≤ 2 anchors per document, no neighbour expansion).
8. **Fusion**: weighted RRF summed over the question (weight 1) and the additional queries (weight 0.7), k = 60, weights semantic 1, full-text 1, identifier 1.5; noise multiplier 0.35 for
   contents pages, front matter and reference lists unless the question asks for them; up to 3 definitive identifier
   matches placed first.
9. **De-duplication**: identical chunk text (ContentHash) kept once.
10. **Evidence selection**: ≤ 8 chunks within 6,000 estimated tokens; when a definitive identifier match is pinned, at
    most 3 other anchors are added (the Phase 4 run passed 12 loosely related items alongside AC-2(3)); for the top 3, the previous/next chunk of the
    same result is added when the section starts earlier or continues (keeps a rule with its exception), only if it
    shares the section and fits the budget.
11. **Traceable result**: every candidate keeps its ranks and scores (administrator diagnostics, optionally with the
    query interpretation), evidence gets labels S1…Sn plus server-derived annotations: `matched_identifier` for pinned
    identifier sections and the source type (external framework by title, identifier, category or opening text).

Nothing in the plan can widen the scope: focus documents, carried chunks and extra queries are all filtered through
the authorized result ids before any SQL runs.

## Permission enforcement points

| Point | How |
| --- | --- |
| Vector, full-text and identifier search | `"ResultId" = ANY(@authorized)` inside each SQL statement |
| Loading candidate chunks and neighbours | EF query restricted to the same result ids |
| Context construction | only scope entries; candidates outside the scope are dropped defensively |
| After generation | scope re-resolved; citations to results no longer in scope are removed (answer refused if none remain) |
| Conversation history (display and follow-up context) | citations re-evaluated with `FilterReadable` on every read; answers that cited a no-longer-readable document are hidden and not reused as context |
| Evidence preview | owner of the conversation **and** `DocumentAccessPolicy.Evaluate` ≥ View, otherwise 404 |
| Diagnostics | Administrator policy + service re-check; runs with the administrator's own access |

The access level for answers is **View** (the same as reading a document's details); downloading the original still
needs Download. Permission changes apply to the next query without re-embedding.

## Configuration (`Ai:Retrieval`)

SemanticCandidates 40, LexicalCandidates 40, IdentifierCandidates 20, FusionK 60, SemanticWeight 1, LexicalWeight 1,
IdentifierWeight 1.5, PinnedIdentifierMatches 3, ExactSearchMaximumChunks 50,000, HnswEfSearch 100,
NoiseMultiplier 0.35, MaximumEvidence 8, ContextTokenBudget 6,000, ExpandNeighbours true, NeighbourExpansionTopResults 3,
AdditionalQueryWeight 0.7, FocusBoost 1.6, MaximumUnfocusedEvidence 2, MaximumSupportingEvidence 3, MaximumCarriedEvidence 4.

No reranking model and no similarity threshold: Ollama 0.40 has no reranking endpoint, and an arbitrary cut-off was not
justified by the evaluation. Evidence is narrowed by the structural rules above (focus, pinned identifiers, breadth)
instead; the answer model and the validator decide whether the evidence answers the question.
