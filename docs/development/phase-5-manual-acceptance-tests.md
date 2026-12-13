# Phase 5 manual acceptance tests

For the owner (or a tester the owner appoints). **None of these tests has been executed manually by the developer**;
the "Actual result" and "Observations" columns are empty on purpose. Automated test results are recorded in
`phase-5-progress.md`; they do not replace this acceptance.

## How to use

* Environment: the development setup in `setup.md`, with migration `Phase5SecurityAndFeatures` applied by the owner
  (handover, section 5), API on https://localhost:7002 and Web on https://localhost:7001, `Email__Enabled=false` unless a
  test says otherwise. Use **only fictional or approved public documents** (for example the fictional documents in
  `tests/Shared/TestDocuments.cs` exported as files, or public NIST publications).
* Accounts: **ADM** = administrator; **EMP1**, **EMP2** = employees (invite them under Administration → Users).
* Documents used repeatedly (create them in a category "Phase 5 acceptance"):
  * **D-INT** "Fictional Password Standard" (Internal), version 1 says "at least 12 characters", version 2 says
    "at least 14 characters" and adds a paragraph on passkeys.
  * **D-RES** "Fictional Board Plan" (Restricted), no grants, contains the word "zephyrine".
  * **D-INT2** "Fictional Zephyrine Handling" (Internal), contains "zephyrine".
* An authenticator app on a phone (any TOTP app, e.g. Microsoft Authenticator, Google Authenticator, Aegis).
* Priority: **H** must pass for acceptance, **M** should pass, **L** nice to have.
* Record **Pass/Fail** in "Actual result" with date and initials; describe deviations in "Observations".

## 5.12 Two-factor authentication

| ID | Feature | Role | Preconditions | Data | Steps | Expected result | Pass/fail criteria | Pri | Actual result | Observations |
| --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- |
| P5-MFA-01 | Setup | EMP1 | MFA off | Current password | My profile → Security → Set up; enter password; scan QR; enter the current code | Ten recovery codes are shown once; status "On" | QR shown without external requests (browser dev tools → Network shows no third-party host); codes shown once; status On | H | | |
| P5-MFA-02 | Setup – wrong code | EMP1 | Setup started | Code 000000 | Enter a wrong code | Error, MFA stays off | Status still Off; password-only sign-in still works | H | | |
| P5-MFA-03 | Sign-in with code | EMP1 | MFA on | Code from app | Sign out; sign in with password | A second page asks for the code; after a correct code the dashboard opens | No dashboard access before the code (open /Dashboard in the same tab → sign-in page) | H | | |
| P5-MFA-04 | Replay | EMP1 | MFA on | Same code twice | Sign in with a code; sign out; immediately sign in again with the same code | Second use refused | "The authentication code is incorrect" | H | | |
| P5-MFA-05 | Recovery code | EMP1 | MFA on | One recovery code | Sign in with a recovery code instead of the code; repeat with the same recovery code | First works, second refused; Security page shows 9 remaining | Single use | H | | |
| P5-MFA-06 | Challenge expiry | EMP1 | MFA on | — | Enter password, wait 6 minutes, enter a valid code | "The sign-in attempt has expired" | No session issued | M | | |
| P5-MFA-07 | Wrong codes lock | EMP1 | MFA on | — | Enter a wrong code 5 times | Attempt ends; account locked for 15 minutes | Correct code refused during lockout | M | | |
| P5-MFA-08 | New recovery codes | EMP1 | MFA on | Password + code | Security → New recovery codes | New codes shown once; old codes no longer work | Old code refused at sign-in | M | | |
| P5-MFA-09 | Turn off | EMP1 | MFA on | Password + code | Security → Turn off | MFA off; next sign-in password only; other sessions signed out | Second browser session ends | H | | |
| P5-MFA-10 | Admin view | ADM | EMP1 MFA on | — | Administration → Users → EMP1 | Shows "Two-factor: On"; no key, QR or codes anywhere | Page source contains no key/codes | H | | |
| P5-MFA-11 | Admin reset | ADM | EMP1 MFA on | ADM password, reason | Reset two-factor authentication | EMP1 signed out, MFA off, EMP1 gets a Security notification; audit log entry `auth.mfa.reset_by_administrator` | All four | H | | |
| P5-MFA-12 | Reset needs admin password | ADM | EMP1 MFA on | Wrong password | Reset with a wrong password | Refused, nothing changes | MFA still on | M | | |
| P5-MFA-13 | Password reset keeps MFA | EMP1 | MFA on, e-mail configured (test mailbox) | — | Forgot password → reset → sign in | Code still required | Second step appears | M | | |
| P5-MFA-14 | Audit hygiene | ADM | Tests above done | — | Administration → Audit log, filter `auth.mfa` | Events present; no codes, keys or recovery codes in any detail | Visual check of details | H | | |
| P5-MFA-15 | Optional | EMP2 | MFA never set up | — | Sign in | Password only, as before | No MFA prompt | H | | |

