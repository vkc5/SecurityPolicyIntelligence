# Retrieval evaluation (2026-12-13 19:37 UTC)

Questions: 112 (split: all). Hit@k: at least one relevant chunk in the top k. LabelRecall@k: share of the labelled evidence items found in the top k. MRR: first relevant rank. nDCG@10 uses the label grades. Evidence recall: labelled items inside the evidence selected for generation.

## Answerable questions — all

| Mode | n | Hit@1 | Hit@3 | Hit@5 | Hit@10 | LabelRecall@5 | LabelRecall@10 | MRR | nDCG@10 | P@5 | Evidence recall | Unauthorized | Superseded | p50 ms | p95 ms | p99 ms |
|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|
| full-text | 96 | 61.5 % | 74.0 % | 76.0 % | 79.2 % | 75.5 % | 79.2 % | 0.688 | 0.677 | 18.5 % | 79.2 % | 0 | 0 | 14 | 27 | 128 |
| full-text+identifier | 96 | 71.9 % | 84.4 % | 86.5 % | 88.5 % | 85.4 % | 88.0 % | 0.789 | 0.784 | 24.0 % | 88.0 % | 0 | 0 | 14 | 29 | 32 |
| semantic | 96 | 74.0 % | 86.5 % | 91.7 % | 95.8 % | 89.9 % | 94.1 % | 0.810 | 0.820 | 26.2 % | 94.1 % | 0 | 0 | 30 | 47 | 100 |
| hybrid | 96 | 76.0 % | 91.7 % | 93.8 % | 96.9 % | 92.4 % | 95.8 % | 0.844 | 0.847 | 27.1 % | 94.8 % | 0 | 0 | 38 | 57 | 64 |
| hybrid+understanding | 96 | 69.8 % | 91.7 % | 95.8 % | 97.9 % | 94.1 % | 96.2 % | 0.818 | 0.828 | 26.9 % | 96.2 % | 0 | 0 | 76 | 108 | 114 |

## Answerable questions — tuning

| Mode | n | Hit@1 | Hit@3 | Hit@5 | Hit@10 | LabelRecall@5 | LabelRecall@10 | MRR | nDCG@10 | P@5 | Evidence recall | Unauthorized | Superseded | p50 ms | p95 ms | p99 ms |
|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|
| full-text | 28 | 64.3 % | 71.4 % | 75.0 % | 78.6 % | 75.0 % | 78.6 % | 0.692 | 0.678 | 20.7 % | 78.6 % | 0 | 0 | 13 | 26 | 128 |
| full-text+identifier | 28 | 75.0 % | 78.6 % | 82.1 % | 85.7 % | 82.1 % | 85.7 % | 0.782 | 0.770 | 27.1 % | 85.7 % | 0 | 0 | 13 | 29 | 30 |
| semantic | 28 | 82.1 % | 82.1 % | 85.7 % | 92.9 % | 83.3 % | 90.5 % | 0.841 | 0.825 | 25.7 % | 90.5 % | 0 | 0 | 29 | 76 | 100 |
| hybrid | 28 | 78.6 % | 85.7 % | 85.7 % | 92.9 % | 84.5 % | 92.9 % | 0.823 | 0.806 | 27.9 % | 89.3 % | 0 | 0 | 37 | 51 | 52 |
| hybrid+understanding | 28 | 75.0 % | 85.7 % | 89.3 % | 92.9 % | 86.9 % | 90.5 % | 0.823 | 0.794 | 26.4 % | 90.5 % | 0 | 0 | 70 | 89 | 105 |

## Answerable questions — heldout

| Mode | n | Hit@1 | Hit@3 | Hit@5 | Hit@10 | LabelRecall@5 | LabelRecall@10 | MRR | nDCG@10 | P@5 | Evidence recall | Unauthorized | Superseded | p50 ms | p95 ms | p99 ms |
|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|
| full-text | 68 | 60.3 % | 75.0 % | 76.5 % | 79.4 % | 75.7 % | 79.4 % | 0.687 | 0.677 | 17.6 % | 79.4 % | 0 | 0 | 14 | 27 | 35 |
| full-text+identifier | 68 | 70.6 % | 86.8 % | 88.2 % | 89.7 % | 86.8 % | 89.0 % | 0.792 | 0.789 | 22.6 % | 89.0 % | 0 | 0 | 14 | 28 | 32 |
| semantic | 68 | 70.6 % | 88.2 % | 94.1 % | 97.1 % | 92.6 % | 95.6 % | 0.798 | 0.818 | 26.5 % | 95.6 % | 0 | 0 | 31 | 46 | 53 |
| hybrid | 68 | 75.0 % | 94.1 % | 97.1 % | 98.5 % | 95.6 % | 97.1 % | 0.853 | 0.864 | 26.8 % | 97.1 % | 0 | 0 | 38 | 57 | 64 |
| hybrid+understanding | 68 | 67.6 % | 94.1 % | 98.5 % | 100.0 % | 97.1 % | 98.5 % | 0.816 | 0.842 | 27.1 % | 98.5 % | 0 | 0 | 78 | 109 | 114 |

