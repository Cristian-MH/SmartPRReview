using SmartPRReview.Domain.Reviews;

namespace SmartPRReview.Application.Reviews;

public static class ReviewReuse
{
    public static string RepositoryKey(string location)
    {
        var value = location.Trim().TrimEnd('/');
        if (value.StartsWith("git@github.com:", StringComparison.OrdinalIgnoreCase)) value = value["git@github.com:".Length..];
        else if (Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase)) value = uri.AbsolutePath.Trim('/');
        if (value.EndsWith(".git", StringComparison.OrdinalIgnoreCase)) value = value[..^4];
        return value.ToLowerInvariant();
    }

    public static bool Matches(Review review, RepositoryReference repository, AiSelection selection) =>
        review.Status == ReviewStatus.Completed && review.PullRequest is not null &&
        review.Repository.Provider == repository.Provider &&
        RepositoryKey(review.Repository.Location) == RepositoryKey(repository.Location) &&
        review.Repository.PullRequestNumber == repository.PullRequestNumber;
}