## 5.2 Security hardening

| ID | Feature | Role | Preconditions | Data | Steps | Expected result | Pass/fail criteria | Pri | Actual result | Observations |
| --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- |
| P5-SEC-01 | Headers | any | Signed in | — | Browser dev tools → any page → response headers | CSP, X-Content-Type-Options, Referrer-Policy, X-Frame-Options, Permissions-Policy, Cross-Origin-Opener-Policy, Cross-Origin-Resource-Policy present | All present | M | | |
| P5-SEC-02 | Body limit | ADM | API running | 2 MB JSON | `Invoke-WebRequest` a 2 MB JSON body to `https://localhost:7002/api/v1/auth/login` | 413 (or 400), request not processed | Not 200 | M | | |
| P5-SEC-03 | Upload still works | ADM | — | Fictional PDF > 1 MB | Upload a document | Created | Upload succeeds | H | | |
| P5-SEC-04 | Scan status | ADM | Scanning disabled (default) | — | Check that no page claims documents are malware-scanned | Documentation states "not scanned" | No claim of scanning in UI | H | | |
| P5-SEC-05 | Rate limit search | EMP1 | — | — | Run more than 30 searches within a minute | "Too many requests" message, recovers after a minute | Limit applies | L | | |
| P5-SEC-06 | Access denied pages | EMP1 | — | — | Open /Admin/Evaluation and /Admin/Users directly | Access denied | No admin data shown | H | | |

## 5.5 Version comparison

| ID | Feature | Role | Preconditions | Data | Steps | Expected result | Pass/fail criteria | Pri | Actual result | Observations |
| --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- |
| P5-CMP-01 | Compare | ADM | D-INT v1, v2 processed | — | Document → Compare versions → v1 vs v2 | "12" removed and "14" added in a modified row; passkeys paragraph added; statistics shown | Changes correct and labelled with text (not colour only) | H | | |
| P5-CMP-02 | Navigation | ADM | P5-CMP-01 | — | Use next/previous change; switch to "Changes only" | Jumps between numbered changes; unchanged text collapsed | Works with keyboard too | M | | |
| P5-CMP-03 | Identical | ADM | Upload the same file as a new version | — | Compare the two identical versions | "Identical" notice, no changes | No false changes | M | | |
| P5-CMP-04 | Download level | EMP1 | D-RES with two versions; EMP1 granted **View** | — | Open the document; try /Compare?id=… | No Compare button; direct URL shows "not found" | Not available below Download | H | | |
| P5-CMP-05 | No access | EMP2 | D-RES, no grant | — | Open /Compare?id=<D-RES id> | Not found (no title shown) | Nothing revealed | H | | |
| P5-CMP-06 | OCR warning | ADM | A scanned PDF with two versions | — | Compare | OCR warning shown | Warning visible | M | | |
| P5-CMP-07 | Arabic | ADM | Arabic fictional document with two versions | — | Compare | Arabic text right-to-left, changed words marked | Readable, correct direction | M | | |
| P5-CMP-08 | AI summary | ADM | AI enabled | — | Compare v1/v2 → Generate summary | Statements each referencing change numbers; "AI-generated, may be wrong" notice | Every statement references existing change numbers; no content from other documents | M | | |
| P5-CMP-09 | Summary not in RAG | EMP1 | P5-CMP-08 done | — | Ask the assistant "What did the previous version require?" | Assistant answers from the current version only or says evidence is insufficient | No citation of version 1 | H | | |
| P5-CMP-10 | Archived | EMP1 | Archive D-INT | — | Try to compare | Not found for employees; administrators can still compare | As described | M | | |

