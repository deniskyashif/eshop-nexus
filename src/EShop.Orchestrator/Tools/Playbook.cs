namespace EShop.Orchestrator.Tools;

/// <summary>
/// A cross-system procedure written in Markdown, loaded from the playbook directory:
/// <code>
/// # Title
/// Keywords: word, word
/// Body…
/// </code>
/// In Search mode a playbook is offered when the request contains one of its keywords,
/// and the tools it mentions by name are offered with it.
/// </summary>
public sealed record Playbook(string Title, IReadOnlySet<string> Keywords, string Body)
{
    public bool OnDemand { get; init; }
    private const string KeywordsPrefix = "Keywords:";

    // The demo uses a deliberately small subset of SKILL.md: single-line name and description.
    public static IReadOnlyList<Playbook> LoadSkills(string directory)
    {
        var skills = new List<Playbook>();
        foreach (var path in Directory.EnumerateFiles(directory, "SKILL.md", SearchOption.AllDirectories))
        {
            var lines = File.ReadAllLines(path);
            var end = Array.IndexOf(lines, "---", 1);
            if (lines[0] != "---" || end < 3)
                throw new InvalidDataException($"Expected skill metadata in {path}");
            var header = lines[1..end];
            var name = header.Single(x => x.StartsWith("name: "))[6..];
            var description = header.Single(x => x.StartsWith("description: "))[13..];
            var keywords = Tokenizer.Tokenize(description).ToHashSet();
            skills.Add(new Playbook(name, keywords, string.Join('\n', lines[(end + 1)..])) { OnDemand = true });
        }
        return skills;
    }

    public static IReadOnlyList<Playbook> LoadDirectory(string directory) =>
        Directory.Exists(directory)
            ? [.. Directory.EnumerateFiles(directory, "*.md")
                    .Order(StringComparer.Ordinal)
                    .Select(file => Parse(File.ReadAllText(file), Path.GetFileNameWithoutExtension(file)))]
            : [];

    public static Playbook Parse(string markdown, string fallbackTitle)
    {
        var lines = markdown.ReplaceLineEndings("\n").Split('\n').ToList();
        var title = fallbackTitle;
        if (lines.Count > 0 && lines[0].StartsWith("# ", StringComparison.Ordinal))
        {
            title = lines[0][2..].Trim();
            lines.RemoveAt(0);
        }

        var keywords = new HashSet<string>(StringComparer.Ordinal);
        var keywordLine = lines.FindIndex(line => line.StartsWith(KeywordsPrefix, StringComparison.OrdinalIgnoreCase));
        if (keywordLine >= 0)
        {
            keywords.UnionWith(lines[keywordLine][KeywordsPrefix.Length..].Split(',').SelectMany(Tokenizer.Tokenize));
            lines.RemoveAt(keywordLine);
        }
        return new Playbook(title, keywords, string.Join('\n', lines).Trim());
    }
}
