# Authorization model

Authorization is enforced **in the API**. MVC hides links and pages a user cannot use, but that is presentation
only; every API operation checks the authenticated session itself.

## Layers

1. **Authentication (deny by default).** `RequireAuthenticatedSessionConvention` adds an authenticated-session
   `AuthorizeFilter` to every API controller; only explicitly `[AllowAnonymous]` actions (login, password reset,
   invitation, email confirmation, password policy) and the health endpoints are public. MVC adds a global
   authenticated-user filter; only `AccountController` and `HomeController` are anonymous.
2. **Roles.** Policy `Administrator` (role claim re-read from the database on every API request).
3. **Business rules** in application services (self-modification, last administrator, archived documents).
4. **Document access policy** (`DocumentAccessPolicy`) for every document read path.

Failures: 401 (no or invalid session, ProblemDetails `unauthenticated`), 403 (authenticated but not permitted),
404 for documents the caller may not see (no existence disclosure), 409 for rule conflicts.

## Roles

| Capability | Administrator | Employee |
| --- | :---: | :---: |
| Employee dashboard, own profile, change own password, verify own email | ✓ | ✓ |
| Browse/search authorized documents, view details, download authorized versions | ✓ | ✓ |
| Administrator dashboard | ✓ | — |
| Users: list, search, create/invite, edit names, change role, activate, deactivate, resend invitation, send reset | ✓ | — |
| Categories: create, edit | ✓ | — |
| Documents: upload, edit metadata, upload versions, archive/restore, manage permissions; see archived documents | ✓ | — |
| Audit logs | ✓ | — |
| Document processing: dashboard, details, history, schedule/retry/reprocess/cancel, backfill, extracted-text and chunk previews | ✓ | — |
| Search readiness of a readable document (Indexed / Processing / Not indexed, no diagnostics) | ✓ | ✓ |
| Email diagnostics (Development only by default) | ✓ | — |

Only the two system roles exist (seeded by migration with fixed identifiers). Role names supplied by clients are
validated against `SystemRoles`; unknown roles are rejected, and there is no endpoint to create roles.

Safety rules:
- Administrators cannot change their own role or deactivate themselves (`self_modification`), preventing lock-out.
- Demoting or deactivating the **last active administrator** is refused (`last_administrator`). The check runs inside
  a transaction holding a PostgreSQL advisory lock, so two concurrent requests cannot remove each other.
- Role changes and deactivation rotate the security stamp and revoke sessions (see authentication-flow.md).
- Bootstrap never promotes an existing account and never creates a second administrator.

## Document access policy

Implemented once in `SecurityPolicy.Application/Documents/DocumentAccessPolicy.cs` as both an EF Core query filter
(`FilterReadable`) and a single-document evaluator (`Evaluate`). Levels are ordered `None < View < Download < Manage`;
the highest applicable rule wins.

| Rule | Result |
| --- | --- |
| Administrator | **Manage** on every document, including archived |
| Document archived | **None** for everyone else (hidden from lists, search, counts, details and downloads) |
| Owner of the document | Download |
| Individual user grant | Granted level (View or Download), any classification |
| Classification Public or Internal | Download for every active account |
| Classification Confidential | Denied by default; a **role grant** for one of the caller's roles applies |
| Classification Restricted | Denied by default; **only individual user grants** (and owner/admin) apply; role grants are rejected on creation and ignored if the document is reclassified |

- **View** = metadata and version history. **Download** = View + file content. Grants never confer management rights.
- Where the policy is applied: document list/search, details, versions, current and per-version downloads,
  category list and counts (employees only see categories that contain documents they can read, with readable
  counts), and employee dashboard counts and "recently added".
- IDOR protection: identifiers are random GUIDs, every lookup re-evaluates the policy, a version is only served
  through its own document, and unreadable documents return **404** (not 403). A caller with View access who
  requests a download receives 403 because they already know the document exists.
- Every denial is audited (`document.access.denied`).

### Processing results (Phase 3)

- `api/v1/processing/*` requires the Administrator policy; `ProcessingService` re-checks the role (defence in depth).
- Extracted text, blocks and chunks disclose file content, so every preview additionally requires
  `Evaluate(...) >= Download` (administrators have Manage). A failed check returns 404 and is audited
  (`document.access.denied`, operation `processing.*`). Previews never include storage identifiers or paths.
- Employees: `GET documents/{id}/availability` follows the normal read rule (View or higher, archived hidden → 404,
  audited) and returns only a coarse status and the version number — no counts, failure codes or text.
- The background worker runs as the trusted `system` actor; it never serves content to users.

### Reuse in later phases

Search indexing and RAG retrieval must:
1. resolve the subject with `IAccessSubjectResolver` (never from client input);
2. restrict candidate documents with `DocumentAccessPolicy.FilterReadable` **before** ranking or retrieval — Phase 3
   provides `RetrievalQueries.RetrievableChunks`, which does this and keeps only the active result of each document's
   current version;
3. re-check `Evaluate(...) >= View` (or `Download` for source files) when returning citations.
