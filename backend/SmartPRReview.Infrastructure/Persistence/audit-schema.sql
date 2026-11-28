-- SQL Server 2016+; database compatibility level 130+ is required for OPENJSON.
IF OBJECT_ID(N'dbo.AuditRuns', N'U') IS NULL
BEGIN
CREATE TABLE dbo.[AuditRuns] (
    [run_id] uniqueidentifier NOT NULL,
    [schema_version] nvarchar(16) NULL,
    [repository] nvarchar(450) NULL,
    [started_at_utc] datetimeoffset NULL,
    [finished_at_utc] datetimeoffset NULL,
    [status] nvarchar(32) NULL,
    [cohort_listing_complete] bit NULL,
    [provider] nvarchar(128) NULL,
    [classification_model] nvarchar(256) NULL,
    [review_model] nvarchar(256) NULL,
    PRIMARY KEY ([run_id]),
    [saved_at_utc] datetimeoffset NOT NULL DEFAULT SYSUTCDATETIME()
);
END;
IF OBJECT_ID(N'dbo.AuditPullRequests') IS NULL
BEGIN
CREATE TABLE dbo.[AuditPullRequests] (
    [row_id] bigint IDENTITY(1,1) NOT NULL PRIMARY KEY,
    [run_id] uniqueidentifier NOT NULL,
    [schema_version] nvarchar(16) NULL,
    [repository] nvarchar(2048) NULL,
    [pr_number] int NULL,
    [title] nvarchar(max) NULL,
    [url] nvarchar(2048) NULL,
    [state] nvarchar(32) NULL,
    [draft] bit NULL,
    [merged] bit NULL,
    [created_at_utc] datetimeoffset NULL,
    [merged_at_utc] datetimeoffset NULL,
    [closed_at_utc] datetimeoffset NULL,
    [hours_to_merge] float NULL,
    [review_id] uniqueidentifier NULL,
    [review_status] nvarchar(32) NULL,
    [verdict] nvarchar(32) NULL,
    [recommendation] nvarchar(64) NULL,
    [provider] nvarchar(128) NULL,
    [classification_model] nvarchar(256) NULL,
    [review_model] nvarchar(256) NULL,
    [base_sha] nvarchar(64) NULL,
    [head_sha] nvarchar(64) NULL,
    [category] nvarchar(128) NULL,
    [classification_confidence] float NULL,
    [technologies] nvarchar(max) NULL,
    [additions] int NULL,
    [deletions] int NULL,
    [churn] bigint NULL,
    [changed_files] int NULL,
    [commits] int NULL,
    [findings] int NULL,
    [critical] int NULL,
    [high] int NULL,
    [findings_per_1000_changed_lines] float NULL,
    [execution_status] nvarchar(32) NULL,
    [limitation_count] int NULL,
    [duration_ms] bigint NULL,
    [input_tokens] bigint NULL,
    [output_tokens] bigint NULL,
    [estimated_cost_usd] decimal(28,12) NULL,
    [error] nvarchar(max) NULL,
    [summary] nvarchar(max) NULL,
    [human_verdict] nvarchar(128) NULL,
    [human_reviewer_id] nvarchar(256) NULL,
    [human_notes] nvarchar(max) NULL,
    FOREIGN KEY ([run_id]) REFERENCES dbo.AuditRuns([run_id])
);
CREATE INDEX IX_AuditPullRequests_RunId ON dbo.[AuditPullRequests](run_id);
END;
IF OBJECT_ID(N'dbo.AuditMetrics', N'U') IS NULL
BEGIN
CREATE TABLE dbo.[AuditMetrics] (
    [row_id] bigint IDENTITY(1,1) NOT NULL PRIMARY KEY,
    [run_id] uniqueidentifier NOT NULL,
    [schema_version] nvarchar(16) NULL,
    [repository] nvarchar(2048) NULL,
    [metric] nvarchar(128) NULL,
    [value] float NULL,
    [numerator] float NULL,
    [denominator] float NULL,
    FOREIGN KEY ([run_id]) REFERENCES dbo.AuditRuns([run_id])
);
CREATE INDEX IX_AuditMetrics_RunId ON dbo.[AuditMetrics](run_id);
END;
IF OBJECT_ID(N'dbo.AuditFindings', N'U') IS NULL
BEGIN
CREATE TABLE dbo.[AuditFindings] (
    [row_id] bigint IDENTITY(1,1) NOT NULL PRIMARY KEY,
    [run_id] uniqueidentifier NOT NULL,
    [schema_version] nvarchar(16) NULL,
    [repository] nvarchar(2048) NULL,
    [pr_number] int NULL,
    [review_id] uniqueidentifier NULL,
    [finding_id] nvarchar(128) NULL,
    [category] nvarchar(128) NULL,
    [severity] nvarchar(32) NULL,
    [confidence] float NULL,
    [file] nvarchar(2048) NULL,
    [line] int NULL,
    [message] nvarchar(max) NULL,
    [human_valid] bit NULL,
    [human_reviewer_id] nvarchar(256) NULL,
    [human_notes] nvarchar(max) NULL,
    FOREIGN KEY ([run_id]) REFERENCES dbo.AuditRuns([run_id])
);
CREATE INDEX IX_AuditFindings_RunId ON dbo.[AuditFindings](run_id);
END;
IF OBJECT_ID(N'dbo.AuditUsage', N'U') IS NULL
BEGIN
CREATE TABLE dbo.[AuditUsage] (
    [row_id] bigint IDENTITY(1,1) NOT NULL PRIMARY KEY,
    [run_id] uniqueidentifier NOT NULL,
    [schema_version] nvarchar(16) NULL,
    [repository] nvarchar(2048) NULL,
    [pr_number] int NULL,
    [review_id] uniqueidentifier NULL,
    [stage] nvarchar(256) NULL,
    [provider] nvarchar(128) NULL,
    [model] nvarchar(256) NULL,
    [input_tokens] bigint NULL,
    [cached_input_tokens] bigint NULL,
    [output_tokens] bigint NULL,
    [estimated_cost_usd] decimal(28,12) NULL,
    [duration_ms] bigint NULL,
    FOREIGN KEY ([run_id]) REFERENCES dbo.AuditRuns([run_id])
);
CREATE INDEX IX_AuditUsage_RunId ON dbo.[AuditUsage](run_id);
END;
IF OBJECT_ID(N'dbo.AuditLimitations', N'U') IS NULL
BEGIN
CREATE TABLE dbo.[AuditLimitations] (
    [row_id] bigint IDENTITY(1,1) NOT NULL PRIMARY KEY,
    [run_id] uniqueidentifier NOT NULL,
    [schema_version] nvarchar(16) NULL,
    [repository] nvarchar(2048) NULL,
    [pr_number] int NULL,
    [review_id] uniqueidentifier NULL,
    [scope] nvarchar(256) NULL,
    [message] nvarchar(max) NULL,
    FOREIGN KEY ([run_id]) REFERENCES dbo.AuditRuns([run_id])
);
CREATE INDEX IX_AuditLimitations_RunId ON dbo.[AuditLimitations](run_id);
END;
IF OBJECT_ID(N'dbo.AuditSkills', N'U') IS NULL
BEGIN
CREATE TABLE dbo.[AuditSkills] (
    [row_id] bigint IDENTITY(1,1) NOT NULL PRIMARY KEY,
    [run_id] uniqueidentifier NOT NULL,
    [schema_version] nvarchar(16) NULL,
    [repository] nvarchar(2048) NULL,
    [pr_number] int NULL,
    [review_id] uniqueidentifier NULL,
    [skill_id] nvarchar(256) NULL,
    [version] nvarchar(128) NULL,
    [hash] nvarchar(256) NULL,
    FOREIGN KEY ([run_id]) REFERENCES dbo.AuditRuns([run_id])
);
CREATE INDEX IX_AuditSkills_RunId ON dbo.[AuditSkills](run_id);
END;
