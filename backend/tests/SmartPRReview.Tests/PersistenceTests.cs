using System.Net;
using System.Text.Json;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using SmartPRReview.Api.Controllers;
using Microsoft.Data.SqlClient;
using SmartPRReview.Domain.Reviews;
using SmartPRReview.Infrastructure.GitHub;
using SmartPRReview.Infrastructure.Persistence;
using SmartPRReview.Application.Reviews;
using Xunit;

namespace SmartPRReview.Tests;

public sealed class PersistenceTests
{
    [Fact]
    public async Task RepositoryHasOneStateAndCompletedPRsCannotBeOverwritten()
    {
        var connection = TestConnection();
        if (string.IsNullOrWhiteSpace(connection)) return;
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        var repository = $"https://github.com/test/{first}";
        var store = new SqlAuditStore(connection);
        Dictionary<string, JsonElement> Snapshot(Guid id, string reviewStatus, DateTimeOffset started)
        {
            var tables = SqlAuditStore.Columns.Keys.ToDictionary(key => key, _ => JsonSerializer.SerializeToElement(Array.Empty<object>()));
            tables["runs"] = JsonSerializer.SerializeToElement(new[] { new { run_id = id, repository, status = "running", started_at_utc = started } });
            tables["prs"] = JsonSerializer.SerializeToElement(new[] { new { run_id = id, repository, pr_number = 1, review_status = reviewStatus } });
            return tables;
        }
        await using var sql = new SqlConnection(connection);
        await sql.OpenAsync();
        try
        {
            await store.SaveAsync(first, Snapshot(first, "Failed", DateTimeOffset.UtcNow.AddMinutes(-1)), default);
            await store.SaveAsync(second, Snapshot(second, "Pending", DateTimeOffset.UtcNow), default);
            await using var read = new SqlCommand("SELECT review_status FROM dbo.AuditPullRequests WHERE repository=@repo", sql);
            read.Parameters.AddWithValue("@repo", repository);
            Assert.Equal("Failed", await read.ExecuteScalarAsync());
            await store.SaveAsync(second, Snapshot(second, "Completed", DateTimeOffset.UtcNow), default);
            await store.SaveAsync(second, Snapshot(second, "Failed", DateTimeOffset.UtcNow), default);
            Assert.Equal("Completed", await read.ExecuteScalarAsync());
            await using var count = new SqlCommand("SELECT COUNT(*) FROM dbo.AuditPullRequests WHERE repository=@repo", sql);
            count.Parameters.AddWithValue("@repo", repository);
            Assert.Equal(1, await count.ExecuteScalarAsync());
            await using var scopes = new SqlCommand("SELECT COUNT(*) FROM dbo.AuditRuns WHERE repository=@repo", sql);
            scopes.Parameters.AddWithValue("@repo", repository);
            Assert.Equal(1, await scopes.ExecuteScalarAsync());
            await using var history = new SqlCommand("SELECT OBJECT_ID('dbo.AuditPullRequestHistory')", sql);
            Assert.Equal(DBNull.Value, await history.ExecuteScalarAsync());

        }
        finally
        {
            foreach (var key in SqlAuditStore.Columns.Keys.Reverse())
            {
                await using var cleanup = new SqlCommand($"DELETE dbo.[{SqlAuditStore.Table(key)}] WHERE run_id IN (@first,@second)", sql);
                cleanup.Parameters.AddWithValue("@first", first);
                cleanup.Parameters.AddWithValue("@second", second);
                await cleanup.ExecuteNonQueryAsync();
            }
        }
    }

