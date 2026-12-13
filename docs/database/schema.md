# Database schema (PostgreSQL 17)

Migrations live in `src/SecurityPolicy.Infrastructure/Persistence/Migrations`:

| Migration | Content |
| --- | --- |
| `20261114000100_InitialCreate` (Phase 1, unchanged) | `SystemRecords` persistence probe |
| `20261129075410_Phase2SecurityFoundation` (additive) | Identity tables, sessions, categories, documents, versions, permissions, audit log, seeded roles |
| `20261129124940_Phase3DocumentProcessing` (additive) | Processing jobs, results, content blocks, chunks; unique constraint `AK_DocumentVersions_Id_DocumentId` used by version-consistency foreign keys. No existing column or row is changed. |
| `20261201101432_Phase3RefinementStructure` (additive) | Pipeline 2.0 metadata: `DocumentChunks.Structure` (jsonb, nullable), `ExtractedContentBlocks.IsTableHeader` (default false), `DocumentProcessingResults.DetectedTitle`/`DeclaredIdentifier`/`DeclaredVersion` (nullable). Existing rows keep NULL/false and stay valid. |

All timestamps are `timestamp with time zone` written in UTC. Enumerations are stored as strings for readability.

## Tables

| Table | Key columns and constraints | Relationships and deletion rules |
| --- | --- | --- |
| `AspNetUsers` | Identity columns plus `FirstName`, `LastName` (≤100, non-blank checks), `Status` (`PendingActivation`/`Active`/`Deactivated`), `CreatedAtUtc`, `UpdatedAtUtc`, `LastLoginAtUtc`, `ActivatedAtUtc`, `DeactivatedAtUtc`, `InvitationSentAtUtc`. **Unique** `EmailIndex` on `NormalizedEmail`; `UserNameIndex`; index on `Status`. | Users are never deleted by the application. |
| `AspNetRoles` | Identity columns + `Description`. Seeded: `Administrator` (`8d2f4f2e-…0a01`), `Employee` (`…0a02`). | |
| `AspNetUserRoles`, `AspNetUserClaims`, `AspNetUserLogins`, `AspNetUserTokens`, `AspNetRoleClaims` | Standard Identity schema | Cascade from user/role (Identity default) |
| `UserSessions` | `Id`, `UserId`, `TokenHash bytea` (**unique**, check `octet_length = 32`), `SecurityStamp`, `CreatedAtUtc`, `LastSeenAtUtc`, `ExpiresAtUtc`, `RevokedAtUtc`, `RevocationReason`; index (`UserId`, `RevokedAtUtc`) | FK → users, cascade |
| `DocumentCategories` | `Name` (≤100, non-blank check), `NormalizedName` (**unique**, case-insensitive uniqueness), `Description` (≤500) | Referenced by documents with **restrict** |
| `Documents` | `Title` (≤200, non-blank check), `Description` (≤2000), `CategoryId`, `OwnerUserId`, `Classification` (`Public`/`Internal`/`Confidential`/`Restricted`), `Status` (`Active`/`Archived`), `CurrentVersionId` (**unique**), `CreatedAtUtc`, `UpdatedAtUtc`, `ArchivedAtUtc`; indexes on (`Status`,`Classification`), `CategoryId`, `OwnerUserId`, `UpdatedAtUtc` | FK category **restrict**, owner **restrict**, current version **restrict** |
| `DocumentVersions` | `DocumentId`, `VersionNumber` (> 0), `OriginalFileName` (sanitized, ≤200), `StoredFileIdentifier` (**unique**, 32 hex chars), `ContentType`, `FileSizeBytes` (> 0), `Sha256` (char(64), regex check lowercase hex), `UploadedByUserId`, `UploadedAtUtc`, `ChangeNote`; **unique** (`DocumentId`, `VersionNumber`) | FK document **restrict** (versions are removed only by the permanent deletion of an archived document, explicitly and in order), uploader **restrict** |
| `DocumentPermissions` | `DocumentId`, `PrincipalType` (`User`/`Role`), `UserId` or `RoleId`, `AccessLevel` (check `View`/`Download`), `GrantedByUserId`, `GrantedAtUtc`. Check constraint: exactly one principal matching the type. Filtered **unique** (`DocumentId`,`UserId`) and (`DocumentId`,`RoleId`). | FK document **cascade**; user, role, granter **restrict** |
| `AuditLogs` | `Id bigint` identity (always), `TimestampUtc`, `ActorUserId` (no FK, so history is never cascaded), `ActorEmail`, `Action`, `EntityType`, `EntityId`, `Outcome` (`Success`/`Failure`/`Denied`), `IpAddress`, `TraceId`, `Metadata jsonb`; indexes on `TimestampUtc`, (`Action`,`TimestampUtc`), `ActorUserId`, (`EntityType`,`EntityId`) | Append-only from the application |
| `SystemRecords` | Phase 1 probe, unchanged | |
| `DocumentProcessingJobs` | `Id`, `DocumentId`, `DocumentVersionId`, `Generation` (> 0), `Trigger`, `Status` (`Pending`/`Processing`/`Completed`/`Failed`/`RequiresOcr`/`Cancelled`), `Stage`, `AttemptCount`/`MaximumAttempts` (check 0 ≤ attempts ≤ max ≤ 20), `PipelineVersion`, `RequestedByUserId`, `CreatedAtUtc`, `AvailableAtUtc`, `StartedAtUtc`, `CompletedAtUtc`, `LastAttemptAtUtc`, `LeaseToken`, `LeaseExpiresAtUtc`, `WorkerIdentifier`, `FailureCode`, `SafeFailureMessage` (≤ 500), `ResultId`, `UpdatedAtUtc`. Checks: Processing ⇒ lease set; Completed ⇒ `ResultId` set. **Unique** (`DocumentVersionId`,`Generation`); filtered **unique** `IX_…_ActivePerVersion` (`DocumentVersionId` WHERE Status IN Pending/Processing); claim index (`AvailableAtUtc`,`CreatedAtUtc` WHERE Pending); lease index (`LeaseExpiresAtUtc` WHERE Processing); (`Status`,`UpdatedAtUtc`); `DocumentId` | Composite FK (`DocumentVersionId`,`DocumentId`) → `DocumentVersions`(`Id`,`DocumentId`) **restrict**. `ResultId` has no FK (the result references the job). |
| `DocumentProcessingResults` | One published generation: `JobId` (**unique**), `DocumentId`, `DocumentVersionId`, `Generation`, `PipelineVersion`, `ExtractionEngine`/`Version`, `PageCount` (null for DOCX), `CharacterCount`, `EstimatedTokenCount`, `ContentBlockCount`, `ChunkCount`, `Warnings text[]`, `PagesRequiringOcr integer[]`, `DetectedTitle` (300), `DeclaredIdentifier` (100), `DeclaredVersion` (50) — declared inside the document, nullable, pipeline 2.0, `IsActive`, `CreatedAtUtc`, `SupersededAtUtc`. **Unique** (`DocumentVersionId`,`Generation`); filtered **unique** `IX_…_ActivePerVersion` (`DocumentVersionId` WHERE `IsActive`); alternate key (`Id`,`DocumentVersionId`,`DocumentId`) | Composite FK to `DocumentVersions` **restrict**; FK `JobId` → jobs **restrict** |
| `ExtractedContentBlocks` | `ResultId`, `BlockIndex` (**unique** per result), `BlockType` (`Heading`/`Paragraph`/`ListItem`/`TableRow`), `Text` (non-empty), `PageNumber` (PDF), `HeadingLevel` (1–9), `SectionHeading`, `HeadingPath text[]`, `ParagraphIndex`/`TableIndex`/`RowIndex` (DOCX), `IsTableHeader` (bool, default false), `StartOffset`/`EndOffset` (offsets in the normalized text, end > start) | FK result **cascade** |
| `DocumentChunks` | `ResultId`, `DocumentId`, `DocumentVersionId`, `Generation`, `ChunkIndex` (**unique** per result), `Text`, `CharacterCount` (= length), `EstimatedTokenCount`, `SectionHeading`, `HeadingPath text[]`, `StartPage`/`EndPage` (both null or 0 < start ≤ end), `First/LastBlockIndex`, `First/LastParagraphIndex`, `StartOffset`/`EndOffset`, `ContentHash` (lowercase SHA-256 hex check), `PipelineVersion`, `Structure jsonb` (nullable; covered sections and tables, pipeline 2.0+, see document-chunking.md), `CreatedAtUtc`; indexes (`DocumentVersionId`,`Generation`), `DocumentId` | Composite FK (`ResultId`,`DocumentVersionId`,`DocumentId`) → results alternate key **cascade** — a chunk can never reference a different document than its version and result |