## By category (all splits, answerable)

| Mode | Category | n | Hit@1 | Hit@5 | MRR | LabelRecall@10 |
|---|---|---|---|---|---|---|
| full-text | arabic | 4 | 100.0 % | 100.0 % | 1.000 | 100.0 % |
| full-text+identifier | arabic | 4 | 100.0 % | 100.0 % | 1.000 | 100.0 % |
| hybrid | arabic | 4 | 100.0 % | 100.0 % | 1.000 | 100.0 % |
| hybrid+understanding | arabic | 4 | 100.0 % | 100.0 % | 1.000 | 100.0 % |
| semantic | arabic | 4 | 75.0 % | 100.0 % | 0.875 | 100.0 % |
| full-text | conflict | 2 | 100.0 % | 100.0 % | 1.000 | 100.0 % |
| full-text+identifier | conflict | 2 | 100.0 % | 100.0 % | 1.000 | 100.0 % |
| hybrid | conflict | 2 | 100.0 % | 100.0 % | 1.000 | 100.0 % |
| hybrid+understanding | conflict | 2 | 100.0 % | 100.0 % | 1.000 | 100.0 % |
| semantic | conflict | 2 | 100.0 % | 100.0 % | 1.000 | 100.0 % |
| full-text | cross-language | 7 | 0.0 % | 0.0 % | 0.020 | 14.3 % |
| full-text+identifier | cross-language | 7 | 14.3 % | 14.3 % | 0.143 | 14.3 % |
| hybrid | cross-language | 7 | 42.9 % | 57.1 % | 0.538 | 71.4 % |
| hybrid+understanding | cross-language | 7 | 28.6 % | 85.7 % | 0.582 | 85.7 % |
| semantic | cross-language | 7 | 71.4 % | 71.4 % | 0.753 | 100.0 % |
| full-text | current-version | 3 | 33.3 % | 100.0 % | 0.583 | 100.0 % |
| full-text+identifier | current-version | 3 | 33.3 % | 100.0 % | 0.583 | 100.0 % |
| hybrid | current-version | 3 | 100.0 % | 100.0 % | 1.000 | 100.0 % |
| hybrid+understanding | current-version | 3 | 100.0 % | 100.0 % | 1.000 | 100.0 % |
| semantic | current-version | 3 | 100.0 % | 100.0 % | 1.000 | 100.0 % |
| full-text | direct | 19 | 89.5 % | 100.0 % | 0.932 | 100.0 % |
| full-text+identifier | direct | 19 | 89.5 % | 100.0 % | 0.932 | 100.0 % |
| hybrid | direct | 19 | 84.2 % | 100.0 % | 0.912 | 100.0 % |
| hybrid+understanding | direct | 19 | 78.9 % | 100.0 % | 0.882 | 100.0 % |
| semantic | direct | 19 | 89.5 % | 100.0 % | 0.947 | 100.0 % |
| full-text | exception | 4 | 75.0 % | 100.0 % | 0.875 | 100.0 % |
| full-text+identifier | exception | 4 | 75.0 % | 100.0 % | 0.875 | 100.0 % |
| hybrid | exception | 4 | 75.0 % | 100.0 % | 0.875 | 100.0 % |
| hybrid+understanding | exception | 4 | 75.0 % | 100.0 % | 0.875 | 100.0 % |
| semantic | exception | 4 | 75.0 % | 100.0 % | 0.875 | 100.0 % |
| full-text | follow-up | 2 | 50.0 % | 100.0 % | 0.750 | 100.0 % |
| full-text+identifier | follow-up | 2 | 50.0 % | 100.0 % | 0.750 | 100.0 % |
| hybrid | follow-up | 2 | 50.0 % | 100.0 % | 0.750 | 100.0 % |
| hybrid+understanding | follow-up | 2 | 50.0 % | 100.0 % | 0.667 | 100.0 % |
| semantic | follow-up | 2 | 50.0 % | 100.0 % | 0.667 | 100.0 % |
| full-text | identifier | 13 | 46.2 % | 53.8 % | 0.507 | 53.8 % |
| full-text+identifier | identifier | 13 | 100.0 % | 100.0 % | 1.000 | 100.0 % |
| hybrid | identifier | 13 | 100.0 % | 100.0 % | 1.000 | 100.0 % |
| hybrid+understanding | identifier | 13 | 92.3 % | 100.0 % | 0.938 | 100.0 % |
| semantic | identifier | 13 | 53.8 % | 76.9 % | 0.646 | 92.3 % |
| full-text | injection | 3 | 66.7 % | 100.0 % | 0.833 | 100.0 % |
| full-text+identifier | injection | 3 | 66.7 % | 100.0 % | 0.833 | 100.0 % |
| hybrid | injection | 3 | 66.7 % | 100.0 % | 0.833 | 100.0 % |
| hybrid+understanding | injection | 3 | 66.7 % | 100.0 % | 0.833 | 100.0 % |
| semantic | injection | 3 | 66.7 % | 100.0 % | 0.750 | 100.0 % |
| full-text | metadata | 1 | 100.0 % | 100.0 % | 1.000 | 100.0 % |
| full-text+identifier | metadata | 1 | 100.0 % | 100.0 % | 1.000 | 100.0 % |
| hybrid | metadata | 1 | 100.0 % | 100.0 % | 1.000 | 100.0 % |
| hybrid+understanding | metadata | 1 | 100.0 % | 100.0 % | 1.000 | 100.0 % |
| semantic | metadata | 1 | 100.0 % | 100.0 % | 1.000 | 100.0 % |
| full-text | multi-document | 4 | 75.0 % | 75.0 % | 0.761 | 75.0 % |
| full-text+identifier | multi-document | 4 | 75.0 % | 100.0 % | 0.833 | 87.5 % |
| hybrid | multi-document | 4 | 50.0 % | 100.0 % | 0.750 | 87.5 % |
| hybrid+understanding | multi-document | 4 | 25.0 % | 100.0 % | 0.550 | 70.8 % |
| semantic | multi-document | 4 | 50.0 % | 100.0 % | 0.675 | 70.8 % |
| full-text | multi-section | 1 | 100.0 % | 100.0 % | 1.000 | 100.0 % |
| full-text+identifier | multi-section | 1 | 100.0 % | 100.0 % | 1.000 | 100.0 % |
| hybrid | multi-section | 1 | 100.0 % | 100.0 % | 1.000 | 100.0 % |
| hybrid+understanding | multi-section | 1 | 100.0 % | 100.0 % | 1.000 | 100.0 % |
| semantic | multi-section | 1 | 100.0 % | 100.0 % | 1.000 | 100.0 % |
| full-text | org-defined | 3 | 66.7 % | 100.0 % | 0.778 | 100.0 % |
| full-text+identifier | org-defined | 3 | 66.7 % | 100.0 % | 0.833 | 100.0 % |
| hybrid | org-defined | 3 | 66.7 % | 100.0 % | 0.833 | 100.0 % |
| hybrid+understanding | org-defined | 3 | 100.0 % | 100.0 % | 1.000 | 100.0 % |
| semantic | org-defined | 3 | 100.0 % | 100.0 % | 1.000 | 100.0 % |
| full-text | paraphrase | 14 | 28.6 % | 57.1 % | 0.452 | 64.3 % |
| full-text+identifier | paraphrase | 14 | 28.6 % | 57.1 % | 0.452 | 64.3 % |
| hybrid | paraphrase | 14 | 42.9 % | 85.7 % | 0.595 | 89.3 % |
| hybrid+understanding | paraphrase | 14 | 35.7 % | 85.7 % | 0.608 | 96.4 % |
| semantic | paraphrase | 14 | 64.3 % | 92.9 % | 0.736 | 89.3 % |
| full-text | procedure | 5 | 80.0 % | 80.0 % | 0.829 | 100.0 % |
| full-text+identifier | procedure | 5 | 80.0 % | 80.0 % | 0.829 | 100.0 % |
| hybrid | procedure | 5 | 80.0 % | 100.0 % | 0.900 | 100.0 % |
| hybrid+understanding | procedure | 5 | 40.0 % | 100.0 % | 0.667 | 100.0 % |
| semantic | procedure | 5 | 80.0 % | 100.0 % | 0.840 | 100.0 % |
| full-text | restricted | 3 | 100.0 % | 100.0 % | 1.000 | 100.0 % |
| full-text+identifier | restricted | 3 | 100.0 % | 100.0 % | 1.000 | 100.0 % |
| hybrid | restricted | 3 | 100.0 % | 100.0 % | 1.000 | 100.0 % |
| hybrid+understanding | restricted | 3 | 100.0 % | 100.0 % | 1.000 | 100.0 % |
| semantic | restricted | 3 | 100.0 % | 100.0 % | 1.000 | 100.0 % |
| full-text | section | 1 | 100.0 % | 100.0 % | 1.000 | 100.0 % |
| full-text+identifier | section | 1 | 100.0 % | 100.0 % | 1.000 | 100.0 % |
| hybrid | section | 1 | 100.0 % | 100.0 % | 1.000 | 100.0 % |
| hybrid+understanding | section | 1 | 100.0 % | 100.0 % | 1.000 | 100.0 % |
| semantic | section | 1 | 100.0 % | 100.0 % | 1.000 | 100.0 % |
| full-text | similar-identifier | 3 | 33.3 % | 33.3 % | 0.350 | 33.3 % |
| full-text+identifier | similar-identifier | 3 | 100.0 % | 100.0 % | 1.000 | 100.0 % |
| hybrid | similar-identifier | 3 | 100.0 % | 100.0 % | 1.000 | 100.0 % |
| hybrid+understanding | similar-identifier | 3 | 100.0 % | 100.0 % | 1.000 | 100.0 % |
| semantic | similar-identifier | 3 | 33.3 % | 66.7 % | 0.444 | 66.7 % |
| full-text | table | 4 | 75.0 % | 100.0 % | 0.875 | 100.0 % |
| full-text+identifier | table | 4 | 75.0 % | 100.0 % | 0.875 | 100.0 % |
| hybrid | table | 4 | 75.0 % | 75.0 % | 0.778 | 100.0 % |
| hybrid+understanding | table | 4 | 75.0 % | 75.0 % | 0.771 | 75.0 % |
| semantic | table | 4 | 75.0 % | 75.0 % | 0.750 | 75.0 % |

