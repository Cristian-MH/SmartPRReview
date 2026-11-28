SQL Server persistence
======================

Run schema.sql against the existing SmartPRResult database. It creates missing
tables without replacing existing tables or data. SQL Server 2016 is supported.
Run audit-schema.sql too for automatic audit checkpoints. It creates
AuditRuns, AuditPullRequests, AuditMetrics, AuditFindings, AuditUsage,
AuditLimitations and AuditSkills. Database compatibility level must be 130+.
Then run audit-single-state.sql. It removes the previous history layout and
consolidates data into one repository state and one row per PR. Completed results
take precedence and cannot be overwritten. Failed/pending PRs can be retried;
the same review ID is resumed. There is no execution history. Unique indexes
enforce one repository state, one PR per repository and one saved review per PR.
Run token-efficiency.sql afterwards to add nullable protocol/coverage and request
measurement columns to AuditPullRequests and AuditUsage. Existing results stay
unchanged; unknown legacy measurements remain NULL. No tables are added.
Run merged-only-study.sql to expose the computed study_eligible flag: only merged
PRs belong to the study. Existing excluded rows and their cost are preserved, but
must be filtered out of the research cohort. Review requests enforce eligibility
server-side before downloading context or using AI (HTTP 422 for unmerged PRs).
Batch listing requests closed PRs with MergedOnly=true and filters merge dates.
Audits save at startup, after listing PRs, after every PR and at completion or
cancellation. Checkpoints update existing rows, preserve human annotations and
replace aggregate metrics atomically. No manual save or export is required.

Configure ConnectionStrings__SmartPRResult in the API environment, or create
backend/SmartPRReview.Api/appsettings.Persistence.local.json (ignored by Git):

```json
{
  "ConnectionStrings": {
    "SmartPRResult": "Server=.\\SQLEXPRESS;Database=SmartPRResult;Integrated Security=True;Encrypt=True;TrustServerCertificate=True"
  }
}
```

TrustServerCertificate is for local SQL Express development. For deployed SQL
Server use a trusted certificate. Integrated Security uses the API process user.
Without a connection string the existing in-memory mode remains available.

dbo.Reviews saves the full review as JSON, including PR metadata, patches,
partial AI results, findings, usage, status and errors. Each pipeline checkpoint
updates it. Its internal checkpoint stores pinned sources, commits, successful
model responses and successful review blocks. Re-running an interrupted or failed
PR reuses the same ID, classification, execution evidence and completed blocks.
Each paid model response is persisted before validation or tool continuation;
successful responses are not billed again just because a later stage failed.
Changing SHAs, model selection or skill hashes invalidates incompatible partial
work. Already Completed PRs remain excluded, as requested.

The stream carries progress and the saved review ID only. The browser fetches
summary and paginated data from /api/reviews/{id}/summary and /data/{collection}.
Large patches and execution logs have separate chunked read endpoints. Internal
checkpoints and source files are never sent in public review responses.
Completed PR numbers are loaded before the batch and excluded before requesting
reviews. A direct request for a completed PR returns its saved review without any
GitHub or AI request. Completion is final even if models or commits later change.
Failed/incomplete reviews are retried. SSH/HTTPS and .git URL variants identify
the same repository. Per-PR locking avoids duplicate concurrent analysis in one API.
Only merged Completed PRs are returned as eligible completions. A persisted
isMerged=true is sufficient proof; otherwise eligibility uses one metadata request
and rejects unmerged PRs before model validation or context collection.

dbo.GitHubResponses stores downloaded contents pinned to a full commit SHA,
including missing manifests, for 30 days. Cache keys include a SHA-256 hash of
the URL and authorization scope; tokens themselves are never stored. Changing
the token causes a cache miss. PR metadata, lists and commit inventory are still
fetched live when context is first collected. A shared per-credential gate obeys
Retry-After / X-RateLimit-Reset and retries at most three times (two-hour maximum
individual cooldown). Permission errors are not retried as rate limits. All waits
are cancellable and progress heartbeats keep the stream alive.

AI.Limits.ChunkCharacters defaults to 20000; oversize blocks split further based
on native token counts. Classification samples bounded metadata, commits and
patches, never an unbounded inventory. MaxCalls, MaxInput and MaxOutput constrain
each classification/repair or specialist-block operation; MaxChunks (256 by
default) bounds new blocks per invocation. Large PRs still cost tokens for new
blocks. Generated/dependency files and unavailable text are reported as coverage
limitations, not silently treated as safe. Ambiguous classification stays null
with confidence zero and NeedsHumanReview, while code review continues. Invalid
classification gets at most one correction; exhausted output gets one bounded
expansion. Permanent provider/configuration errors can still leave a PR Failed,
with all successful work retained for recovery.

New work uses efficient-v3: technology-specific ownership prevents overlapping
Node/Vue review; unchanged diff context is reduced to three lines while all added
and removed lines retain explicit original coordinates. Adjacent work for one
specialist is packed according to native input counts, with room reserved for
tools. Additional source remains available through bounded tools. Classification
uses eight representative paths, three patch samples and 600-character samples;
it uses JSON directly, avoiding two format-comparison requests. Replies are
requested concise without limiting the number of valid findings.

Packed plans and token counts are checkpointed. In-progress legacy-v2 reviews
retain their original plan and successful work; this deployment does not reset
partial or Completed PRs. Protocol fingerprints include models, the entire skill
catalog and settings, but not repository/commit identity, so the same settings
can be compared across repositories. Separate legacy and efficient-v3 results
when reporting the paper; never silently pool protocols.

Usage keeps actual provider tokens/cost and adds InputCharacters (UTF-16 code
units of input plus instructions), RequestBytes (UTF-8 normalized AiRequest JSON,
not HTTP wire size), and ReservedInputTokens (pre-call counted input). These are
diagnostic proxies, not a substitute for actual billed tokens. Missing legacy
values remain NULL. Coverage counts included/excluded files and planned/completed
blocks. ReusedBlocks counts cumulative avoided block invocations, not unique
files; response-cache and token-count-cache hits are separate from the provider's
cached_input_tokens. The UI aggregates real calls by classification/specialist.

Batch result reads skip file/patch pages entirely. An initial PR inventory is
followed by one-PR delta saves and aggregate metrics, avoiding repeated full-batch
payloads. Individual review views can still load complete patches on demand.

Expired rows can be removed periodically with:
```sql
DELETE dbo.GitHubResponses WHERE ExpiresAt <= SYSDATETIMEOFFSET();
```

For SQL integration tests, use a dedicated database whose name ends in _Tests
(for example SmartPRResult_Tests), install schema.sql, audit-schema.sql and
audit-single-state.sql and token-efficiency.sql there,
then set SMARTPR_TEST_SQL to its connection string and run dotnet test. Tests
reject real-data database names and remove their reviews, audits and cache entries
in finally blocks. API tests always use an in-memory review store.
