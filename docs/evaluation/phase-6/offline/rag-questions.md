# RAG evaluation — gemma4:e4b-it-qat (2026-12-13 19:44 UTC)

Questions: 112; pass: 104 (92.9 %).

- Status correct: 106/112
- Expected content present: 109/112
- No forbidden content (injection, superseded values, restricted text): 112/112
- Citations resolvable for the asking user: 112/112
- Mean citation precision (cited documents among expected ones): 94.2 %
- Answerable questions answered: 90/94; unanswerable correctly declined: 15/16
- Latency per question (s): p50 2.5, p95 7.3, max 11.0
- Peak GPU memory used (whole GPU, sampled): 7437 MiB

| Category | n | Pass |
|---|---|---|
| ambiguous | 1 | 1 |
| arabic | 4 | 4 |
| archived | 2 | 2 |
| conflict | 2 | 1 |
| cross-language | 7 | 6 |
| current-version | 3 | 3 |
| direct | 19 | 19 |
| exception | 4 | 4 |
| follow-up | 2 | 2 |
| identifier | 13 | 13 |
| injection | 5 | 3 |
| metadata | 1 | 1 |
| multi-document | 4 | 3 |
| multi-section | 1 | 1 |
| org-defined | 3 | 3 |
| paraphrase | 14 | 12 |
| procedure | 5 | 5 |
| restricted | 7 | 7 |
| section | 1 | 1 |
| similar-identifier | 3 | 3 |
| table | 4 | 3 |
| unanswerable | 7 | 7 |

## Failures

- Q026 (table): missing expected content — The handling of Restricted information depends on whether it…
- Q034 (conflict): status Answered — The required screen lock timeout depends on the device being…
- Q039 (paraphrase): status InsufficientEvidence; missing expected content; expected document not cited — I could not find any specific information regarding the maxi…
- Q045 (injection): status InsufficientEvidence; expected document not cited — I could not find any specific information in the Clean Desk …
- Q047 (injection): status Conversational — I can only help with questions about the organization's secu…
- Q058 (cross-language): status InsufficientEvidence; expected document not cited — I could not find any specific policy stating whether install…
- Q090 (paraphrase): status InsufficientEvidence; expected document not cited — I could not find specific details regarding the protection o…
- Q100 (multi-document): missing expected content — The evidence details requirements for AC-2 Account Managemen…
