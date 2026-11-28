-- Nullable metrics preserve unknown legacy values. No new tables or history.
SET XACT_ABORT ON;
BEGIN TRANSACTION;
IF COL_LENGTH(N'dbo.AuditPullRequests',N'protocol_version') IS NULL ALTER TABLE dbo.[AuditPullRequests] ADD [protocol_version] nvarchar(32) NULL;
IF COL_LENGTH(N'dbo.AuditPullRequests',N'protocol_hash') IS NULL ALTER TABLE dbo.[AuditPullRequests] ADD [protocol_hash] char(64) NULL;
IF COL_LENGTH(N'dbo.AuditPullRequests',N'reviewable_files') IS NULL ALTER TABLE dbo.[AuditPullRequests] ADD [reviewable_files] int NULL;
IF COL_LENGTH(N'dbo.AuditPullRequests',N'excluded_files') IS NULL ALTER TABLE dbo.[AuditPullRequests] ADD [excluded_files] int NULL;
IF COL_LENGTH(N'dbo.AuditPullRequests',N'planned_blocks') IS NULL ALTER TABLE dbo.[AuditPullRequests] ADD [planned_blocks] int NULL;
IF COL_LENGTH(N'dbo.AuditPullRequests',N'completed_blocks') IS NULL ALTER TABLE dbo.[AuditPullRequests] ADD [completed_blocks] int NULL;
IF COL_LENGTH(N'dbo.AuditPullRequests',N'response_cache_hits') IS NULL ALTER TABLE dbo.[AuditPullRequests] ADD [response_cache_hits] int NULL;
IF COL_LENGTH(N'dbo.AuditPullRequests',N'token_count_cache_hits') IS NULL ALTER TABLE dbo.[AuditPullRequests] ADD [token_count_cache_hits] int NULL;
IF COL_LENGTH(N'dbo.AuditUsage',N'input_characters') IS NULL ALTER TABLE dbo.[AuditUsage] ADD [input_characters] int NULL;
IF COL_LENGTH(N'dbo.AuditUsage',N'request_bytes') IS NULL ALTER TABLE dbo.[AuditUsage] ADD [request_bytes] int NULL;
IF COL_LENGTH(N'dbo.AuditUsage',N'reserved_input_tokens') IS NULL ALTER TABLE dbo.[AuditUsage] ADD [reserved_input_tokens] int NULL;
IF COL_LENGTH(N'dbo.AuditPullRequests',N'reused_blocks') IS NULL ALTER TABLE dbo.[AuditPullRequests] ADD [reused_blocks] int NULL;
COMMIT;
