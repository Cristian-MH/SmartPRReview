using System.Text.Json;
using SmartPRReview.Application.AI;
using SmartPRReview.Domain.Reviews;
using SmartPRReview.Infrastructure.AI;
using Xunit;
using Xunit.Abstractions;

namespace SmartPRReview.Tests;

public sealed class TokenOptimizationTests(ITestOutputHelper output)
{
    private sealed class Client : IAiModelClient
    {
        public string Provider => "OpenAI";
        public List<AiRequest> Calls = [];
        public Dictionary<string, int> NativeCounts = new();
        public bool FailMiddle;
        private readonly PipelineTests.ScriptedClient inner = new();
        public Task<int> CountInputAsync(AiRequest request, CancellationToken ct)
        {
            var key = JsonSerializer.Serialize(request, new JsonSerializerOptions(JsonSerializerDefaults.Web));
            NativeCounts[key] = NativeCounts.GetValueOrDefault(key) + 1;
            return Task.FromResult(Math.Max(100, request.Input.Length / 3 + 1000));
        }
        public Task<int?> CountTextAsync(string model, string text, CancellationToken ct) => Task.FromResult<int?>(text.Length / 3);
        public Task<AiResponse> CompleteAsync(AiRequest request, CancellationToken ct)
        {
            Calls.Add(request);
            if (FailMiddle && request.Input.Contains("segment 1000") && !request.Schema.GetProperty("properties").TryGetProperty("category", out _))
                throw new AiRequestException("Simulated failure");
            return inner.CompleteAsync(request, ct);
        }
    }
    private sealed class Source(ReviewContext context) : IPullRequestContextProvider
    {
        public Task<ReviewContext> CollectAsync(RepositoryReference r, string? token, CancellationToken ct) => Task.FromResult(context);
        public Task<SourceFile?> ReadAsync(ReviewContext c, string path, string revision, string? token, CancellationToken ct) => Task.FromResult(c.Sources.FirstOrDefault(s => s.Path == path && s.Revision == revision));
        public Task<byte[]> ArchiveAsync(ReviewContext c, string? token, CancellationToken ct) => throw new NotSupportedException();
    }
    private static Review Legacy(ReviewContext context, ReviewLimits limits)
    {
        var catalog = new FileSystemSkillCatalog();
        var selected = catalog.Select(context).Take(limits.MaxSpecialists);
        var hash = ReviewWorkPlanner.Hash(JsonSerializer.Serialize(PipelineTests.Selection().Selection, new JsonSerializerOptions(JsonSerializerDefaults.Web)) +
            catalog.Get("classification").Identity.Hash + catalog.Get("core-review").Identity.Hash + string.Join(";", selected.Select(s => s.Identity.Hash)) +
            context.Snapshot.BaseSha + context.Snapshot.HeadSha + limits.ChunkCharacters + "/v2");
        return PipelineTests.NewReview() with { PullRequest = context.Snapshot, Checkpoint = new ReviewCheckpoint { DefinitionHash = hash,
            Sources = context.Sources.Select(s => new CheckpointSource(s.Path, s.Revision, s.Content)).ToArray() } };
    }

    [Fact]
    public void CompactDiffKeepsEveryChangedLineAndItsOriginalCoordinates()
    {
        var patch = "@@ -1,202 +1,202 @@\n" + string.Join('\n', Enumerable.Range(1, 100).Select(i => " context-" + i)) +
            "\n-old-value\n+new-value\n\\ No newline at end of file\n" + string.Join('\n', Enumerable.Range(102, 100).Select(i => " context-" + i));
        var compact = ReviewWorkPlanner.CompactDiff(patch, 1);
        Assert.Contains("-old:101:old-value", compact);
        Assert.Contains("+head:101:new-value", compact);
        Assert.Contains("\\ No newline", compact);
        Assert.DoesNotContain("context-1\n", compact);
        Assert.DoesNotContain("context-201", compact);
        Assert.True(compact.Length < patch.Length / 3);
    }

    [Fact]
    public void NodeAndVueReceiveTheirOwnFilesExactlyOnce()
    {
        var original = PipelineTests.Context();
        var paths = new[] { "frontend/src/App.vue", "frontend/src/client.ts", "backend/src/server.ts" };
        var context = new ReviewContext(original.Snapshot with { Files = paths.Select(p => new ChangedFileSnapshot(p, "modified", 1, 1, 2, null, "@@ -1 +1 @@\n-old\n+new")).ToArray() });
        context.Sources.Add(new("frontend/package.json", "head", "{\"dependencies\":{\"vue\":\"3\"}}"));
        context.Sources.Add(new("backend/package.json", "head", "{\"dependencies\":{\"express\":\"4\"}}"));
        var selected = new FileSystemSkillCatalog().Select(context);
        var optimization = new ReviewOptimization(3, 8, 3, 600, true, 0.85m);
        var assignments = selected.SelectMany(skill => ReviewWorkPlanner.Build(context, skill, selected, 20000, optimization)
            .SelectMany(work => work.Paths.Select(path => (Path: path, Owner: skill.Identity.Id)))).ToArray();
        Assert.Equal(paths.Length, assignments.Length);
        Assert.Equal("vue-typescript", assignments.Single(a => a.Path.EndsWith("client.ts")).Owner);
        Assert.Equal("node", assignments.Single(a => a.Path.EndsWith("server.ts")).Owner);
        Assert.All(assignments.GroupBy(a => a.Path), group => Assert.Single(group));
    }

