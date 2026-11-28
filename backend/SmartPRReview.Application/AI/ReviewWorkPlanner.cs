using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using SmartPRReview.Domain.Reviews;

namespace SmartPRReview.Application.AI;

public sealed record ReviewWork(string[] Paths, string Text)
{
    public string Key(string specialist) => specialist + "/" + ReviewWorkPlanner.Hash(Text + JsonSerializer.Serialize(Paths));
}

public static class ReviewWorkPlanner
{
    public const string ProtocolVersion = "efficient-v3";
    public static string Hash(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();
    public static string Clip(string? text, int max) => text is null ? "" : text.Length <= max ? text : text[..max] + "\n[Extracto; el original se conserva en SQL]";

    public static bool Generated(string path) => path.Split('/').Any(p => p is "node_modules" or "bin" or "obj" or "dist" or "vendor" or ".git" or ".vs") ||
        path.EndsWith(".min.js", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".min.css", StringComparison.OrdinalIgnoreCase) ||
        path.Split('/').Last() is "package-lock.json" or "yarn.lock" or "pnpm-lock.yaml";

    public static string Owner(ReviewContext context, string path, IReadOnlyList<Skill> selected)
    {
        var candidates = selected.Where(s => s.Identity.Id != "general-review" && s.Extensions.Any(e => path.EndsWith(e, StringComparison.OrdinalIgnoreCase))).ToArray();
        if (candidates.Length == 0) return "general-review";
        if (candidates.Length == 1) return candidates[0].Identity.Id;
        if (candidates.Any(s => s.Identity.Id == "vue-typescript") && candidates.Any(s => s.Identity.Id == "node"))
        {
            if (path.EndsWith(".vue", StringComparison.OrdinalIgnoreCase)) return "vue-typescript";
            var manifest = context.Sources.Where(s => s.Revision == "head" && s.Path.EndsWith("package.json", StringComparison.Ordinal))
                .Select(s => (Source: s, Root: s.Path[..^"package.json".Length]))
                .Where(s => path.StartsWith(s.Root, StringComparison.Ordinal)).OrderByDescending(s => s.Root.Length).FirstOrDefault();
            if (manifest.Source is not null) return manifest.Source.Content.Contains("\"vue\"", StringComparison.Ordinal) ? "vue-typescript" : "node";
            return path.Split('/').FirstOrDefault()?.ToLowerInvariant() is "backend" or "server" or "api" ? "node" : "vue-typescript";
        }
        return candidates.OrderByDescending(s => s.Extensions.Where(e => path.EndsWith(e, StringComparison.OrdinalIgnoreCase)).Max(e => e.Length))
            .ThenBy(s => s.Identity.Id, StringComparer.Ordinal).First().Identity.Id;
    }

    // Keep all changed lines. Context trimming uses explicit old/head line numbers,
    // so removing unchanged lines cannot shift the evidence coordinates.
    public static string CompactDiff(string patch, int contextLines)
    {
        var lines = patch.Split('\n');
        if (!lines.Any(line => line.StartsWith("@@ ", StringComparison.Ordinal))) return patch;
        var output = new StringBuilder();
        var index = 0;
        while (index < lines.Length)
        {
            var header = Regex.Match(lines[index], @"^@@ -(\d+)(?:,\d+)? \+(\d+)(?:,\d+)? @@");
            if (!header.Success) { index++; continue; }
            output.AppendLine(lines[index++]);
            var oldLine = int.Parse(header.Groups[1].Value); var headLine = int.Parse(header.Groups[2].Value);
            var hunk = new List<(string Text, int Old, int Head)>();
            while (index < lines.Length && !lines[index].StartsWith("@@ ", StringComparison.Ordinal))
            {
                var line = lines[index++];
                hunk.Add((line, oldLine, headLine));
                if (line.StartsWith('+')) headLine++;
                else if (line.StartsWith('-')) oldLine++;
                else if (line.StartsWith(' ')) { oldLine++; headLine++; }
            }
            var keep = new bool[hunk.Count];
            for (var i = 0; i < hunk.Count; i++)
                if (hunk[i].Text.StartsWith('+') || hunk[i].Text.StartsWith('-'))
                    for (var j = Math.Max(0, i - contextLines); j <= Math.Min(hunk.Count - 1, i + contextLines); j++) keep[j] = true;
            for (var i = 1; i < hunk.Count; i++) if (hunk[i].Text.StartsWith("\\ No newline", StringComparison.Ordinal) && keep[i - 1]) keep[i] = true;
            var omitted = false;
            for (var i = 0; i < hunk.Count; i++)
            {
                if (!keep[i]) { omitted = true; continue; }
                if (omitted) { output.AppendLine("[unchanged context omitted]"); omitted = false; }
                var (line, old, head) = hunk[i];
                if (line.Length > 0 && line[0] is '+' or '-' or ' ')
                    output.AppendLine($"{line[0]}{(line[0] == '-' ? "old:" + old : "head:" + head)}:{line[1..]}");
                else if (line.StartsWith("\\ No newline", StringComparison.Ordinal)) output.AppendLine(line);
            }
        }
        return output.ToString();
    }

    public static IReadOnlyList<ReviewWork> Build(ReviewContext context, Skill specialist, IReadOnlyList<Skill> selected, int characters, ReviewOptimization? optimization = null)
    {
        if (characters < 1000) throw new AiConfigurationException("ChunkCharacters debe ser al menos 1000.", 400);
        var general = specialist.Identity.Id == "general-review";
        var files = context.Snapshot.Files.Where(f => optimization is not null ? Owner(context, f.Path, selected) == specialist.Identity.Id : general
            ? !selected.Where(s => s.Identity.Id != "general-review").Any(s => s.Extensions.Any(e => f.Path.EndsWith(e, StringComparison.OrdinalIgnoreCase)))
            : specialist.Extensions.Any(e => f.Path.EndsWith(e, StringComparison.OrdinalIgnoreCase))).OrderBy(f => f.Path, StringComparer.Ordinal);
        var result = new List<ReviewWork>();
        var paths = new List<string>();
        var text = new StringBuilder();
        void Flush() { if (text.Length == 0) return; result.Add(new(paths.Distinct().ToArray(), text.ToString())); paths.Clear(); text.Clear(); }
        foreach (var file in files)
        {
            if (Generated(file.Path))
            {
                context.Limitations.Add($"Archivo generado o dependencia: {file.Path}; requiere validación humana y no se envía completo a la IA.");
                continue;
            }
            var source = context.Sources.FirstOrDefault(s => s.Path == file.Path && s.Revision == "head");
            var data = file.Patch;
            if (optimization is not null && !string.IsNullOrWhiteSpace(data)) data = CompactDiff(data, optimization.ContextLines);
            if (string.IsNullOrWhiteSpace(data) && source is not null)
                data = string.Join('\n', source.Content.Split('\n').Select((line, i) => $"{i + 1}: {line}"));
            if (string.IsNullOrWhiteSpace(data))
            {
                context.Limitations.Add($"Sin texto revisable para {file.Path}; posible archivo binario o patch no disponible.");
                continue;
            }
            // All patch segments are scheduled; large files are split rather than dropped.
            for (var offset = 0; offset < data.Length; offset += characters)
            {
                var segment = data.Substring(offset, Math.Min(characters, data.Length - offset));
                var block = $"FILE {file.Path} [{file.Status}] segment {offset}\n{segment}\n";
                if (text.Length > 0 && text.Length + block.Length > characters) Flush();
                paths.Add(file.Path); text.AppendLine(block);
            }
        }
        Flush();
        return result;
    }
}
