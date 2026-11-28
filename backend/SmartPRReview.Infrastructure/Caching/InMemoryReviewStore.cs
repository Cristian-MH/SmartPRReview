using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;
using SmartPRReview.Application.Abstractions;
using SmartPRReview.Domain.Reviews;
using SmartPRReview.Application.Reviews;
using System.Collections.Concurrent;

namespace SmartPRReview.Infrastructure.Caching;

public sealed class InMemoryReviewStore(
    IMemoryCache cache,
    IOptions<ReviewCacheOptions> options) : IReviewStore
{
    private readonly ConcurrentDictionary<Guid, byte> completed = new();
    private readonly ConcurrentDictionary<Guid, RepositoryReference> repositories = new();
    public async Task<bool> IsKnownMergedAsync(RepositoryReference repository, CancellationToken cancellationToken) =>
        (await FindLatestAsync(repository, cancellationToken))?.PullRequest?.IsMerged == true;
    public async Task<Review?> FindLatestAsync(RepositoryReference repository, CancellationToken cancellationToken)
    {
        Review? latest = null;
        foreach (var (id, storedRepository) in repositories)
        {
            if (storedRepository.Provider != repository.Provider || storedRepository.PullRequestNumber != repository.PullRequestNumber || ReviewReuse.RepositoryKey(storedRepository.Location) != ReviewReuse.RepositoryKey(repository.Location)) continue;
            var review = await GetAsync(id, cancellationToken);
            if (review is not null && (latest is null || review.UpdatedAt > latest.UpdatedAt)) latest = review;
        }
        return latest;
    }
    public async Task<IReadOnlyCollection<int>> CompletedNumbersAsync(string repositoryLocation, CancellationToken cancellationToken)
    {
        var numbers = new HashSet<int>();
        foreach (var id in completed.Keys)
        {
            var review = await GetAsync(id, cancellationToken);
            if (review?.Status == ReviewStatus.Completed && review.PullRequest?.IsMerged == true && ReviewReuse.RepositoryKey(review.Repository.Location) == ReviewReuse.RepositoryKey(repositoryLocation) && review.Repository.PullRequestNumber is { } number) numbers.Add(number);
        }
        return numbers;
    }
    public async Task<Review?> FindCompletedAsync(RepositoryReference repository, AiSelection selection, CancellationToken cancellationToken)
    {
        Review? latest = null;
        foreach (var id in completed.Keys)
        {
            var review = await GetAsync(id, cancellationToken);
            if (review is null) { completed.TryRemove(id, out _); continue; }
            if (ReviewReuse.Matches(review, repository, selection) && (latest is null || review.UpdatedAt > latest.UpdatedAt)) latest = review;
        }
        return latest;
    }
    private static string Key(Guid reviewId) => $"review:{reviewId:N}";

    public Task<Review?> GetAsync(Guid reviewId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        cache.TryGetValue(Key(reviewId), out Review? review);
        return Task.FromResult(review);
    }

    public Task SetAsync(Review review, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        foreach (var (id, repository) in repositories)
        {
            if (id == review.Id || repository.Provider != review.Repository.Provider || repository.PullRequestNumber != review.Repository.PullRequestNumber || ReviewReuse.RepositoryKey(repository.Location) != ReviewReuse.RepositoryKey(review.Repository.Location)) continue;
            if (cache.TryGetValue(Key(id), out Review? previous) && previous?.Status == ReviewStatus.Completed) return Task.CompletedTask;
            cache.Remove(Key(id));
            completed.TryRemove(id, out _);
            repositories.TryRemove(id, out _);
        }
        cache.Set(Key(review.Id), review, options.Value.ReviewLifetime);
        repositories[review.Id] = review.Repository;
        if (review.Status == ReviewStatus.Completed) completed[review.Id] = 0;
        else completed.TryRemove(review.Id, out _);
        return Task.CompletedTask;
    }
}

public sealed class ReviewCacheOptions
{
    public const string SectionName = "ReviewCache";
    public TimeSpan ReviewLifetime { get; init; } = TimeSpan.FromHours(24);
}