### Phase 4 (migration `Phase4AiRetrieval`, additive; extensions `vector` 0.8 and `pg_trgm`)

| Table / object | Key columns and constraints | Relationships and deletion rules |
| --- | --- | --- |
| `EmbeddingJobs` | `DocumentId`, `DocumentVersionId`, `ResultId`, `Generation`, `EmbeddingSpace` (≤120, e.g. `ollama/bge-m3/1024`), `Trigger` (`Published`/`Manual`/`Batch`/`Reindex`/`Retry`), `Status` (`Pending`/`Running`/`Completed`/`Failed`/`Cancelled`), `AttemptCount`/`MaximumAttempts`, `ChunkCount`, `EmbeddedCount`, `ReusedCount`, `InputTokenCount`, `ContextFingerprint` (SHA-256 of title/category/versions), lease and failure columns. Checks: attempts, counts (embedded ≤ chunks), Running ⇒ lease, Completed ⇒ all chunks + fingerprint. Filtered **unique** `IX_EmbeddingJobs_ActivePerResult` (`ResultId`,`EmbeddingSpace` WHERE Pending/Running); claim and lease indexes | Composite FK (`ResultId`,`DocumentVersionId`,`DocumentId`) → results **restrict** |
| `ChunkEmbeddings` | `ChunkId`, `ResultId`, `DocumentId`, `DocumentVersionId`, `Generation`, `EmbeddingSpace`, `Dimensions`, `Vector vector` (check `vector_dims = Dimensions`), `ContentHash`/`ContextHash`/`InputHash` (SHA-256 checks), `InputTokenCount` (provider-reported, nullable), `JobId`, `CreatedAtUtc`. **Unique** (`ChunkId`,`EmbeddingSpace`); (`ResultId`,`EmbeddingSpace`); (`EmbeddingSpace`,`InputHash`); partial HNSW `IX_ChunkEmbeddings_Hnsw_ollama_bge_m3_1024` on `("Vector"::vector(1024)) vector_cosine_ops` WHERE space = `ollama/bge-m3/1024` | FK chunk **cascade**, result **cascade** (chunks/results are never deleted in practice), job **restrict** |
| `Conversations` | `OwnerUserId`, `Title` (≤120, non-blank), `CreatedAtUtc`, `LastActivityAtUtc`, `MessageCount`; indexes (`OwnerUserId`,`LastActivityAtUtc`), `LastActivityAtUtc` | FK owner **restrict**; deleted by the owner or by retention |
| `ConversationMessages` | `ConversationId`, `Sequence` (> 0, **unique** per conversation), `Role` (`User`/`Assistant`), `Status` (answers only, check), `Content`, `PartsJson jsonb`, model, space, durations, token counts, `ValidationAttempts`, `Feedback` | FK conversation **cascade** |
| `MessageCitations` | `MessageId`, `Label` (`S1`…, **unique** per message, regex check), `Ordinal`, `ChunkId`, `DocumentId`, `DocumentVersionId`, `ResultId`, `Generation`, `StartOffset`/`EndOffset` (check), `ContentHash` (SHA-256 check), `SupportVerified`. No titles or text | FK message **cascade**, chunk **restrict** |
| `DocumentChunks.SearchVector` | **stored generated** `tsvector` = `to_tsvector('english', Text) ‖ to_tsvector('arabic', Text)`, GIN index `IX_DocumentChunks_SearchVector`; trigram GIN `IX_DocumentChunks_Text_Trigram` on `Text`. Not mapped in EF; the chunk text is unchanged | — |