    private static string? TestConnection()
    {
        var connection = Environment.GetEnvironmentVariable("SMARTPR_TEST_SQL");
        if (string.IsNullOrWhiteSpace(connection)) return null;
        var database = new SqlConnectionStringBuilder(connection).InitialCatalog;
        if (!database.EndsWith("_Tests", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("SMARTPR_TEST_SQL must target a dedicated database ending in _Tests. Real data databases are not allowed.");
        return connection;
    }

    [Fact]
    public async Task AuditApiRejectsRowsFromAnotherRunBeforeWriting()
    {
        var id = Guid.NewGuid();
        var tables = SqlAuditStore.Columns.Keys.ToDictionary(key => key, _ => JsonSerializer.SerializeToElement(Array.Empty<object>()));
        tables["runs"] = JsonSerializer.SerializeToElement(new[] { new { run_id = id, repository = "https://github.com/test/audit", status = "completed" } });
        tables["prs"] = JsonSerializer.SerializeToElement(new[] { new { run_id = Guid.NewGuid(), pr_number = 1 } });
        var controller = new AuditsController(new ConfigurationBuilder().Build(), NullLogger<AuditsController>.Instance);
        var result = Assert.IsType<ObjectResult>(await controller.Save(new SaveAuditRequest(id, tables), default));
        Assert.Equal(400, result.StatusCode);
        tables["prs"] = JsonSerializer.SerializeToElement(Array.Empty<object>());
        result = Assert.IsType<ObjectResult>(await controller.Save(new SaveAuditRequest(id, tables), default));
        Assert.Equal(503, result.StatusCode);
    }

    [Fact]
    public async Task SqlAuditIsAtomicAndRepeatedSavesPreserveHumanAnnotations()
    {
        var connection = TestConnection();
        if (string.IsNullOrWhiteSpace(connection)) return;
        var id = Guid.NewGuid();
        var tables = SqlAuditStore.Columns.Keys.ToDictionary(key => key, _ => JsonSerializer.SerializeToElement(Array.Empty<object>()));
        tables["runs"] = JsonSerializer.SerializeToElement(new[] { new { run_id = id, repository = "https://github.com/test/audit", status = "running" } });
        tables["prs"] = JsonSerializer.SerializeToElement(new[] { new { run_id = id, pr_number = 1, title = "=1+1", review_status = "Failed", verdict = "pending", estimated_cost_usd = (decimal?)null } });
        var text = new string('x', 40000);
        tables["findings"] = JsonSerializer.SerializeToElement(new[] { new { run_id = id, pr_number = 1, finding_id = $"{id}:1:1", message = text } });
        await using var sql = new SqlConnection(connection);
        await sql.OpenAsync();
        try
        {
            var store = new SqlAuditStore(connection);
            // Bad GUID in the last table must roll back all earlier inserts.
            tables["skills"] = JsonSerializer.SerializeToElement(new[] { new { pr_number = 1, review_id = "invalid" } });
            await Assert.ThrowsAsync<SqlException>(() => store.SaveAsync(id, tables, default));
            await using var absent = new SqlCommand("SELECT COUNT(*) FROM dbo.AuditRuns WHERE run_id=@id", sql);
            absent.Parameters.AddWithValue("@id", id);
            Assert.Equal(0, await absent.ExecuteScalarAsync());
            tables["skills"] = JsonSerializer.SerializeToElement(Array.Empty<object>());
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["ConnectionStrings:SmartPRResult"] = connection }).Build();
            var controller = new AuditsController(configuration, NullLogger<AuditsController>.Instance);
            Assert.IsType<OkObjectResult>(await controller.Save(new SaveAuditRequest(id, tables), default));
            await using var annotate = new SqlCommand("UPDATE dbo.AuditPullRequests SET human_notes=N'checked' WHERE run_id=@id", sql);
            annotate.Parameters.AddWithValue("@id", id);
            await annotate.ExecuteNonQueryAsync();
            tables["runs"] = JsonSerializer.SerializeToElement(new[] { new { run_id = id, repository = "https://github.com/test/audit", status = "completed" } });
            tables["prs"] = JsonSerializer.SerializeToElement(new[] { new { run_id = id, pr_number = 1, title = "=1+1 updated", review_status = "Completed", verdict = "correct", estimated_cost_usd = (decimal?)null,
                protocol_version = "efficient-v3", protocol_hash = new string('a', 64), reviewable_files = 1, excluded_files = 0, planned_blocks = 1, completed_blocks = 1, reused_blocks = 0 } });
            tables["usage"] = JsonSerializer.SerializeToElement(new[] { new { run_id = id, pr_number = 1, stage = "classification", input_characters = 2100, request_bytes = 3000, reserved_input_tokens = 1000 } });
            await store.SaveAsync(id, tables, default);
            await store.SaveAsync(id, tables, default);
            await using var read = new SqlCommand("SELECT title, estimated_cost_usd, human_notes FROM dbo.AuditPullRequests WHERE run_id=@id", sql);
            read.Parameters.AddWithValue("@id", id);
            await using (var reader = await read.ExecuteReaderAsync())
            {
                Assert.True(await reader.ReadAsync());
                Assert.Equal("=1+1 updated", reader.GetString(0));
                Assert.True(reader.IsDBNull(1));
                Assert.Equal("checked", reader.GetString(2));
                Assert.False(await reader.ReadAsync());
            }
            await using var finding = new SqlCommand("SELECT message FROM dbo.AuditFindings WHERE run_id=@id", sql);
            finding.Parameters.AddWithValue("@id", id);
            Assert.Equal(text, await finding.ExecuteScalarAsync());
            await using var count = new SqlCommand("SELECT COUNT(*) FROM dbo.AuditFindings WHERE run_id=@id", sql);
            count.Parameters.AddWithValue("@id", id);
            Assert.Equal(1, await count.ExecuteScalarAsync());
            await using var metrics = new SqlCommand("SELECT protocol_version FROM dbo.AuditPullRequests WHERE run_id=@id; SELECT input_characters FROM dbo.AuditUsage WHERE run_id=@id;", sql);
            metrics.Parameters.AddWithValue("@id", id);
            await using (var telemetry = await metrics.ExecuteReaderAsync())
            {
                Assert.True(await telemetry.ReadAsync()); Assert.Equal("efficient-v3", telemetry.GetString(0));
                Assert.True(await telemetry.NextResultAsync()); Assert.True(await telemetry.ReadAsync()); Assert.Equal(2100, telemetry.GetInt32(0));
            }
            tables["runs"] = JsonSerializer.SerializeToElement(new[] { new { run_id = id, repository = "https://github.com/test/audit", status = "running" } });
            await store.SaveAsync(id, tables, default);
            await using var state = new SqlCommand("SELECT status FROM dbo.AuditRuns WHERE run_id=@id", sql);
            state.Parameters.AddWithValue("@id", id);
            Assert.Equal("running", await state.ExecuteScalarAsync());
        }
        finally
        {
            foreach (var table in SqlAuditStore.Columns.Keys.Reverse())
            {
                await using var cleanup = new SqlCommand($"DELETE dbo.[{SqlAuditStore.Table(table)}] WHERE run_id=@id", sql);
                cleanup.Parameters.AddWithValue("@id", id);
                await cleanup.ExecuteNonQueryAsync();
            }
        }
    }
    [Theory]
    [InlineData("https://api.github.com/repos/o/r/contents/a?ref=0123456789012345678901234567890123456789", true)]
    [InlineData("https://api.github.com/repos/o/r/contents/a?ref=main", false)]
    [InlineData("https://api.github.com/repos/o/r/pulls/1", false)]
    public void OnlyPinnedContentIsReusable(string uri, bool expected) =>
        Assert.Equal(expected, GitHubPersistenceHandler.IsImmutable(new Uri(uri)));