## 5.7 Advanced search

| ID | Feature | Role | Preconditions | Data | Steps | Expected result | Pass/fail criteria | Pri | Actual result | Observations |
| --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- |
| P5-SRC-01 | Permissions | EMP1 | D-RES, D-INT2 indexed | "zephyrine" | Search in each mode | Only D-INT2; count 1 | D-RES title, snippet or count never shown | H | | |
| P5-SRC-02 | Admin | ADM | Same | "zephyrine" | Search | Both documents; processing status column | 2 results | H | | |
| P5-SRC-03 | Highlighting | EMP1 | — | "password" | Keyword search | Snippets with highlighted words and page/section | Highlights correct, no HTML injection | M | | |
| P5-SRC-04 | Filters | EMP1 | — | Category, format, language, dates, identifier | Combine filters | Results respect every filter; paging works | Correct subset | M | | |
| P5-SRC-05 | Admin-only filter | EMP1 | — | — | Add `&processing=failed` to the URL | Validation message | Refused | M | | |
| P5-SRC-06 | Semantic | EMP1 | AI on, documents indexed | "how long must passwords be" | Semantic mode | D-INT near the top; no score shown | No percentages/scores | M | | |
| P5-SRC-07 | Fallback | EMP1 | Stop Ollama | — | Semantic search | Falls back to keyword with a notice | Notice visible | L | | |
| P5-SRC-08 | Arabic | EMP1 | Arabic fictional document | Arabic word | Keyword search | Arabic results, RTL snippet | Found | M | | |

## 5.11 Notifications

| ID | Feature | Role | Preconditions | Data | Steps | Expected result | Pass/fail criteria | Pri | Actual result | Observations |
| --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- |
| P5-NOT-01 | New documents | EMP1 | — | 2 Internal uploads by ADM | Check the bell | One "New documents" notification with count 2 | Aggregated | M | | |
| P5-NOT-02 | Restricted | EMP1 | — | Restricted upload by ADM | Check the bell | No notification about it | Nothing about D-RES | H | | |
| P5-NOT-03 | Access granted | EMP1 | — | Grant View on D-RES | Check | "Access granted" with the title; opens the document | Works | M | | |
| P5-NOT-04 | Revoked | EMP1 | P5-NOT-03 | Revoke the grant | Open the notification | Notification gone / not found | No title shown after revocation | H | | |
| P5-NOT-05 | Security | EMP1 | — | Turn MFA on | Check | Security notification, cannot be switched off | Preference shows "always on" | M | | |
| P5-NOT-06 | Operations | ADM | A failing document (e.g. corrupt fictional PDF) | — | Upload | Operations notification for administrators only | EMP1 sees nothing | M | | |
| P5-NOT-07 | Preferences | EMP1 | — | Documents in-app off | Upload as ADM | No notification | Preference respected | L | | |
| P5-NOT-08 | E-mail content | EMP1 | Test mailbox, e-mail on | — | Trigger a Security event | E-mail without document titles or content | Fixed text only | M | | |

## 5.10 / 5.9 Dashboards and bookmarks

