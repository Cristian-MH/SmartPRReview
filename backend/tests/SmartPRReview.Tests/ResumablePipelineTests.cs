using System.Net;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;
using SmartPRReview.Application.Abstractions;
using SmartPRReview.Application.AI;
using SmartPRReview.Application.Reviews;
using SmartPRReview.Domain.Reviews;
using SmartPRReview.Infrastructure.AI;
using SmartPRReview.Infrastructure.Caching;
using SmartPRReview.Infrastructure.GitHub;
using SmartPRReview.Infrastructure.Persistence;
using Xunit;

namespace SmartPRReview.Tests;

public sealed class ResumablePipelineTests
{
    private sealed class Client : IAiModelClient
    {
        public string Provider => "OpenAI";
        public bool InvalidEvidence, Uncertain, FailMiddle;
        public List<AiRequest> Calls = [];
        private readonly PipelineTests.ScriptedClient inner = new();
        public Task<int> CountInputAsync(AiRequest r, CancellationToken ct) => Task.FromResult(Math.Max(100, r.Input.Length / 3 + 1000));
        public Task<int?> CountTextAsync(string model, string text, CancellationToken ct) => Task.FromResult<int?>(text.Length / 3);
        public async Task<AiResponse> CompleteAsync(AiRequest r, CancellationToken ct)
        {
            Calls.Add(r);
            var classification = r.Schema.GetProperty("properties").TryGetProperty("category", out _);
            if (!classification && FailMiddle && r.Input.Contains("segment 1000", StringComparison.Ordinal)) throw new AiRequestException("Simulated unavailable specialist");
            var response = await inner.CompleteAsync(r, ct);
            if (classification && Uncertain) return response with { Json = """{"category":null,"rationale":"Sin evidencia de intención suficiente","scope":"Cambio ambiguo","evidence":[],"confidence":0}""" };
            if (classification && InvalidEvidence && !r.Input.Contains("CORRECCIÓN", StringComparison.Ordinal)) return response with { Json = response.Json!.Replace("a.cs", "fabricated.cs", StringComparison.Ordinal) };
            return response;
        }
    }
    private sealed class Source(ReviewContext context, bool rejectCollect = false) : IPullRequestContextProvider
    {
        public int Collections;
        public Task<ReviewContext> CollectAsync(RepositoryReference repository, string? token, CancellationToken ct)
        { Collections++; if (rejectCollect) throw new InvalidOperationException("Context must be recovered from SQL"); return Task.FromResult(context); }
        public Task<SourceFile?> ReadAsync(ReviewContext c, string path, string revision, string? token, CancellationToken ct) => Task.FromResult(c.Sources.FirstOrDefault(s => s.Path == path && s.Revision == revision));
        public Task<byte[]> ArchiveAsync(ReviewContext c, string? token, CancellationToken ct) => throw new NotSupportedException();
    }
    private static ReviewService Service(IReviewStore store, Client client, Source source, ReviewLimits? limits = null)
    {
        var registry = new AiRegistry(AiTests.OptionsFor("OpenAI"), [client]);
        var pipeline = new ReviewPipeline(registry, source, new FileSystemSkillCatalog(), new PipelineTests.Runner("Passed"), new ToonInputFormatter(), limits ?? new(), store, TimeProvider.System);
        return new(store, registry, pipeline, TimeProvider.System, new AiRequestCredentials(), new ApiTests.RevisionClient());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InvalidEvidenceGetsOneRepairAndUncertaintyDoesNotAbortCodeReview(bool uncertain)
    {
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var store = new InMemoryReviewStore(cache, Options.Create(new ReviewCacheOptions()));
        var client = new Client { InvalidEvidence = !uncertain, Uncertain = uncertain };
        var result = await Service(store, client, new Source(PipelineTests.Context())).CreateAsync(new(PipelineTests.NewReview().Repository), default);
        Assert.Equal(ReviewStatus.Completed, result.Status);
        Assert.Equal(uncertain ? 2 : 3, client.Calls.Count);
        if (uncertain) { Assert.Null(result.Ai!.Classification!.Category); Assert.Equal("NeedsHumanReview", result.Ai.Recommendation); }
        else Assert.Equal("a.cs", Assert.Single(result.Ai!.Classification!.Evidence));
    }

    [Fact]
    public async Task HugeMetadataDoesNotExceedClassificationBudget()
    {
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var store = new InMemoryReviewStore(cache, Options.Create(new ReviewCacheOptions()));
        var original = PipelineTests.Context();
        var context = new ReviewContext(original.Snapshot with { Description = new string('x', 2_000_000) });
        context.Sources.AddRange(original.Sources);
        context.Commits.AddRange(Enumerable.Repeat(new string('y', 10000), 300));
        var client = new Client();
        var result = await Service(store, client, new Source(context)).CreateAsync(new(PipelineTests.NewReview().Repository), default);
        Assert.Equal(ReviewStatus.Completed, result.Status);
        Assert.True(client.Calls[0].Input.Length < 12000);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FailedChunkResumesWithSameIdWithoutRepeatingClassificationContextOrSuccessfulChunks(bool useSql)
    {
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var connection = Environment.GetEnvironmentVariable("SMARTPR_TEST_SQL");
        if (useSql && string.IsNullOrWhiteSpace(connection)) return;
        if (useSql && !new SqlConnectionStringBuilder(connection).InitialCatalog.EndsWith("_Tests", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Use an isolated _Tests database.");
        IReviewStore store = useSql ? new SqlReviewStore(connection!) : new InMemoryReviewStore(cache, Options.Create(new ReviewCacheOptions()));
        var original = PipelineTests.Context();
        var context = new ReviewContext(original.Snapshot with { Files = [original.Snapshot.Files.First() with { Patch = new string('x', 2500) }] });
        context.Sources.AddRange(original.Sources);
        var command = new CreateReviewCommand(PipelineTests.NewReview().Repository with { Location = $"https://github.com/test/resume-{Guid.NewGuid():N}" });
        try
        {
        var firstClient = new Client { FailMiddle = true };
        var first = await Service(store, firstClient, new Source(context), new() { ChunkCharacters = 1000, PackBlocks = false }).CreateAsync(command, default);
        Assert.Equal(ReviewStatus.Failed, first.Status);
        Assert.Equal(2, first.Checkpoint!.Batches.Count);
        if (useSql) store = new SqlReviewStore(connection!); // Simulate a fresh process reading durable state.
        var secondClient = new Client();
        var source = new Source(context, rejectCollect: true);
        var second = await Service(store, secondClient, source, new() { ChunkCharacters = 1000, PackBlocks = false }).CreateAsync(command, default);
        Assert.Equal(ReviewStatus.Completed, second.Status);
        Assert.Equal(first.Id, second.Id);
        Assert.Single(secondClient.Calls);
        Assert.Equal(0, source.Collections);
        Assert.Equal(3, second.Checkpoint!.Batches.Count);
        Assert.Equal(1, second.Ai!.Usage.Count(u => u.Stage == "classification"));
        }
        finally
        {
            if (useSql)
            {
                await using var sql = new SqlConnection(connection); await sql.OpenAsync();
                await using var cleanup = new SqlCommand("DELETE dbo.Reviews WHERE RepositoryKey=@repo", sql);
                cleanup.Parameters.AddWithValue("@repo", ReviewReuse.RepositoryKey(command.Repository.Location));
                await cleanup.ExecuteNonQueryAsync();
            }
        }
    }

    [Fact]
    public async Task GitHubWaitsForResetAndCancellationWorksWithoutRealSleeping()
    {
        var waits = new List<TimeSpan>(); var calls = 0;
        var gate = new GitHubRateLimitGate(delay: (duration, ct) => { waits.Add(duration); ct.ThrowIfCancellationRequested(); return Task.CompletedTask; });
        using var request = new HttpRequestMessage(HttpMethod.Get, "https://api.github.com/repos/test/r");
        using var response = await gate.SendAsync(request, () =>
        {
            calls++;
            var result = new HttpResponseMessage(calls == 1 ? HttpStatusCode.TooManyRequests : HttpStatusCode.OK);
            if (calls == 1) result.Headers.RetryAfter = new(TimeSpan.FromSeconds(2));
            return Task.FromResult(result);
        }, default);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(2, calls);
        Assert.InRange(Assert.Single(waits).TotalSeconds, 1, 3);
        using var cancel = new CancellationTokenSource();
        var cancelling = new GitHubRateLimitGate(delay: (_, _) => { cancel.Cancel(); return Task.FromCanceled(cancel.Token); });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelling.SendAsync(request, () =>
        {
            var result = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
            result.Headers.RetryAfter = new(TimeSpan.FromMinutes(1)); return Task.FromResult(result);
        }, cancel.Token));
    }
}