    [Theory]
    [InlineData(429)]
    [InlineData(403)]
    public async Task RateLimitIncludesResetAndDoesNotRetry(int status)
    {
        var calls = 0;
        using var client = new HttpClient(new GitHubPersistenceHandler(null, new GitHubRateLimitGate(TimeSpan.Zero)) { InnerHandler = new Handler(_ =>
        {
            calls++;
            var response = new HttpResponseMessage((HttpStatusCode)status);
            response.Headers.Add("X-RateLimit-Remaining", "0");
            response.Headers.Add("X-RateLimit-Reset", "2000000000");
            return response;
        }) });
        var error = await Assert.ThrowsAsync<ReviewProcessingException>(() => client.GetAsync("https://api.github.com/repos/o/r/pulls/1"));
        Assert.Contains("2000000000", error.Message);
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task SqlRoundTripAndPinnedContentReuse()
    {
        var connection = TestConnection();
        if (string.IsNullOrWhiteSpace(connection)) return; // Explicit opt-in for real SQL Server.
        var id = Guid.NewGuid();
        var uri = $"https://api.github.com/repos/o/r/contents/{id}?ref=0123456789012345678901234567890123456789";
        string CacheKey(string authorization) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(uri + "\n" + authorization + "\n")));
        var review = Review.Create(id, new RepositoryReference(RepositoryProvider.GitHub, "https://github.com/o/r", 1, null, null), DateTimeOffset.UtcNow);
        try
        {
            await new SqlReviewStore(connection).SetAsync(review.Fail("partial", DateTimeOffset.UtcNow), default);
            var loaded = await new SqlReviewStore(connection).GetAsync(id, default);
            Assert.Equal(ReviewStatus.Failed, loaded!.Status);
            Assert.Equal("partial", loaded.Error);
            var ai = new AiReview { Selection = new("OpenAI", "model", "model"), Recommendation = "Approve" };
            ai.Specialists.Add(new("general", "saved report", [], ["saved limitation"]));
            ai.Usage.Add(new("general", "OpenAI", "model", 100, 0, 10, 0.001m, 1));
            ai.Skills.Add(new("core", "1", "saved hash"));
            ai.Limitations.Add("saved limitation");
            var completed = review.Complete("saved result", PipelineTests.Context().Snapshot, [], DateTimeOffset.UtcNow) with { Ai = ai };
            await new SqlReviewStore(connection).SetAsync(completed, default);
            var reused = await new SqlReviewStore(connection).FindCompletedAsync(review.Repository with { Location = "git@github.com:O/R.git" }, ai.Selection!, default);
            Assert.Equal(id, reused!.Id);
            Assert.Single(reused.Ai!.Specialists);
            Assert.Single(reused.Ai.Usage);
            Assert.Single(reused.Ai.Skills);
            Assert.Single(reused.Ai.Limitations);
            Assert.NotNull(await new SqlReviewStore(connection).FindCompletedAsync(review.Repository, ai.Selection! with { ReviewModel = "different" }, default));
            var calls = 0;
            using var client = new HttpClient(new GitHubPersistenceHandler(connection) { InnerHandler = new Handler(_ =>
            {
                calls++;
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("pinned content") };
            }) });
            Assert.Equal("pinned content", await client.GetStringAsync(uri));
            Assert.Equal("pinned content", await client.GetStringAsync(uri));
            Assert.Equal(1, calls);
            client.DefaultRequestHeaders.Authorization = new("Bearer", "different-test-principal");
            await client.GetStringAsync(uri);
            Assert.Equal(2, calls);
        }
        finally
        {
            await using var sql = new SqlConnection(connection);
            await sql.OpenAsync();
            await using var command = new SqlCommand("DELETE dbo.GitHubResponses WHERE CacheKey IN (@anonymous, @authenticated); DELETE dbo.Reviews WHERE Id=@id;", sql);
            command.Parameters.AddWithValue("@id", id);
            command.Parameters.AddWithValue("@anonymous", CacheKey(""));
            command.Parameters.AddWithValue("@authenticated", CacheKey("Bearer different-test-principal"));
            await command.ExecuteNonQueryAsync();
        }
    }

    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => Task.FromResult(respond(request));
    }
}
