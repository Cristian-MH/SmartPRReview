using SmartPRReview.Domain.Reviews;

namespace SmartPRReview.Application.Abstractions;

public interface IReviewStore
{
    Task<Review?> GetAsync(Guid reviewId, CancellationToken cancellationToken);
    Task SetAsync(Review review, CancellationToken cancellationToken);
    Task<Review?> FindCompletedAsync(RepositoryReference repository, AiSelection selection, CancellationToken cancellationToken);
    Task<IReadOnlyCollection<int>> CompletedNumbersAsync(string repositoryLocation, CancellationToken cancellationToken);
    Task<Review?> FindLatestAsync(RepositoryReference repository, CancellationToken cancellationToken);
    Task<bool> IsKnownMergedAsync(RepositoryReference repository, CancellationToken cancellationToken);
}

