using System.Data;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using SmartPRReview.Application.Reviews;

namespace SmartPRReview.Infrastructure.Persistence;

public sealed class SqlAuditStore(string connectionString)
{
    // Fixed identifiers and types: never build SQL identifiers from request data.
    public static readonly IReadOnlyDictionary<string, string> Columns = new Dictionary<string, string>
    {
        ["runs"] = "schema_version:nvarchar(16);repository:nvarchar(2048);started_at_utc:datetimeoffset;finished_at_utc:datetimeoffset;status:nvarchar(32);cohort_listing_complete:bit;provider:nvarchar(128);classification_model:nvarchar(256);review_model:nvarchar(256)",
        ["prs"] = "schema_version:nvarchar(16);repository:nvarchar(2048);pr_number:int;title:nvarchar(max);url:nvarchar(2048);state:nvarchar(32);draft:bit;merged:bit;created_at_utc:datetimeoffset;merged_at_utc:datetimeoffset;closed_at_utc:datetimeoffset;hours_to_merge:float;review_id:uniqueidentifier;review_status:nvarchar(32);verdict:nvarchar(32);recommendation:nvarchar(64);provider:nvarchar(128);classification_model:nvarchar(256);review_model:nvarchar(256);base_sha:nvarchar(64);head_sha:nvarchar(64);category:nvarchar(128);classification_confidence:float;technologies:nvarchar(max);additions:int;deletions:int;churn:bigint;changed_files:int;commits:int;findings:int;critical:int;high:int;findings_per_1000_changed_lines:float;execution_status:nvarchar(32);limitation_count:int;duration_ms:bigint;input_tokens:bigint;output_tokens:bigint;estimated_cost_usd:decimal(28,12);error:nvarchar(max);summary:nvarchar(max);human_verdict:nvarchar(128);human_reviewer_id:nvarchar(256);human_notes:nvarchar(max);protocol_version:nvarchar(32);protocol_hash:char(64);reviewable_files:int;excluded_files:int;planned_blocks:int;completed_blocks:int;reused_blocks:int;response_cache_hits:int;token_count_cache_hits:int",
        ["metrics"] = "schema_version:nvarchar(16);repository:nvarchar(2048);metric:nvarchar(128);value:float;numerator:float;denominator:float",
        ["findings"] = "schema_version:nvarchar(16);repository:nvarchar(2048);pr_number:int;review_id:uniqueidentifier;finding_id:nvarchar(128);category:nvarchar(128);severity:nvarchar(32);confidence:float;file:nvarchar(2048);line:int;message:nvarchar(max);human_valid:bit;human_reviewer_id:nvarchar(256);human_notes:nvarchar(max)",
        ["usage"] = "schema_version:nvarchar(16);repository:nvarchar(2048);pr_number:int;review_id:uniqueidentifier;stage:nvarchar(256);provider:nvarchar(128);model:nvarchar(256);input_tokens:bigint;cached_input_tokens:bigint;output_tokens:bigint;estimated_cost_usd:decimal(28,12);duration_ms:bigint;input_characters:int;request_bytes:int;reserved_input_tokens:int",
        ["limitations"] = "schema_version:nvarchar(16);repository:nvarchar(2048);pr_number:int;review_id:uniqueidentifier;scope:nvarchar(256);message:nvarchar(max)",
        ["skills"] = "schema_version:nvarchar(16);repository:nvarchar(2048);pr_number:int;review_id:uniqueidentifier;skill_id:nvarchar(256);version:nvarchar(128);hash:nvarchar(256)"
    };

    public static string Table(string key) => key switch
    {
        "runs" => "AuditRuns", "prs" => "AuditPullRequests", "metrics" => "AuditMetrics",
        "findings" => "AuditFindings", "usage" => "AuditUsage", "limitations" => "AuditLimitations",
        "skills" => "AuditSkills", _ => throw new ArgumentException("Unknown audit table.")
    };

