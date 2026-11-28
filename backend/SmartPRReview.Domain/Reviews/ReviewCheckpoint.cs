namespace SmartPRReview.Domain.Reviews;

// Internal durable work state, not execution history and never sent to the browser.
public sealed class ReviewCheckpoint
{
    public int Version { get; set; } = 2;
    public string DefinitionHash { get; set; } = "";
    public ReviewOptimization? Optimization { get; set; }
    public Dictionary<string, int> InputTokenCounts { get; set; } = new();
    public Dictionary<string, CheckpointWork[]> Plans { get; set; } = new();
    public CheckpointSource[] Sources { get; set; } = [];
    public string[] Commits { get; set; } = [];
    public string[] Limitations { get; set; } = [];
    public Dictionary<string, string> Responses { get; set; } = new();
    public Dictionary<string, SpecialistReport> Batches { get; set; } = new();
}

public sealed record CheckpointSource(string Path, string Revision, string Content);
public sealed record CheckpointWork(string[] Paths, string Text);

public sealed record ReviewOptimization(int ContextLines, int ClassificationFiles, int ClassificationPatchFiles,
    int ClassificationCharacters, bool PackBlocks, decimal PackInputFraction);
