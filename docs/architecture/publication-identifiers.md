# Publication identifiers (Phase 4)

Administrators record, for any document, the **publication identifier** the publisher uses (e.g. `NIST SP 800-61 Rev. 3`,
`RFC 9325`, `ECC-2:2024`, `CVSS v4.0`) and up to ten **alternative identifiers** (abbreviations and other spellings,
e.g. `CSF 2.0`, `SP 800-61r3`, `BCP 195`). Both are optional, administrator-only metadata on `Documents`
(`PublicationIdentifier`, `AlternativeIdentifiers`), shown in the library, searchable, audited when changed.

## What is distinguished

| Kind | Example | Where it lives |
| --- | --- | --- |
| Publication identifier | `NIST SP 800-53 Rev. 5` | `Documents.PublicationIdentifier` (+ alternatives) |
| Publication revision / edition | `Rev. 5`, `:2024`, `v4.0` | part of the publication identifier |
| Control identifier | `AC-2`, `AC-2(3)`, `03.05.07` | inside a document; `QueryAnalyzer` |
| System document version | `v2` | `DocumentVersions.VersionNumber` |
| Identifier declared in the text | `Policy ID: POL-7` | `DocumentProcessingResults.DeclaredIdentifier` |
| Requirement values | `15 characters` | text; checked by the answer validator |

## Recognition (`PublicationIdentifiers`, Application)

Identifiers and questions are tokenized the same way, so spelling does not matter: case, separators (`800-53`, `800 53`,
non-breaking hyphens), revision forms (`Rev. 5`, `Revision 5`, `r5`), a `v` before versions (`CVSS v4.0` = `CVSS 4.0`),
`Special Publication` = `SP`, `NISTIR` = `NIST IR`, and leading publisher words (`NIST`) are optional. Variants of each
identifier: full; without the revision (`SP 800-53`, carrying the revision for comparison); without a trailing `.0`
(`CSF 2`). A match must end at a token boundary (`SP 800-53` ≠ `SP 800-53A`, `RFC 9325` ≠ `RFC 93251`). Nothing is
publication-specific: recognition uses only the metadata of documents **in the caller's retrieval scope**.

## Where it is used

1. **Document focus** — `DocumentReferences.Detect`/`IsGrounded` also match identifiers, so query understanding and
   retrieval focus on the named publication (ranking boost, limit on evidence from other documents). A document that
   merely mentions the identifier is not preferred.
2. **Requested publications** — the generation input lists `requested_publications`; the prompt answers from them first
   and never presents another document's content as theirs.
3. **Other revisions** — asking for `Rev. 2` when the library holds `Rev. 3`: a fixed note ("Note: you asked about … The
   library holds …") precedes the answer, which uses the edition held. Historical versions stay out of retrieval.
4. **Unavailable publications** — a standards-series mention (`SP`, `RFC`, `FIPS`, `ISO`, `IEC`, `NISTIR`, `IR`, `CSWP`
   followed by a number of ≥ 3 digits) that no readable document carries (identifier, alternatives, title, detected
   title, declared identifier) gets a fixed reply: "No document identified as “X” is available to you …". The same reply
   is given whether the publication does not exist or is restricted, so nothing is disclosed.
5. **Answer validation** — mentions of a *cited* document's identifier are removed before the number check, so "SP
   800-53" no longer makes an answer fail ("800 does not appear in the cited text"); every other number is still checked
   (e.g. "5 attempts" is rejected even when the identifier contains "Rev. 5").
6. **Evidence and citations** — evidence carries `publication`; citations and the source page show it.

Operators: record identifiers when uploading standards; documents without one are still found by title, but a question
naming only the identifier then receives the "not available" reply. The dataset tool's `apply-identifiers` command sets
them for the real-world dataset from the verified catalog.
