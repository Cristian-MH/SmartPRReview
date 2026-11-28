using Microsoft.AspNetCore.Mvc;
using SmartPRReview.Application.Abstractions;
using SmartPRReview.Application.AI;
using SmartPRReview.Domain.Reviews;

namespace SmartPRReview.Api.Controllers;

[ApiController]
[Route("api/reviews/{id:guid}")]
public sealed class ReviewDataController(IReviewStore store) : ControllerBase
{
    public static ReviewFinding[] Findings(Review review) => review.Findings.Concat(review.Ai?.Specialists.SelectMany(s => s.Findings) ?? [])
        .GroupBy(f => (f.FilePath, f.Line, f.Category, f.Message)).Select(g => g.OrderByDescending(f => f.Confidence).First()).ToArray();

    [HttpGet("summary")]
    public async Task<IActionResult> Summary(Guid id, CancellationToken ct)
    {
        var review = await store.GetAsync(id, ct);
        if (review is null) return NotFound();
        var ai = review.Ai;
        var compact = ai is null ? null : new AiReview
        {
            Selection = ai.Selection, Classification = ai.Classification, Recommendation = ai.Recommendation, BaseSha = ai.BaseSha, HeadSha = ai.HeadSha,
            Efficiency = ai.Efficiency,
            Execution = ai.Execution is null ? null : ai.Execution with { Steps = ai.Execution.Steps.Select(s => s with { Log = ReviewWorkPlanner.Clip(s.Log, 2000), LogTruncated = s.Log.Length > 2000 }).ToArray() }
        };
        if (compact is not null) { compact.Technologies.AddRange(ai!.Technologies); compact.Skills.AddRange(ai.Skills); }
        return Ok(new
        {
            review = review with { Checkpoint = null, Findings = [], Ai = compact,
                PullRequest = review.PullRequest is null ? null : review.PullRequest with { Files = [], Description = ReviewWorkPlanner.Clip(review.PullRequest.Description, 4000) } },
            counts = new { files = review.PullRequest?.Files.Count ?? 0, findings = Findings(review).Length,
                specialists = ai?.Specialists.Count ?? 0, usage = ai?.Usage.Count ?? 0, limitations = ai?.Limitations.Count ?? 0,
                specialistLimitations = ai?.Specialists.Sum(s => s.Limitations.Length) ?? 0 }
        });
    }

    [HttpGet("data/{collection}")]
    public async Task<IActionResult> Data(Guid id, string collection, CancellationToken ct, [FromQuery] int offset = 0, [FromQuery] int limit = 25)
    {
        if (offset < 0 || limit is < 1 or > 100) return BadRequest();
        var review = await store.GetAsync(id, ct);
        if (review is null) return NotFound();
        object[] items;
        switch (collection)
        {
            case "files": items = (review.PullRequest?.Files ?? []).Skip(offset).Take(limit).Select((file, index) => (object)new
            {
                file.Path, file.Status, file.Additions, file.Deletions, file.Changes, file.PreviousPath,
                patch = file.Patch is null ? null : ReviewWorkPlanner.Clip(file.Patch, 8000),
                patchTruncated = file.Patch?.Length > 8000, fileIndex = offset + index
            }).ToArray(); break;
            case "findings": items = Findings(review).Skip(offset).Take(limit).Cast<object>().ToArray(); break;
            case "usage": items = (review.Ai?.Usage ?? []).Skip(offset).Take(limit).Cast<object>().ToArray(); break;
            case "limitations": items = (review.Ai?.Limitations ?? []).Skip(offset).Take(limit).Cast<object>().ToArray(); break;
            case "specialists": items = (review.Ai?.Specialists ?? []).Skip(offset).Take(limit).Select(s => (object)(s with { Findings = [], Limitations = [] })).ToArray(); break;
            case "specialistLimitations": items = (review.Ai?.Specialists ?? []).SelectMany(s => s.Limitations.Select(message => (object)new { s.Specialist, message })).Skip(offset).Take(limit).ToArray(); break;
            default: return BadRequest();
        }
        return Ok(new { items, offset, nextOffset = offset + items.Length });
    }

    [HttpGet("execution/{index:int}/log")]
    public async Task<IActionResult> Log(Guid id, int index, CancellationToken ct, [FromQuery] int offset = 0, [FromQuery] int limit = 16000)
    {
        if (index < 0 || offset < 0 || limit is < 1 or > 64000) return BadRequest();
        var review = await store.GetAsync(id, ct);
        var step = review?.Ai?.Execution?.Steps.ElementAtOrDefault(index);
        if (step is null) return NotFound();
        if (offset > step.Log.Length) return BadRequest();
        var text = step.Log.Substring(offset, Math.Min(limit, step.Log.Length - offset));
        return Ok(new { text, total = step.Log.Length, nextOffset = offset + text.Length });
    }

    [HttpGet("files/{index:int}/patch")]
    public async Task<IActionResult> Patch(Guid id, int index, CancellationToken ct, [FromQuery] int offset = 0, [FromQuery] int limit = 16000)
    {
        if (index < 0 || offset < 0 || limit is < 1 or > 64000) return BadRequest();
        var review = await store.GetAsync(id, ct);
        var file = review?.PullRequest?.Files.ElementAtOrDefault(index);
        if (file is null) return NotFound();
        var patch = file.Patch ?? "";
        if (offset > patch.Length) return BadRequest();
        var text = patch.Substring(offset, Math.Min(limit, patch.Length - offset));
        return Ok(new { text, total = patch.Length, nextOffset = offset + text.Length });
    }
}
