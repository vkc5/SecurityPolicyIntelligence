# Hybrid AI — manual acceptance tests

Prerequisites: migration `HybridAiProviders` applied (see the handover), API and Web running, Ollama running, at least
one indexed **fictional** document, one administrator and one employee account. Tests marked **(paid)** send real
DeepSeek requests and spend credit: run them only after you have configured the key and decided to spend it.

| # | Test | Steps | Expected |
| --- | --- | --- | --- |
| H1 | Default is Local | Administration → AI provider settings | Mode **Local mode**, active provider "Local AI — Gemma 4", embeddings `bge-m3` "Always local", API key Configured/Not configured, budget 5.00 USD. |
| H2 | Local makes no external requests | In Local mode ask the assistant a question; open External AI usage | Answer labelled "Local AI — Gemma 4"; usage shows **0 requests**; no Hybrid notice in the assistant. |
| H3 | Key never shown | View page source of the settings page; check browser dev tools network responses for `/Admin/AiProvider` | The key appears nowhere; only "Configured" / "Not configured". |
| H4 | Activation without key is refused | Without a key, choose Hybrid AI and save | Error "Hybrid AI cannot be activated: the DeepSeek API key is not configured…"; mode stays Local; audit log shows `ai.provider_settings.rejected`. |
| H5 | Free connection test | With the key configured: Test DeepSeek (without the test prompt box) | Reachable, authenticated, model available, balance sufficient and the account balance; usage still 0 requests (free endpoints). |
| H6 | Invalid key | Temporarily set a wrong key, restart API, Test DeepSeek; try to activate Hybrid | "DeepSeek rejected the API key"; activation refused; previous mode kept. Restore the correct key. |
| H7 | Validation | Save timeout 5, or thinking on with 1,024 output tokens, or off-peak price above peak | Error shown, nothing saved (settings version unchanged). |
| H8 | Concurrent edit | Open settings in two tabs, save in tab 1, then save in tab 2 | Tab 2: "Another administrator changed the AI settings…"; tab 1's values kept. |
| H9 | **(paid)** Test prompt | Test DeepSeek with "Also send one tiny test prompt" | Test prompt cost shown (< 0.001 USD); usage shows 1 request, operation ConnectionTest. |
| H10 | **(paid)** Activate Hybrid | Choose Hybrid AI, save | Success message; mode Hybrid; audit `ai.mode.changed` (Local → Hybrid) and `ai.provider_settings.changed`. |
| H11 | **(paid)** Hybrid answer | As the employee ask a question answered by an indexed fictional document | Hybrid notice above the assistant; answer with citations labelled "Hybrid AI — DeepSeek Flash"; sources open; usage shows QueryUnderstanding + AnswerGeneration requests with tokens and estimated cost. |
| H12 | **(paid)** Authorization unchanged | Ask (as an employee without access) about a Restricted fictional document | Insufficient evidence; no title or content of the restricted document anywhere in the answer. |
| H13 | **(paid)** Arabic | Ask an Arabic question in Hybrid mode | Arabic answer or the Arabic insufficient-evidence text; citations as in Local mode. |
| H14 | Back to Local | Choose Local AI, save, ask again in the same conversation | New answer labelled "Local AI — Gemma 4"; the earlier answer keeps "Hybrid AI — DeepSeek Flash"; usage count does not grow. |
| H15 | Budget | Set the spending limit to 0, mode Hybrid, ask a question | "The AI assistant has reached its usage limit…"; usage count does not grow (nothing sent). Restore the limit. |
| H16 | Fallback off/on | Hybrid with an invalid key (or Ollama-only network): ask with fallback off, then on | Off: unavailable message. On: answer labelled "Local AI — Gemma 4 (local fallback)". |
| H17 | Evaluation estimate | AI evaluation → a dataset → Run… → provider DeepSeek | Upper-bound estimate, remaining budget, confirmation checkbox required; Start disabled when over budget or without key. Choosing "Local AI" shows no cost. |
| H18 | **(paid, small)** Evaluation run | Start a DeepSeek run on a 1–3 question fictional dataset with confirmation | Global mode unchanged; run shows provider, external cost, requests and the upper bound; usage dashboard lists the run. |
| H19 | Usage dashboard | External AI usage with a date range | Totals, cache-hit rate, budget, per day (bar per day), per operation, per model, per evaluation run; no questions, answers or user names. |
| H20 | Employee access | As the employee open `/Admin/AiProvider` | Access denied. |
| H21 | Responsive | Settings and usage pages at 375 px, 768 px and desktop widths | No horizontal page scrolling; tables scroll inside their cards. |
