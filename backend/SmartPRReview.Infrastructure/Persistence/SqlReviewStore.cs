using System.Data;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using SmartPRReview.Application.Abstractions;
using SmartPRReview.Domain.Reviews;
using SmartPRReview.Application.Reviews;

namespace SmartPRReview.Infrastructure.Persistence;

public sealed class SqlReviewStore(string connectionString) : IReviewStore
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    public async Task<bool> IsKnownMergedAsync(RepositoryReference repository, CancellationToken cancellationToken)
    {
        await using var connection = new SqlConnection(connectionString); await connection.OpenAsync(cancellationToken);
        await using var command = new SqlCommand("SELECT JSON_VALUE(Payload,'$.pullRequest.isMerged') FROM dbo.Reviews WHERE RepositoryKey=@repo AND PullRequestNumber=@number", connection);
        command.Parameters.AddWithValue("@repo", ReviewReuse.RepositoryKey(repository.Location));
        command.Parameters.AddWithValue("@number", (object?)repository.PullRequestNumber ?? DBNull.Value);
        return await command.ExecuteScalarAsync(cancellationToken) is string value && value == "true";
    }
    public async Task<Review?> FindLatestAsync(RepositoryReference repository, CancellationToken cancellationToken)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new SqlCommand("SELECT TOP(1) Payload FROM dbo.Reviews WHERE RepositoryKey=@repo AND PullRequestNumber=@number ORDER BY UpdatedAt DESC", connection);
        command.Parameters.AddWithValue("@repo", ReviewReuse.RepositoryKey(repository.Location));
        command.Parameters.AddWithValue("@number", (object?)repository.PullRequestNumber ?? DBNull.Value);
        return await command.ExecuteScalarAsync(cancellationToken) is string payload ? JsonSerializer.Deserialize<Review>(payload, Json) : null;
    }
    public async Task<IReadOnlyCollection<int>> CompletedNumbersAsync(string repositoryLocation, CancellationToken cancellationToken)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new SqlCommand("SELECT PullRequestNumber FROM dbo.Reviews WHERE RepositoryKey=@repo AND Status='Completed' AND JSON_VALUE(Payload,'$.pullRequest.isMerged')='true'", connection);
        command.Parameters.AddWithValue("@repo", ReviewReuse.RepositoryKey(repositoryLocation));
        var numbers = new HashSet<int>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            if (!reader.IsDBNull(0)) numbers.Add(reader.GetInt32(0));
        return numbers;
    }
    public async Task<Review?> FindCompletedAsync(RepositoryReference repository, AiSelection selection, CancellationToken cancellationToken)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new SqlCommand("""
            SELECT Payload FROM dbo.Reviews
            WHERE Status='Completed' AND RepositoryKey=@repo AND PullRequestNumber=@number
            ORDER BY UpdatedAt DESC, Id DESC
            """, connection);
        command.Parameters.Add("@repo", SqlDbType.NVarChar, 450).Value = ReviewReuse.RepositoryKey(repository.Location);
        command.Parameters.Add("@number", SqlDbType.Int).Value = (object?)repository.PullRequestNumber ?? DBNull.Value;
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            var review = JsonSerializer.Deserialize<Review>(reader.GetString(0), Json);
            if (review is not null && ReviewReuse.Matches(review, repository, selection)) return review;
        }
        return null;
    }
    public async Task<Review?> GetAsync(Guid reviewId, CancellationToken cancellationToken)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new SqlCommand("SELECT Payload FROM dbo.Reviews WHERE Id = @id", connection);
        command.Parameters.Add("@id", SqlDbType.UniqueIdentifier).Value = reviewId;
        var payload = await command.ExecuteScalarAsync(cancellationToken) as string;
        return payload is null ? null : JsonSerializer.Deserialize<Review>(payload, Json);
    }

    public async Task SetAsync(Review review, CancellationToken cancellationToken)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = new SqlCommand("""
            SET XACT_ABORT ON;
            BEGIN TRANSACTION;
            IF EXISTS (SELECT 1 FROM dbo.Reviews WITH (UPDLOCK,SERIALIZABLE) WHERE RepositoryKey=@repo AND PullRequestNumber=@number AND Status='Completed' AND Id<>@id)
            BEGIN COMMIT; RETURN; END;
            DELETE dbo.Reviews WHERE RepositoryKey=@repo AND PullRequestNumber=@number AND Id<>@id;
            UPDATE dbo.Reviews WITH (UPDLOCK, SERIALIZABLE)
            SET Status=@status, UpdatedAt=@updated, Payload=@payload, RepositoryKey=@repo, PullRequestNumber=@number WHERE Id=@id;
            IF @@ROWCOUNT=0
                INSERT dbo.Reviews(Id, Status, UpdatedAt, Payload, RepositoryKey, PullRequestNumber) VALUES(@id,@status,@updated,@payload,@repo,@number);
            COMMIT;
            """, connection);
        command.Parameters.Add("@id", SqlDbType.UniqueIdentifier).Value = review.Id;
        command.Parameters.Add("@repo", SqlDbType.NVarChar, 450).Value = ReviewReuse.RepositoryKey(review.Repository.Location);
        command.Parameters.Add("@number", SqlDbType.Int).Value = (object?)review.Repository.PullRequestNumber ?? DBNull.Value;
        command.Parameters.Add("@status", SqlDbType.NVarChar, 32).Value = review.Status.ToString();
        command.Parameters.Add("@updated", SqlDbType.DateTimeOffset).Value = review.UpdatedAt;
        command.Parameters.Add("@payload", SqlDbType.NVarChar, -1).Value = JsonSerializer.Serialize(review, Json);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }
}
