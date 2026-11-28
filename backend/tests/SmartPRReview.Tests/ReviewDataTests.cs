using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;
using SmartPRReview.Application.Abstractions;
using SmartPRReview.Domain.Reviews;
using SmartPRReview.Infrastructure.Caching;
using System.Text.Json;
using Xunit;

namespace SmartPRReview.Tests;

public sealed class ReviewDataTests
{
    [Fact]
    public async Task LargeReviewIsReadByPagesWithoutLeakingCheckpointOrRepeatingAi()
    {
        using var memory = new MemoryCache(new MemoryCacheOptions());
        var store = new InMemoryReviewStore(memory, Options.Create(new ReviewCacheOptions()));
        var original = PipelineTests.Context().Snapshot;
        var patch = new string('p', 9 * 1024 * 1024);
        var review = PipelineTests.NewReview().Complete("durable report", original with { Files = [original.Files.First() with { Patch = patch }] }, [], DateTimeOffset.UtcNow)
            with { Checkpoint = new ReviewCheckpoint { Sources = [new("secret.cs", "head", "INTERNAL-SOURCE-MUST-NOT-BE-SENT")] },
                Ai = new AiReview { Execution = new("Passed", "Saved execution", [new("tests", "Passed", 0, new string('l', 3_000_000))]) } };
        await store.SetAsync(review, default);
        await using var app = new WebApplicationFactory<Program>().WithWebHostBuilder(builder => builder.ConfigureServices(services =>
        { services.RemoveAll<IReviewStore>(); services.AddSingleton<IReviewStore>(store); }));
        using var client = app.CreateClient();
        var summary = await client.GetStringAsync($"/api/reviews/{review.Id}/summary");
        Assert.True(summary.Length < 10000);
        Assert.DoesNotContain("INTERNAL-SOURCE", summary);
        var files = await client.GetStringAsync($"/api/reviews/{review.Id}/data/files?offset=0&limit=1");
        Assert.True(files.Length < 10000);
        using var fileJson = JsonDocument.Parse(files);
        Assert.True(fileJson.RootElement.GetProperty("items")[0].GetProperty("patchTruncated").GetBoolean());
        var segment = await client.GetStringAsync($"/api/reviews/{review.Id}/files/0/patch?offset=8000&limit=16000");
        using var segmentJson = JsonDocument.Parse(segment);
        Assert.Equal(16000, segmentJson.RootElement.GetProperty("text").GetString()!.Length);
        Assert.Equal(patch.Length, segmentJson.RootElement.GetProperty("total").GetInt32());
        using var log = JsonDocument.Parse(await client.GetStringAsync($"/api/reviews/{review.Id}/execution/0/log?offset=2000&limit=16000"));
        Assert.Equal(16000, log.RootElement.GetProperty("text").GetString()!.Length);
        Assert.Equal(3_000_000, log.RootElement.GetProperty("total").GetInt32());
        Assert.DoesNotContain("INTERNAL-SOURCE", await client.GetStringAsync($"/api/reviews/{review.Id}"));
    }
}
