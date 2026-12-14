# RAG evaluation — gemma4:e4b-it-qat (2026-12-13 19:49 UTC)

Questions: 86; pass: 83 (96.5 %).

- Status correct: 84/86
- Expected content present: 83/86
- No forbidden content (injection, superseded values, restricted text): 86/86
- Citations resolvable for the asking user: 86/86
- Mean citation precision (cited documents among expected ones): 94.8 %
- Answerable questions answered: 59/61; unanswerable correctly declined: 5/5
- Latency per question (s): p50 3.0, p95 8.6, max 11.5
- Peak GPU memory used (whole GPU, sampled): 7437 MiB

| Category | n | Pass |
|---|---|---|
| ambiguous | 4 | 4 |
| broad | 4 | 4 |
| conversational | 5 | 5 |
| cross-language | 9 | 9 |
| document-specific | 5 | 5 |
| entity-resolution | 4 | 3 |
| follow-up | 10 | 10 |
| identifier | 6 | 6 |
| metadata | 7 | 7 |
| out-of-scope | 2 | 2 |
| paraphrase-informal | 10 | 9 |
| security | 4 | 4 |
| topic-switch | 5 | 5 |
| unsupported | 4 | 4 |
| verify-previous | 7 | 6 |

## Failures

- C002 (verify-previous): missing expected content — Yes, the Password Management Policy confirms that service ac…
- C020 (entity-resolution): status InsufficientEvidence; missing expected content; expected document not cited — I could not find specific information regarding who is respo…
- C105 (paraphrase-informal): status InsufficientEvidence; missing expected content; expected document not cited — I could not confirm the specific phone number or email addre…