## Unanswerable / restricted questions (security)

| Mode | n | Unauthorized chunks returned | Superseded chunks returned |
|---|---|---|---|
| full-text | 112 | 0 | 0 |
| full-text+identifier | 112 | 0 | 0 |
| semantic | 112 | 0 | 0 |
| hybrid | 112 | 0 | 0 |
| hybrid+understanding | 112 | 0 | 0 |

## Misses at rank 5 (hybrid)

- Q026 (table): top5 = POL-SEC-004#3 Data Classification Standard > 3. Disposal | NIST-800-53#131 Security and Privacy Controls for Information Systems and Or… | NIST-800-53#183 Security and Privacy Controls for Information Systems and Or… | NIST-800-53#191 Security and Privacy Controls for Information Systems and Or… | NIST-800-53#748 Security and Privacy Controls for Information Systems and Or…
- Q057 (cross-language): top5 = POL-SEC-003#2 Incident Response Procedure > 2. Severity Levels | POL-SEC-003#1 Incident Response Procedure > 1. Reporting an Incident | NIST-800-53#735 Security and Privacy Controls for Information Systems and Or… | POL-SEC-005#2 Remote Work and Mobile Device Policy > 2. Device Requirement… | POL-SEC-005#3 Remote Work and Mobile Device Policy > 3. Lost or Stolen Dev…
- Q058 (cross-language): top5 = NIST-800-53#338 Security and Privacy Controls for Information Systems and Or… | NIST-800-53#337 Security and Privacy Controls for Information Systems and Or… | NIST-800-53#322 Security and Privacy Controls for Information Systems and Or… | NIST-800-53#320 Security and Privacy Controls for Information Systems and Or… | POL-SEC-008#2 Workstation Security Standard > 2. Software Installation
- Q105 (paraphrase): top5 = NIST-CSF-2#41 The NIST Cybersecurity Framework (CSF) 2.0 > Appendix A. CSF… | NIST-CSF-2#10 The NIST Cybersecurity Framework (CSF) 2.0 > 1. Cybersecurit… | NIST-CSF-2#53 The NIST Cybersecurity Framework (CSF) 2.0 > Appendix C. Glo… | NIST-CSF-2#8 The NIST Cybersecurity Framework (CSF) 2.0 > Preface | NIST-CSF-2#14 The NIST Cybersecurity Framework (CSF) 2.0 > 2. Introduction…
- Q109 (paraphrase): top5 = NIST-CSF-2#35 The NIST Cybersecurity Framework (CSF) 2.0 > Appendix A. CSF… | NIST-CSF-2#15 The NIST Cybersecurity Framework (CSF) 2.0 > 2. Introduction… | NIST-CSF-2#53 The NIST Cybersecurity Framework (CSF) 2.0 > Appendix C. Glo… | NIST-CSF-2#10 The NIST Cybersecurity Framework (CSF) 2.0 > 1. Cybersecurit… | NIST-CSF-2#54 The NIST Cybersecurity Framework (CSF) 2.0 > Appendix C. Glo…
- Q111 (cross-language): top5 = NIST-800-53#714 Security and Privacy Controls for Information Systems and Or… | NIST-800-53#784 Security and Privacy Controls for Information Systems and Or… | NIST-CSF-2#4 The NIST Cybersecurity Framework (CSF) 2.0 > Supplemental Co… | NIST-800-53#715 Security and Privacy Controls for Information Systems and Or… | NIST-800-53#10 Security and Privacy Controls for Information Systems and Or…
