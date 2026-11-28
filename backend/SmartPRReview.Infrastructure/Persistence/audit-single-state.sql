-- Consolidate existing data into one state per repository/PR. No execution history.
SET XACT_ABORT ON;
SET NOCOUNT ON;
BEGIN TRANSACTION;
IF OBJECT_ID(N'dbo.TR_AuditPullRequests_Write',N'TR') IS NOT NULL DROP TRIGGER dbo.TR_AuditPullRequests_Write;
IF OBJECT_ID(N'dbo.AuditPullRequests',N'V') IS NOT NULL DROP VIEW dbo.AuditPullRequests;
IF OBJECT_ID(N'dbo.AuditPullRequestHistory',N'U') IS NOT NULL
    EXEC sys.sp_rename N'dbo.AuditPullRequestHistory',N'AuditPullRequests';
GO
UPDATE dbo.[AuditRuns] SET repository=LOWER(RTRIM(repository));
UPDATE dbo.[AuditRuns] SET repository='https://github.com/'+SUBSTRING(repository,16,2048) WHERE repository LIKE 'git@github.com:%';
UPDATE dbo.[AuditRuns] SET repository=LEFT(repository,LEN(repository)-1) WHERE RIGHT(repository,1)='/';
UPDATE dbo.[AuditRuns] SET repository=LEFT(repository,LEN(repository)-4) WHERE RIGHT(repository,4)='.git';
UPDATE dbo.[AuditPullRequests] SET repository=LOWER(RTRIM(repository));
UPDATE dbo.[AuditPullRequests] SET repository='https://github.com/'+SUBSTRING(repository,16,2048) WHERE repository LIKE 'git@github.com:%';
UPDATE dbo.[AuditPullRequests] SET repository=LEFT(repository,LEN(repository)-1) WHERE RIGHT(repository,1)='/';
UPDATE dbo.[AuditPullRequests] SET repository=LEFT(repository,LEN(repository)-4) WHERE RIGHT(repository,4)='.git';
UPDATE dbo.[AuditMetrics] SET repository=LOWER(RTRIM(repository));
UPDATE dbo.[AuditMetrics] SET repository='https://github.com/'+SUBSTRING(repository,16,2048) WHERE repository LIKE 'git@github.com:%';
UPDATE dbo.[AuditMetrics] SET repository=LEFT(repository,LEN(repository)-1) WHERE RIGHT(repository,1)='/';
UPDATE dbo.[AuditMetrics] SET repository=LEFT(repository,LEN(repository)-4) WHERE RIGHT(repository,4)='.git';
UPDATE dbo.[AuditFindings] SET repository=LOWER(RTRIM(repository));
UPDATE dbo.[AuditFindings] SET repository='https://github.com/'+SUBSTRING(repository,16,2048) WHERE repository LIKE 'git@github.com:%';
UPDATE dbo.[AuditFindings] SET repository=LEFT(repository,LEN(repository)-1) WHERE RIGHT(repository,1)='/';
UPDATE dbo.[AuditFindings] SET repository=LEFT(repository,LEN(repository)-4) WHERE RIGHT(repository,4)='.git';
UPDATE dbo.[AuditUsage] SET repository=LOWER(RTRIM(repository));
UPDATE dbo.[AuditUsage] SET repository='https://github.com/'+SUBSTRING(repository,16,2048) WHERE repository LIKE 'git@github.com:%';
UPDATE dbo.[AuditUsage] SET repository=LEFT(repository,LEN(repository)-1) WHERE RIGHT(repository,1)='/';
UPDATE dbo.[AuditUsage] SET repository=LEFT(repository,LEN(repository)-4) WHERE RIGHT(repository,4)='.git';
UPDATE dbo.[AuditLimitations] SET repository=LOWER(RTRIM(repository));
UPDATE dbo.[AuditLimitations] SET repository='https://github.com/'+SUBSTRING(repository,16,2048) WHERE repository LIKE 'git@github.com:%';
UPDATE dbo.[AuditLimitations] SET repository=LEFT(repository,LEN(repository)-1) WHERE RIGHT(repository,1)='/';
UPDATE dbo.[AuditLimitations] SET repository=LEFT(repository,LEN(repository)-4) WHERE RIGHT(repository,4)='.git';
UPDATE dbo.[AuditSkills] SET repository=LOWER(RTRIM(repository));
UPDATE dbo.[AuditSkills] SET repository='https://github.com/'+SUBSTRING(repository,16,2048) WHERE repository LIKE 'git@github.com:%';
UPDATE dbo.[AuditSkills] SET repository=LEFT(repository,LEN(repository)-1) WHERE RIGHT(repository,1)='/';
UPDATE dbo.[AuditSkills] SET repository=LEFT(repository,LEN(repository)-4) WHERE RIGHT(repository,4)='.git';
;WITH ranked AS (
    SELECT p.row_id,ROW_NUMBER() OVER(PARTITION BY p.repository,p.pr_number
        ORDER BY CASE WHEN p.review_status='Completed' THEN 0 WHEN p.review_status IN ('Failed','Error') THEN 1 ELSE 2 END,
        r.started_at_utc DESC,p.row_id DESC) AS duplicate_rank
    FROM dbo.AuditPullRequests p JOIN dbo.AuditRuns r ON r.run_id=p.run_id
)
DELETE p FROM dbo.AuditPullRequests p JOIN ranked d ON d.row_id=p.row_id WHERE d.duplicate_rank>1;
DELETE child FROM dbo.[AuditFindings] child WHERE NOT EXISTS (
    SELECT 1 FROM dbo.AuditPullRequests p WHERE p.repository=child.repository AND p.pr_number=child.pr_number
        AND (p.review_id=child.review_id OR (p.review_id IS NULL AND child.review_id IS NULL)));
