using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using SmartPRReview.Api.Contracts;
using SmartPRReview.Api.Controllers;
using SmartPRReview.Application.Abstractions;
using SmartPRReview.Application.AI;
using SmartPRReview.Application.Reviews;
using SmartPRReview.Domain.Reviews;
using SmartPRReview.Infrastructure.Caching;
using SmartPRReview.Infrastructure.GitHub;
using Xunit;

namespace SmartPRReview.Tests;

public sealed class MergedOnlyTests
{
    [Theory]
    [InlineData("/api/reviews")]
    [InlineData("/api/reviews/stream")]
    public async Task UnmergedPRIsRejectedBeforeAnyAiOrContextCollection(string endpoint)
    {
        var metadata = new ApiTests.RevisionClient { IsMerged = false };
        var model = new PipelineTests.ScriptedClient();
        await using var app = new WebApplicationFactory<Program>().WithWebHostBuilder(builder => builder.ConfigureServices(services =>
        {
            services.RemoveAll<IReviewStore>(); services.AddSingleton<IReviewStore, InMemoryReviewStore>();
            services.RemoveAll<IGitHubPullRequestClient>(); services.AddSingleton<IGitHubPullRequestClient>(metadata);
            services.RemoveAll<IAiRegistry>(); services.AddSingleton<IAiRegistry>(new SmartPRReview.Infrastructure.AI.AiRegistry(AiTests.OptionsFor("OpenAI"), [model]));
            services.RemoveAll<IPullRequestContextProvider>(); services.AddSingleton<IPullRequestContextProvider, RejectContext>();
        }));
        using var client = app.CreateClient();
        using var response = await client.PostAsJsonAsync(endpoint, new { provider = "GitHub", location = "https://github.com/test/rejected", pullRequestNumber = 178 });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        Assert.Contains("fusionados", await response.Content.ReadAsStringAsync());
        Assert.Empty(model.Inputs);
        Assert.Equal(1, metadata.Calls);
        Assert.Null(await app.Services.GetRequiredService<IReviewStore>().FindLatestAsync(new(RepositoryProvider.GitHub, "https://github.com/test/rejected", 178, null, null), default));
    }

    private sealed class RejectContext : IPullRequestContextProvider
    {
        public Task<ReviewContext> CollectAsync(RepositoryReference repository, string? token, CancellationToken ct) => throw new InvalidOperationException("Excluded PR context must not be collected");
        public Task<SourceFile?> ReadAsync(ReviewContext context, string path, string revision, string? token, CancellationToken ct) => throw new NotSupportedException();
        public Task<byte[]> ArchiveAsync(ReviewContext context, string? token, CancellationToken ct) => throw new NotSupportedException();
    }

    [Fact]
    public async Task StudyListUsesClosedStateAndFiltersOutClosedUnmergedPRs()
    {
        var client = new Listing();
        var controller = new PullRequestsController(client);
        var result = await controller.List(new ListPullRequestsRequest("https://github.com/test/repo", "all", null, true), default);
        var rows = Assert.IsAssignableFrom<IEnumerable<PullRequestSummary>>(Assert.IsType<OkObjectResult>(result.Result).Value);
        Assert.Equal(2, Assert.Single(rows).Number);
        Assert.Equal("closed", client.State);
    }
    private sealed class Listing : IGitHubPullRequestClient
    {
        public string? State;
        public Task<IReadOnlyCollection<PullRequestSummary>> ListAsync(string location, string state, CancellationToken ct, string? token = null)
        {
            State = state;
            PullRequestSummary Row(int number, DateTimeOffset? merged) => new(number, "PR", null, "closed", false, "user", "https://github.com/test/repo", "main", "branch", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, merged);
            return Task.FromResult<IReadOnlyCollection<PullRequestSummary>>([Row(1, null), Row(2, DateTimeOffset.UtcNow)]);
        }
        public Task<PullRequestRevision> GetRevisionAsync(string location, int number, CancellationToken ct, string? token = null) => throw new NotSupportedException();
        public Task<PullRequestSnapshot> GetAsync(string location, int number, CancellationToken ct, string? token = null) => throw new NotSupportedException();
    }

    [Fact]
    public async Task GitHubDoesNotDownloadFilesForAnUnmergedPR()
    {
        var handler = new MetadataHandler();
        using var http = new HttpClient(handler) { BaseAddress = new Uri("https://api.github.com/") };
        await Assert.ThrowsAsync<ReviewNotMergedException>(() => new GitHubPullRequestClient(http).GetAsync("https://github.com/test/repo", 178, default));
        Assert.Equal(1, handler.Calls);
    }
    private sealed class MetadataHandler : HttpMessageHandler
    {
        public int Calls;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Calls++;
            Assert.DoesNotContain("/files", request.RequestUri!.AbsolutePath);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"number":178,"merged":false}""") });
        }
    }
}