### Phase 4 final (migration `Phase4PublicationIdentifiersAndOcr`, additive)

Nine columns and five check constraints; nothing is dropped, renamed or rewritten, existing rows take the defaults.

| Table | Added columns | Checks |
| --- | --- | --- |
| `Documents` | `PublicationIdentifier varchar(100)` (nullable), `AlternativeIdentifiers text[]` (default `'{}'`) | not blank; at most 10 alternatives; no alternatives without an identifier |
| `DocumentProcessingResults` | `OcrStatus varchar(20)` (default `NotRequired`; `Completed`/`Partial`/`Failed`/`Disabled`/`Unavailable`), `OcrPages integer[]` (default `'{}'`), `OcrMeanConfidence double precision`, `OcrEngine varchar(100)`, `OcrMilliseconds integer` | confidence 0–100 |
| `ExtractedContentBlocks` | `OcrConfidence double precision` (null = text read from the file) | 0–100 |
| `DocumentChunks` | `OcrConfidence double precision` (lowest confidence of the chunk's OCR blocks; null = no OCR text) | 0–100 |

See [publication-identifiers.md](../architecture/publication-identifiers.md) and [ocr.md](../architecture/ocr.md).
`DocumentProcessingJobs.Stage` gains the value `RecognizingText` (stored as text; no constraint change).

`Documents.CurrentVersionId` and `DocumentVersions.DocumentId` reference each other. A new document is therefore saved
in two steps inside one transaction (document row, then version + current-version pointer).

## Development databases on this machine

The Compose container `securitypolicy-postgres` holds two databases:

| Database | Purpose |
| --- | --- |
| `securitypolicy_app_db` | **Application database** used by the API (`ConnectionStrings:Database`). Created on 2026-11-29 and migrated with all migrations above. |
| `securitypolicy_db` | Compose initialisation database. It still contains tables and an orphaned history row (`20261114124900_Phase2IdentityAndDocuments`) from the removed earlier Phase 2 attempt (1 user, 2 roles, 23 audit rows). It was **left untouched**. Clean it up only by an explicit decision (backup first). |

Separating the application database avoided dropping data, editing migration history or adopting an unknown schema.

Phase 3 (2026-11-29): `Phase3DocumentProcessing` was applied to `securitypolicy_app_db` after a `pg_dump` backup; row counts
of existing tables were unchanged and `securitypolicy_db` was not touched. Documents and versions are never deleted, so
processing rows are never cascaded from them; results own their blocks and chunks. No vector columns or pgvector yet.

Phase 3 refinement (2026-12-01): `Phase3RefinementStructure` was applied to `securitypolicy_app_db` after a new
`pg_dump` backup; all row counts were unchanged (existing pipeline 1.0 chunks keep `Structure = NULL`), no job was
created, and `securitypolicy_db` was not touched.

## Commands

```powershell
$env:ASPNETCORE_ENVIRONMENT = 'Development'   # loads API User Secrets (connection string)
dotnet tool restore --configfile NuGet.Config
dotnet ef migrations list --project src/SecurityPolicy.Infrastructure --startup-project src/SecurityPolicy.Api
dotnet ef database update --project src/SecurityPolicy.Infrastructure --startup-project src/SecurityPolicy.Api
dotnet ef migrations has-pending-model-changes --project src/SecurityPolicy.Infrastructure --startup-project src/SecurityPolicy.Api
# Future migration:
dotnet ef migrations add <Name> --project src/SecurityPolicy.Infrastructure --startup-project src/SecurityPolicy.Api --output-dir Persistence/Migrations
```

Build before running EF commands with `--no-build`; otherwise EF uses an assembly that does not contain a new migration.
Migrations are never applied automatically at startup.

Inspect tables:

```powershell
docker exec securitypolicy-postgres sh -c 'psql -U "$POSTGRES_USER" -d securitypolicy_app_db -c "\dt"'
```

## Permanent deletion of archived documents (2026-12-02)

No schema change. `DocumentDeletionService` (API `GET /api/v1/documents/{id}/deletion-impact`, `POST
/api/v1/documents/{id}/delete` with `{ "confirmTitle": "<exact title>" }`, Administrator policy) deletes an
**archived** document when no processing or indexing job of it is pending/running. Restrict FKs stay in place: rows are
removed explicitly in one transaction in this order — assistant answers that cited the document (and later answers that
used them as context) are replaced by a fixed notice and their citations removed; then `ChunkEmbeddings`,
`EmbeddingJobs`, `DocumentChunks`, `ExtractedContentBlocks`, `DocumentProcessingResults`, `DocumentProcessingJobs`,
`DocumentPermissions`, `Documents.CurrentVersionId` set to null, `DocumentVersions`, `Documents`. Stored files are deleted
after the commit (a failure leaves an orphaned file, logged by identifier). Audit `document.deleted` records id, title
and counts; earlier audit rows remain (they reference the id as text, without a foreign key).

## Phase 5 (migration `20261204150934_Phase5SecurityAndFeatures`, additive)

Rehearsed on a disposable restored copy of `securitypolicy_app_db` (up, down to `Phase4PublicationIdentifiersAndOcr`,
up again; row counts unchanged); **not applied** to the development database — the owner applies it (see
`docs/development/phase-5-handover.md`). Down drops only the Phase 5 objects.

| Object | Columns / constraints | Notes |
| --- | --- | --- |
| `DocumentVersions` + 3 columns | `MalwareScanStatus` varchar(20) NOT NULL default `'NotScanned'`, `MalwareScanEngine` varchar(100), `MalwareScannedAtUtc` timestamptz | Existing versions become `NotScanned` (no retroactive scan claim) |
| `DocumentBookmarks` | `Id`, `UserId` → users (cascade), `DocumentId` → documents (cascade), `CreatedAtUtc`; unique (`UserId`, `DocumentId`) | Personal; never grants access |
| `Notifications` | `Id`, `UserId` → users (cascade), `Type` varchar(40), `DocumentId` → documents (cascade, nullable), `AggregationKey` varchar(200), `Count` ≥ 1, `CreatedAtUtc`, `UpdatedAtUtc`, `ReadAtUtc`; unique (`UserId`, `AggregationKey`) where unread; index (`UserId`, `UpdatedAtUtc`) | No titles or content stored; titles resolved at display time |
| `NotificationPreferences` | PK (`UserId`, `Category`), `InApp`, `Email`, `UpdatedAtUtc`; check: Security ⇒ `InApp` | Missing row = defaults |
| `MfaLoginChallenges` | `Id`, `UserId` → users (cascade), `TokenHash` char(64) hex (unique), `SecurityStamp`, `CreatedAtUtc`, `ExpiresAtUtc` (indexed), `FailedAttempts` 0–5, `CompletedAtUtc` | Only the SHA-256 of the challenge token is stored |
| `EvaluationDatasets` | `Id`, `Name` varchar(120), `Description`, `Purpose` (`Tuning`/`Regression`/`Acceptance`), `Version` ≥ 1, `DerivedFromId` (self, restrict), `CreatedByUserId` (restrict), `CreatedAtUtc`, `LockedAtUtc`; unique (`Name`, `Version`) | Locked when first run is queued |
| `EvaluationCases` | `Id`, `DatasetId` (cascade), `Ordinal` (unique per dataset), `Question` varchar(1000), `Expected`, `ExpectedDocumentIds` uuid[], `RequiredTerms` text[], `ForbiddenTerms` text[], `Category`, `Language`, `Notes` | Expected documents are ids without FK (shown as inactive if later removed) |
| `EvaluationRuns` | `Id`, `DatasetId` (restrict), `Label`, `Status`, `RequestedByUserId` (restrict), timestamps, `TotalCases`, `CompletedCases` (0…Total), `CancellationRequested`, `FailureMessage`, `GenerationModel`, `EmbeddingSpace`, `PipelineVersion`, `Configuration` varchar(4000), `ScopeDocumentCount`; index (`Status`, `CreatedAtUtc`) | Configuration recorded per run |
| `EvaluationResults` | `Id`, `RunId` (cascade), `CaseId` (restrict), `Ordinal`, `ActualStatus`, `Answer` varchar(8000), `CitedDocumentIds`, `RetrievedDocumentIds`, `CitationCount`, `OutcomeCorrect`, `RetrievalHit`, `CitationPrecision` (0–1), term counts (checked), `Verdict`, `Error`, `LatencyMilliseconds`, `CreatedAtUtc`, `HumanVerdict`, `HumanNotes`, `ReviewedByUserId`, `ReviewedAtUtc`; unique (`RunId`, `CaseId`) | Administrator only. Answers citing a permanently deleted document are replaced with a removal notice |

MFA secrets use the existing `AspNetUserTokens` table (provider `[SPI.Mfa]`): encrypted authenticator key, pending
key, SHA-256 recovery-code hashes, last accepted time step. Permanent document deletion (`DocumentDeletionService`)
additionally deletes the document's bookmarks and notifications and redacts evaluation answers that cited it.

Apply (owner, after a backup):

```powershell
$env:ASPNETCORE_ENVIRONMENT='Development'
dotnet ef database update 20261204150934_Phase5SecurityAndFeatures --project src/SecurityPolicy.Infrastructure --startup-project src/SecurityPolicy.Api
```
