using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;
using SmartPRReview.Application.AI;
using SmartPRReview.Application.Reviews;
using SmartPRReview.Domain.Reviews;
using SmartPRReview.Infrastructure.AI;
using SmartPRReview.Infrastructure.Caching;
using Xunit;

namespace SmartPRReview.Tests;

public sealed class ReviewReuseTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task CompletedReviewIsAlwaysSkippedWithoutGitHubOrAiCalls(bool newBase, bool newHead)
    {
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var store = new InMemoryReviewStore(cache, Options.Create(new ReviewCacheOptions()));
        var model = new PipelineTests.ScriptedClient();
        var registry = new AiRegistry(AiTests.OptionsFor("OpenAI"), [model]);
        var pipeline = new ReviewPipeline(registry, new PipelineTests.Source(), new FileSystemSkillCatalog(),
            new PipelineTests.Runner("Passed"), new ToonInputFormatter(), new(), store, TimeProvider.System);
        var github = new ApiTests.RevisionClient();
        var service = new ReviewService(store, registry, pipeline, TimeProvider.System, new AiRequestCredentials(), github);
        var command = new CreateReviewCommand(PipelineTests.NewReview().Repository);
        var first = await service.CreateAsync(command, default);
        Assert.Equal(ReviewStatus.Completed, first.Status);
        Assert.Equal(2, model.Inputs.Count);
        if (newBase) github.BaseSha = new string('c', 40);
        if (newHead) github.HeadSha = new string('d', 40);
        var stages = new List<string>();
        var second = await service.CreateAsync(command with { Repository = command.Repository with { Location = "git@github.com:O/R.git" } }, default,
            (progress, _) => { stages.Add(progress.Stage); return Task.CompletedTask; });
        Assert.Equal(1, github.Calls); // First request verifies merge; completed reuse performs no further GitHub call.
        Assert.Equal(first.Id, second.Id);
        Assert.Equal(2, model.Inputs.Count);
        Assert.Contains("reused", stages);
        Assert.Contains(32, await store.CompletedNumbersAsync(command.Repository.Location, default));

    }

    [Fact]
    public async Task FailedReviewsAreRetriedAndCompletedNumbersExcludeThem()
    {
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var store = new InMemoryReviewStore(cache, Options.Create(new ReviewCacheOptions()));
        var selection = new AiSelection("OpenAI", "model", "model");
        var repository = PipelineTests.NewReview().Repository;
        var review = PipelineTests.NewReview() with { Ai = new AiReview { Selection = selection } };
        await store.SetAsync(review.Fail("incomplete", DateTimeOffset.UtcNow), default);
        Assert.Null(await store.FindCompletedAsync(repository, selection, default));
        Assert.Empty(await store.CompletedNumbersAsync(repository.Location, default));
        await store.SetAsync(review.Complete("done", PipelineTests.Context().Snapshot, [], DateTimeOffset.UtcNow), default);
        Assert.NotNull(await store.FindCompletedAsync(repository, selection, default));
        Assert.NotNull(await store.FindCompletedAsync(repository, selection with { ReviewModel = "other" }, default));
        Assert.Null(await store.FindCompletedAsync(repository with { Location = "https://github.com/another/repo" }, selection, default));
        Assert.Null(await store.FindCompletedAsync(repository with { PullRequestNumber = 33 }, selection, default));
    }
}
