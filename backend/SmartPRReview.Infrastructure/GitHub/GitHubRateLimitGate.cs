using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using SmartPRReview.Application.Reviews;

namespace SmartPRReview.Infrastructure.GitHub;

public sealed class GitHubRateLimitGate(TimeSpan? maximumWait = null, Func<TimeSpan, CancellationToken, Task>? delay = null)
{
    public static GitHubRateLimitGate Shared { get; } = new();
    private sealed class Scope { public readonly SemaphoreSlim Gate = new(1, 1); public DateTimeOffset Until; }
    private readonly ConcurrentDictionary<string, Scope> scopes = new();
    public async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, Func<Task<HttpResponseMessage>> send, CancellationToken ct)
    {
        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(request.RequestUri!.Authority + "\n" + request.Headers.Authorization)));
        var scope = scopes.GetOrAdd(key, _ => new Scope());
        await scope.Gate.WaitAsync(ct);
        try
        {
            for (var attempt = 0; ; attempt++)
            {
                var pending = scope.Until - DateTimeOffset.UtcNow;
                if (pending > (maximumWait ?? TimeSpan.FromHours(2))) throw new ReviewProcessingException("GitHub requiere una espera mayor al máximo configurado. El avance se conserva.");
                if (pending > TimeSpan.Zero) await Pause(pending, ct);
                HttpResponseMessage response;
                try { response = await send(); }
                catch (HttpRequestException) when (attempt < 3) { await Pause(TimeSpan.FromSeconds(1 << attempt), ct); continue; }
                if ((int)response.StatusCode >= 500 && attempt < 3)
                { response.Dispose(); await Pause(TimeSpan.FromSeconds(1 << attempt), ct); continue; }
                var exhausted = response.Headers.TryGetValues("X-RateLimit-Remaining", out var remaining) && remaining.Contains("0");
                var limited = response.StatusCode == HttpStatusCode.TooManyRequests || response.StatusCode == HttpStatusCode.Forbidden && (exhausted || response.Headers.RetryAfter is not null);
                if (!limited && response.StatusCode == HttpStatusCode.Forbidden)
                {
                    var body = await response.Content.ReadAsStringAsync(ct);
                    limited = body.Contains("rate limit", StringComparison.OrdinalIgnoreCase);
                }
                var wait = RetryDelay(response, attempt, exhausted);
                if (!limited)
                {
                    scope.Until = exhausted ? DateTimeOffset.UtcNow + wait : default;
                    return response;
                }
                var reset = response.Headers.TryGetValues("X-RateLimit-Reset", out var resetValues) ? resetValues.FirstOrDefault() : "no informado";
                var retry = response.Headers.RetryAfter?.ToString() ?? "no informado";
                response.Dispose();
                if (attempt >= 3 || wait > (maximumWait ?? TimeSpan.FromHours(2)))
                    throw new ReviewProcessingException($"GitHub alcanzó el límite de solicitudes. Retry-After: {retry}; X-RateLimit-Reset (UTC Unix): {reset}. Se conservó el avance; no se repetirán las llamadas de IA ya completadas.");
                scope.Until = DateTimeOffset.UtcNow + wait;
            }
        }
        finally { scope.Gate.Release(); }
    }
    private Task Pause(TimeSpan duration, CancellationToken ct) => delay is null ? Task.Delay(duration, ct) : delay(duration, ct);
    public static TimeSpan RetryDelay(HttpResponseMessage response, int attempt, bool exhausted)
    {
        var now = DateTimeOffset.UtcNow;
        var wait = response.Headers.RetryAfter?.Delta ?? (response.Headers.RetryAfter?.Date is { } date ? date - now : (TimeSpan?)null);
        if (exhausted && response.Headers.TryGetValues("X-RateLimit-Reset", out var values) && long.TryParse(values.FirstOrDefault(), out var unix) && unix is >= 0 and <= 253402300799)
        {
            var reset = DateTimeOffset.FromUnixTimeSeconds(unix) - now + TimeSpan.FromSeconds(1);
            if (wait is null || reset > wait) wait = reset;
        }
        return wait is null ? TimeSpan.FromSeconds(60 * (1 << Math.Min(attempt, 3))) : wait.Value < TimeSpan.FromSeconds(1) ? TimeSpan.FromSeconds(1) : wait.Value;
    }
}