    public async Task SaveAsync(Guid runId, IReadOnlyDictionary<string, JsonElement> tables, CancellationToken ct)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync(ct);
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        var repository = "https://github.com/" + ReviewReuse.RepositoryKey(tables["runs"][0].GetProperty("repository").GetString()!);
        await using var scope = new SqlCommand("SELECT TOP(1) run_id FROM dbo.AuditRuns WITH (UPDLOCK,HOLDLOCK) WHERE repository=@repo ORDER BY saved_at_utc DESC", connection, transaction);
        scope.Parameters.AddWithValue("@repo", repository);
        if (await scope.ExecuteScalarAsync(ct) is Guid existing) runId = existing;
        await using var createChanged = new SqlCommand("CREATE TABLE #ChangedPrs(pr_number int NOT NULL PRIMARY KEY)", connection, transaction);
        await createChanged.ExecuteNonQueryAsync(ct);
        await using var changed = new SqlCommand("""
            INSERT #ChangedPrs SELECT DISTINCT source.pr_number
            FROM OPENJSON(@prs) WITH (pr_number int, review_status nvarchar(32)) source
            WHERE source.review_status <> 'Pending' AND NOT EXISTS
                (SELECT 1 FROM dbo.AuditPullRequests p WHERE p.run_id=@id AND p.pr_number=source.pr_number AND p.review_status='Completed');
            """, connection, transaction);
        changed.Parameters.AddWithValue("@prs", tables["prs"].GetRawText());
        changed.Parameters.AddWithValue("@id", runId);
        await changed.ExecuteNonQueryAsync(ct);
        foreach (var (key, specification) in Columns)
        {
            var fields = specification.Split(';').Select(field => field.Split(':')).ToArray();
            var names = string.Join(",", fields.Select(f => $"[{f[0]}]"));
            var sourceNames = string.Join(",", fields.Select(f => f[0] == "repository" ? "@repo AS [repository]" : $"[{f[0]}]"));
            var projection = string.Join(",", fields.Select(f => $"[{f[0]}] {f[1]} '$.{f[0]}'"));
            string sql;
            if (key is "runs" or "prs")
            {
                var match = key == "prs" ? " AND target.pr_number=source.pr_number" : "";
                var condition = key == "prs" ? " AND ISNULL(target.review_status,'')<>'Completed' AND (source.review_status<>'Pending' OR ISNULL(target.review_status,'Pending')='Pending')" : "";
                var updates = string.Join(",", fields.Where(f => !f[0].StartsWith("human_", StringComparison.Ordinal)).Select(f => $"target.[{f[0]}]=source.[{f[0]}]"));
                sql = $"""
                    MERGE dbo.[{Table(key)}] WITH (HOLDLOCK) AS target
                    USING (SELECT @id AS run_id,{sourceNames} FROM OPENJSON(@rows) WITH ({projection})) AS source
                    ON target.run_id=source.run_id{match}
                    WHEN MATCHED{condition} THEN UPDATE SET {updates}
                    WHEN NOT MATCHED THEN INSERT (run_id,{names}) VALUES (source.run_id,{string.Join(",", fields.Select(f => $"source.[{f[0]}]"))});
                    """;
            }
            else
                sql = key == "metrics"
                    ? $"DELETE dbo.[{Table(key)}] WHERE run_id=@id; INSERT dbo.[{Table(key)}] (run_id,{names}) SELECT @id,{sourceNames} FROM OPENJSON(@rows) WITH ({projection});"
                    : $"DELETE dbo.[{Table(key)}] WHERE run_id=@id AND pr_number IN (SELECT pr_number FROM #ChangedPrs); INSERT dbo.[{Table(key)}] (run_id,{names}) SELECT @id,{sourceNames} FROM OPENJSON(@rows) WITH ({projection}) WHERE pr_number IN (SELECT pr_number FROM #ChangedPrs);";
            await using var command = new SqlCommand(sql, connection, transaction);
            command.Parameters.AddWithValue("@repo", repository);
            command.Parameters.Add("@id", SqlDbType.UniqueIdentifier).Value = runId;
            command.Parameters.Add("@rows", SqlDbType.NVarChar, -1).Value = tables[key].GetRawText();
            await command.ExecuteNonQueryAsync(ct);
        }
        await transaction.CommitAsync(ct);
    }
}
