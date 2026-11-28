using SmartPRReview.Domain.Reviews;

namespace SmartPRReview.Application.Abstractions;

public interface IGitHubPullRequestClient
{
    Task<PullRequestRevision> GetRevisionAsync(string repositoryLocation, int pullRequestNumber,
        CancellationToken cancellationToken, string? gitHubToken = null);
    Task<IReadOnlyCollection<PullRequestSummary>> ListAsync(
        string repositoryLocation,
        string state,
        CancellationToken cancellationToken,
        string? gitHubToken = null);

    Task<PullRequestSnapshot> GetAsync(
        string repositoryLocation,
        int pullRequestNumber,
        CancellationToken cancellationToken,
        string? gitHubToken = null);
}

public sealed record PullRequestRevision(string BaseSha, string HeadSha, bool IsMerged = false);
