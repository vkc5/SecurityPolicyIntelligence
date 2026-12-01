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
| `DocumentVersions` | `DocumentId`, `VersionNumber` (> 0), `OriginalFileName` (sanitized, ≤200), `StoredFileIdentifier` (**unique**, 32 hex chars), `ContentType`, `FileSizeBytes` (> 0), `Sha256` (char(64), regex check lowercase hex), `UploadedByUserId`, `UploadedAtUtc`, `ChangeNote`; **unique** (`DocumentId`, `VersionNumber`) | FK document **restrict** (versions are never deleted), uploader **restrict** |
| `DocumentPermissions` | `DocumentId`, `PrincipalType` (`User`/`Role`), `UserId` or `RoleId`, `AccessLevel` (check `View`/`Download`), `GrantedByUserId`, `GrantedAtUtc`. Check constraint: exactly one principal matching the type. Filtered **unique** (`DocumentId`,`UserId`) and (`DocumentId`,`RoleId`). | FK document **cascade**; user, role, granter **restrict** |
| `AuditLogs` | `Id bigint` identity (always), `TimestampUtc`, `ActorUserId` (no FK, so history is never cascaded), `ActorEmail`, `Action`, `EntityType`, `EntityId`, `Outcome` (`Success`/`Failure`/`Denied`), `IpAddress`, `TraceId`, `Metadata jsonb`; indexes on `TimestampUtc`, (`Action`,`TimestampUtc`), `ActorUserId`, (`EntityType`,`EntityId`) | Append-only from the application |
| `SystemRecords` | Phase 1 probe, unchanged | |
| `DocumentProcessingJobs` | `Id`, `DocumentId`, `DocumentVersionId`, `Generation` (> 0), `Trigger`, `Status` (`Pending`/`Processing`/`Completed`/`Failed`/`RequiresOcr`/`Cancelled`), `Stage`, `AttemptCount`/`MaximumAttempts` (check 0 ≤ attempts ≤ max ≤ 20), `PipelineVersion`, `RequestedByUserId`, `CreatedAtUtc`, `AvailableAtUtc`, `StartedAtUtc`, `CompletedAtUtc`, `LastAttemptAtUtc`, `LeaseToken`, `LeaseExpiresAtUtc`, `WorkerIdentifier`, `FailureCode`, `SafeFailureMessage` (≤ 500), `ResultId`, `UpdatedAtUtc`. Checks: Processing ⇒ lease set; Completed ⇒ `ResultId` set. **Unique** (`DocumentVersionId`,`Generation`); filtered **unique** `IX_…_ActivePerVersion` (`DocumentVersionId` WHERE Status IN Pending/Processing); claim index (`AvailableAtUtc`,`CreatedAtUtc` WHERE Pending); lease index (`LeaseExpiresAtUtc` WHERE Processing); (`Status`,`UpdatedAtUtc`); `DocumentId` | Composite FK (`DocumentVersionId`,`DocumentId`) → `DocumentVersions`(`Id`,`DocumentId`) **restrict**. `ResultId` has no FK (the result references the job). |
| `DocumentProcessingResults` | One published generation: `JobId` (**unique**), `DocumentId`, `DocumentVersionId`, `Generation`, `PipelineVersion`, `ExtractionEngine`/`Version`, `PageCount` (null for DOCX), `CharacterCount`, `EstimatedTokenCount`, `ContentBlockCount`, `ChunkCount`, `Warnings text[]`, `PagesRequiringOcr integer[]`, `DetectedTitle` (300), `DeclaredIdentifier` (100), `DeclaredVersion` (50) — declared inside the document, nullable, pipeline 2.0, `IsActive`, `CreatedAtUtc`, `SupersededAtUtc`. **Unique** (`DocumentVersionId`,`Generation`); filtered **unique** `IX_…_ActivePerVersion` (`DocumentVersionId` WHERE `IsActive`); alternate key (`Id`,`DocumentVersionId`,`DocumentId`) | Composite FK to `DocumentVersions` **restrict**; FK `JobId` → jobs **restrict** |
| `ExtractedContentBlocks` | `ResultId`, `BlockIndex` (**unique** per result), `BlockType` (`Heading`/`Paragraph`/`ListItem`/`TableRow`), `Text` (non-empty), `PageNumber` (PDF), `HeadingLevel` (1–9), `SectionHeading`, `HeadingPath text[]`, `ParagraphIndex`/`TableIndex`/`RowIndex` (DOCX), `IsTableHeader` (bool, default false), `StartOffset`/`EndOffset` (offsets in the normalized text, end > start) | FK result **cascade** |
| `DocumentChunks` | `ResultId`, `DocumentId`, `DocumentVersionId`, `Generation`, `ChunkIndex` (**unique** per result), `Text`, `CharacterCount` (= length), `EstimatedTokenCount`, `SectionHeading`, `HeadingPath text[]`, `StartPage`/`EndPage` (both null or 0 < start ≤ end), `First/LastBlockIndex`, `First/LastParagraphIndex`, `StartOffset`/`EndOffset`, `ContentHash` (lowercase SHA-256 hex check), `PipelineVersion`, `Structure jsonb` (nullable; covered sections and tables, pipeline 2.0+, see document-chunking.md), `CreatedAtUtc`; indexes (`DocumentVersionId`,`Generation`), `DocumentId` | Composite FK (`ResultId`,`DocumentVersionId`,`DocumentId`) → results alternate key **cascade** — a chunk can never reference a different document than its version and result |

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
