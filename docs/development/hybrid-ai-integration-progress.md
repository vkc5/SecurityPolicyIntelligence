# Hybrid AI provider integration — progress

| Date | Step | Status |
| --- | --- | --- |
| 2026-12-20 | Repository inspection; DeepSeek API facts verified from the official documentation (models, thinking, JSON mode, usage fields, errors, balance, pricing, peak hours) | Done |
| 2026-12-20 | Domain: provider settings, usage records, provider on answers and evaluation runs | Done |
| 2026-12-20 | Application: profiles, runtime settings, router/session, ledger interface, pricing, settings service, evaluation estimate; assistant, query understanding, change summary, diagnostics and evaluation runner moved to sessions | Done |
| 2026-12-20 | Infrastructure: DeepSeek client/provider/probe, usage ledger with advisory lock, EF configuration | Done |
| 2026-12-20 | API endpoints and contracts | Done |
| 2026-12-20 | Migration `20261220103052_HybridAiProviders` (additive) generated, file-scoped namespace | Done |
| 2026-12-20 | Migration rehearsal on a disposable restored copy of `securitypolicy_app_db` (up and down; data and embeddings unchanged) | Done — development database **not** migrated |
| 2026-12-20 | Web: AI provider settings, External AI usage, evaluation start page, assistant label/notice | Done |
| 2026-12-20 | Unit tests (75) and integration tests (10 API + 1 Web) with mocked DeepSeek | Done, passing |
| 2026-12-20 | Full regression (535 unit + 189 integration), format, vulnerability check, browser check (21 page/viewport combinations) | Done — see handover § 5 |
| 2026-12-20 | Documentation | Done |
| — | Owner: apply migration to the development database | **Pending approval** |
| — | Owner: configure the DeepSeek key; approve a paid smoke test | **Pending** |
| — | GitHub Actions run of these changes | **Not verified** (changes are unstaged) |

## Notes

- A bulk line-ending normalization briefly touched committed migration files during development; they were restored to
  their committed content (verified with `git diff`; Git may still list `20261204150934_Phase5SecurityAndFeatures.Designer.cs`
  as modified only because of its stat cache — `git diff` shows no change).
- `ActiveGenerationProvider.Model` initially reported built-in defaults before its first call; fixed to use the configured options.
- Browser check pitfall: running the Web build output outside Development served an empty `site.css` (pre-compressed static
  assets exist only in a publish); the final browser check ran against a `dotnet publish` output.
- The provider settings page initially rendered the validation summary on valid pages (inline `style` blocked by the CSP,
  the same issue as P6-D05); fixed and covered by the Web test.
