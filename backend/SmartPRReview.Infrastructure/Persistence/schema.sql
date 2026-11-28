IF OBJECT_ID(N'dbo.Reviews', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.Reviews (
        Id uniqueidentifier NOT NULL PRIMARY KEY,
        Status nvarchar(32) NOT NULL,
        UpdatedAt datetimeoffset NOT NULL,
        Payload nvarchar(max) NOT NULL,
        RepositoryKey nvarchar(450) NULL,
        PullRequestNumber int NULL
    );
END;
IF OBJECT_ID(N'dbo.GitHubResponses', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.GitHubResponses (
        CacheKey char(64) NOT NULL PRIMARY KEY,
        StatusCode int NOT NULL,
        ContentType nvarchar(256) NULL,
        Payload varbinary(max) NOT NULL,
        ExpiresAt datetimeoffset NOT NULL
    );
    CREATE INDEX IX_GitHubResponses_ExpiresAt ON dbo.GitHubResponses(ExpiresAt);
END;