| ID | Feature | Role | Preconditions | Data | Steps | Expected result | Pass/fail criteria | Pri | Actual result | Observations |
| --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- |
| P5-DSH-01 | Bookmark | EMP1 | — | D-INT | Save; open Saved documents | Listed | Works | M | | |
| P5-DSH-02 | Bookmark no access | EMP2 | — | D-RES id | `PUT /api/v1/documents/<id>/bookmark` (or URL manipulation) | Not found | No bookmark | H | | |
| P5-DSH-03 | Bookmark archived | EMP1 | P5-DSH-01 | Archive D-INT | Open Saved documents | Not listed; returns after restore | Correct | M | | |
| P5-DSH-04 | Employee dashboard | EMP1 | — | — | Open Dashboard | Counts, recent documents, categories, conversations, bookmarks, notifications | Nothing restricted shown | H | | |
| P5-DSH-05 | Admin dashboard | ADM | — | — | Open Dashboard | Documents and versions shown separately; MFA users; OCR/indexing; AI; evaluation; security events | Figures match the admin pages | M | | |
| P5-DSH-06 | Links | ADM | — | — | Click each dashboard link | Opens the detailed page | No broken links | L | | |

## 5.8 AI evaluation

| ID | Feature | Role | Preconditions | Data | Steps | Expected result | Pass/fail criteria | Pri | Actual result | Observations |
| --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- |
| P5-EVA-01 | Create dataset | ADM | Fictional/NIST documents indexed | 5 questions (JSON format on the page), Regression | Administration → AI evaluation → New dataset | Dataset v1 created; expected documents resolved | Created | H | | |
| P5-EVA-02 | Contamination | ADM | P5-EVA-01 | Same question in an Acceptance dataset | Create | Refused with contamination message | Refused | H | | |
| P5-EVA-03 | Run | ADM | AI on | — | Start run; watch progress | Progress bar advances; run completes; model, embedding space, pipeline, configuration recorded | All recorded | H | | |
| P5-EVA-04 | Metrics | ADM | P5-EVA-03 | — | Read metrics | Each metric shows definition, numerator/denominator; "n/a" where the denominator is 0 | No 0 % for empty denominators | H | | |
| P5-EVA-05 | Cancel | ADM | Large dataset | — | Start then cancel | Stops after the current question | Status Cancelled | M | | |
| P5-EVA-06 | Human review | ADM | P5-EVA-03 | — | Mark a result Incorrect with a note | Human verdict saved; automated verdict unchanged; human metrics update | Separate | H | | |
| P5-EVA-07 | Compare runs | ADM | Two runs of v1, one of another dataset | — | Compare | Same dataset: deltas; different dataset: "not comparable", no deltas | As described | M | | |
| P5-EVA-08 | CSV | ADM | Dataset with a question starting with "=" | — | Export results CSV, open in Excel | The cell shows text starting with an apostrophe; no formula executed | No formula | H | | |
| P5-EVA-09 | Analytics privacy | ADM | Employees used the assistant | — | Open Analytics and export CSV | Counts only; no questions, answers or names | Nothing personal | H | | |
| P5-EVA-10 | Employee access | EMP1 | — | — | Open /Admin/Evaluation | Access denied | Denied | H | | |

## Regression (earlier phases)

| ID | Feature | Role | Preconditions | Data | Steps | Expected result | Pass/fail criteria | Pri | Actual result | Observations |
| --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- |
| P5-REG-01 | Assistant | EMP1 | Documents indexed | Phase 4 acceptance questions (sample of 10) | Ask | Behaviour as in Phase 4 (citations, insufficient-evidence replies) | No regression | H | | |
| P5-REG-02 | Upload/processing | ADM | — | Fictional DOCX and PDF | Upload | Processed and indexed | Works | H | | |
| P5-REG-03 | Arabic | EMP1 | Arabic fictional document | — | Ask in Arabic | Arabic reply, RTL rendering (no optimisation expected) | Arabic support preserved | M | | |

The Phase 4 manual acceptance tests (`phase-4-manual-acceptance-tests.md`) are still open and are **not** replaced by
this guide.
