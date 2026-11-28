-- The existing records are preserved for cost/accountability, not reanalyzed.
-- Join related tables to this flag when preparing the merged-PR study dataset.
IF COL_LENGTH(N'dbo.AuditPullRequests',N'study_eligible') IS NULL
    ALTER TABLE dbo.AuditPullRequests ADD study_eligible AS CONVERT(bit,CASE WHEN merged=1 THEN 1 ELSE 0 END);