DELETE child FROM dbo.[AuditUsage] child WHERE NOT EXISTS (
    SELECT 1 FROM dbo.AuditPullRequests p WHERE p.repository=child.repository AND p.pr_number=child.pr_number
        AND (p.review_id=child.review_id OR (p.review_id IS NULL AND child.review_id IS NULL)));
DELETE child FROM dbo.[AuditLimitations] child WHERE NOT EXISTS (
    SELECT 1 FROM dbo.AuditPullRequests p WHERE p.repository=child.repository AND p.pr_number=child.pr_number
        AND (p.review_id=child.review_id OR (p.review_id IS NULL AND child.review_id IS NULL)));
DELETE child FROM dbo.[AuditSkills] child WHERE NOT EXISTS (
    SELECT 1 FROM dbo.AuditPullRequests p WHERE p.repository=child.repository AND p.pr_number=child.pr_number
        AND (p.review_id=child.review_id OR (p.review_id IS NULL AND child.review_id IS NULL)));
SELECT repository,run_id INTO #RepositoryState FROM (
    SELECT repository,run_id,ROW_NUMBER() OVER(PARTITION BY repository ORDER BY started_at_utc DESC,run_id DESC) AS chosen
    FROM dbo.AuditRuns
) state WHERE chosen=1;
UPDATE child SET run_id=state.run_id FROM dbo.[AuditPullRequests] child JOIN #RepositoryState state ON state.repository=child.repository;
UPDATE child SET run_id=state.run_id FROM dbo.[AuditMetrics] child JOIN #RepositoryState state ON state.repository=child.repository;
UPDATE child SET run_id=state.run_id FROM dbo.[AuditFindings] child JOIN #RepositoryState state ON state.repository=child.repository;
UPDATE child SET run_id=state.run_id FROM dbo.[AuditUsage] child JOIN #RepositoryState state ON state.repository=child.repository;
UPDATE child SET run_id=state.run_id FROM dbo.[AuditLimitations] child JOIN #RepositoryState state ON state.repository=child.repository;
UPDATE child SET run_id=state.run_id FROM dbo.[AuditSkills] child JOIN #RepositoryState state ON state.repository=child.repository;
;WITH duplicates AS (
    SELECT *,ROW_NUMBER() OVER(PARTITION BY repository,metric ORDER BY row_id DESC) AS duplicate_rank FROM dbo.[AuditMetrics]
) DELETE FROM duplicates WHERE duplicate_rank>1;
;WITH duplicates AS (
    SELECT *,ROW_NUMBER() OVER(PARTITION BY repository,pr_number,[file],line,category,HASHBYTES('SHA2_256',CONVERT(varbinary(max),message)) ORDER BY row_id DESC) AS duplicate_rank FROM dbo.[AuditFindings]
) DELETE FROM duplicates WHERE duplicate_rank>1;
;WITH duplicates AS (
    SELECT *,ROW_NUMBER() OVER(PARTITION BY repository,pr_number,review_id,stage,provider,model,input_tokens,cached_input_tokens,output_tokens,estimated_cost_usd,duration_ms ORDER BY row_id DESC) AS duplicate_rank FROM dbo.[AuditUsage]
) DELETE FROM duplicates WHERE duplicate_rank>1;
;WITH duplicates AS (
    SELECT *,ROW_NUMBER() OVER(PARTITION BY repository,pr_number,review_id,scope,HASHBYTES('SHA2_256',CONVERT(varbinary(max),message)) ORDER BY row_id DESC) AS duplicate_rank FROM dbo.[AuditLimitations]
) DELETE FROM duplicates WHERE duplicate_rank>1;
;WITH duplicates AS (
    SELECT *,ROW_NUMBER() OVER(PARTITION BY repository,pr_number,review_id,skill_id,version,hash ORDER BY row_id DESC) AS duplicate_rank FROM dbo.[AuditSkills]
) DELETE FROM duplicates WHERE duplicate_rank>1;
DELETE r FROM dbo.AuditRuns r WHERE NOT EXISTS(SELECT 1 FROM #RepositoryState state WHERE state.run_id=r.run_id);
IF EXISTS(SELECT 1 FROM sys.columns WHERE object_id=OBJECT_ID(N'dbo.AuditRuns') AND name=N'repository' AND max_length<>900)
    ALTER TABLE dbo.AuditRuns ALTER COLUMN repository nvarchar(450) NULL;
IF NOT EXISTS(SELECT 1 FROM sys.indexes WHERE object_id=OBJECT_ID(N'dbo.AuditRuns') AND name=N'UX_AuditRuns_Repository')
    CREATE UNIQUE INDEX UX_AuditRuns_Repository ON dbo.AuditRuns(repository);
IF NOT EXISTS(SELECT 1 FROM sys.indexes WHERE object_id=OBJECT_ID(N'dbo.AuditPullRequests') AND name=N'UX_AuditPullRequests_RepositoryPR')
    CREATE UNIQUE INDEX UX_AuditPullRequests_RepositoryPR ON dbo.AuditPullRequests(run_id,pr_number);
IF COL_LENGTH('dbo.Reviews','RepositoryKey') IS NULL ALTER TABLE dbo.Reviews ADD RepositoryKey nvarchar(450) NULL;
IF COL_LENGTH('dbo.Reviews','PullRequestNumber') IS NULL ALTER TABLE dbo.Reviews ADD PullRequestNumber int NULL;
EXEC(N'UPDATE dbo.Reviews SET RepositoryKey=LOWER(JSON_VALUE(Payload,''$.repository.location'')),
    PullRequestNumber=TRY_CONVERT(int,JSON_VALUE(Payload,''$.repository.pullRequestNumber''));
UPDATE dbo.Reviews SET RepositoryKey=REPLACE(REPLACE(RepositoryKey,''https://github.com/'',''''),''git@github.com:'','''');
UPDATE dbo.Reviews SET RepositoryKey=LEFT(RepositoryKey,LEN(RepositoryKey)-1) WHERE RIGHT(RepositoryKey,1)=''/'';
UPDATE dbo.Reviews SET RepositoryKey=LEFT(RepositoryKey,LEN(RepositoryKey)-4) WHERE RIGHT(RepositoryKey,4)=''.git'';
WITH duplicates AS (
    SELECT *,ROW_NUMBER() OVER(PARTITION BY RepositoryKey,PullRequestNumber
        ORDER BY CASE WHEN Status=''Completed'' THEN 0 ELSE 1 END,UpdatedAt DESC,Id DESC) AS duplicate_rank
    FROM dbo.Reviews WHERE PullRequestNumber IS NOT NULL
) DELETE FROM duplicates WHERE duplicate_rank>1;');
IF NOT EXISTS(SELECT 1 FROM sys.indexes WHERE object_id=OBJECT_ID(N'dbo.Reviews') AND name=N'UX_Reviews_RepositoryPR')
    EXEC(N'CREATE UNIQUE INDEX UX_Reviews_RepositoryPR ON dbo.Reviews(RepositoryKey,PullRequestNumber)');
DROP TABLE #RepositoryState;
COMMIT;