    [Fact]
    public async Task PackingReducesModelCallsAndRepeatedInputWhileKeepingClassificationAndSpecialist()
    {
        var original = PipelineTests.Context();
        var files = Enumerable.Range(0, 60).Select(i => new ChangedFileSnapshot(i == 0 ? "a.cs" : $"src/{i:D3}.cs", "modified", 1, 1, 2, null,
            "@@ -1 +1 @@\n-old\n+" + new string('x', 700))).ToArray();
        var context = new ReviewContext(original.Snapshot with { Files = files });
        context.Sources.AddRange(original.Sources);
        var limits = new ReviewLimits { ChunkCharacters = 1000, SpecialistInput = 6000 };
        var legacyClient = new Client(); var efficientClient = new Client();
        var legacy = await PipelineTests.Pipeline(legacyClient, new PipelineTests.Runner("Passed"), limits, new Source(context)).RunAsync(Legacy(context, limits), PipelineTests.Selection(), null, null, default);
        var efficient = await PipelineTests.Pipeline(efficientClient, new PipelineTests.Runner("Passed"), limits, new Source(context)).RunAsync(PipelineTests.NewReview(), PipelineTests.Selection(), null, null, default);
        Assert.Equal(ReviewStatus.Completed, legacy.Status);
        Assert.Equal(ReviewStatus.Completed, efficient.Status);
        Assert.NotNull(efficient.Ai!.Classification);
        Assert.Contains(efficient.Ai.Specialists, s => s.Specialist == "dotnet");
        Assert.True(efficientClient.Calls.Count < legacyClient.Calls.Count / 2);
        Assert.True(efficient.Ai.Usage.Sum(u => u.InputCharacters) < legacy.Ai!.Usage.Sum(u => u.InputCharacters));
        Assert.Equal(60, efficient.Ai.Efficiency!.ReviewableFiles);
        Assert.Equal(0, efficient.Ai.Efficiency.ExcludedFiles);
        Assert.All(efficientClient.NativeCounts.Values, count => Assert.Equal(1, count));
        Assert.True(efficient.Ai.Efficiency.TokenCountCacheHits > 0);
        output.WriteLine($"Synthetic 60-file fixture: calls {legacyClient.Calls.Count} -> {efficientClient.Calls.Count}; input characters {legacy.Ai!.Usage.Sum(u => u.InputCharacters)} -> {efficient.Ai.Usage.Sum(u => u.InputCharacters)}. These are not measurements of real model token savings.");
    }

    [Fact]
    public async Task LegacyPartialWorkIsNotInvalidatedByTheNewDefaultProtocol()
    {
        var original = PipelineTests.Context();
        var context = new ReviewContext(original.Snapshot with { Files = [original.Snapshot.Files.First() with { Patch = new string('x', 2500) }] });
        context.Sources.AddRange(original.Sources);
        var limits = new ReviewLimits { ChunkCharacters = 1000 };
        var firstClient = new Client { FailMiddle = true };
        var first = await PipelineTests.Pipeline(firstClient, new PipelineTests.Runner("Passed"), limits, new Source(context)).RunAsync(Legacy(context, limits), PipelineTests.Selection(), null, null, default);
        Assert.Equal(ReviewStatus.Failed, first.Status);
        Assert.Null(first.Checkpoint!.Optimization);
        var secondClient = new Client();
        var second = await PipelineTests.Pipeline(secondClient, new PipelineTests.Runner("Passed"), limits, new Source(context)).RunAsync(first, PipelineTests.Selection(), null, null, default);
        Assert.Equal(ReviewStatus.Completed, second.Status);
        Assert.Single(secondClient.Calls);
        Assert.Equal("legacy-v2", second.Ai!.Efficiency!.ProtocolVersion);
        Assert.Equal(2, second.Ai.Efficiency.ReusedBlocks);
    }

    [Fact]
    public async Task ProtocolFingerprintDoesNotDependOnRepositoryOrCommits()
    {
        var client = new Client(); var context = PipelineTests.Context();
        var first = await PipelineTests.Pipeline(client, new PipelineTests.Runner("Passed"), source: new Source(context)).RunAsync(PipelineTests.NewReview(), PipelineTests.Selection(), null, null, default);
        var other = new ReviewContext(context.Snapshot with { BaseSha = new string('c', 40), HeadSha = new string('d', 40) });
        other.Sources.AddRange(context.Sources);
        var second = await PipelineTests.Pipeline(new Client(), new PipelineTests.Runner("Passed"), source: new Source(other)).RunAsync(PipelineTests.NewReview() with { Repository = PipelineTests.NewReview().Repository with { Location = "https://github.com/other/project" } }, PipelineTests.Selection(), null, null, default);
        Assert.Equal(ReviewWorkPlanner.ProtocolVersion, first.Ai!.Efficiency!.ProtocolVersion);
        Assert.Equal(first.Ai.Efficiency.ProtocolHash, second.Ai!.Efficiency!.ProtocolHash);
    }
}
