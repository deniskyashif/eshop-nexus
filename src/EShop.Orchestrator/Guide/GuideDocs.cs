using System.Text;
using EShop.Orchestrator.Tools;

namespace EShop.Orchestrator.Guide;

/// <summary>A learning topic backed by one Markdown document of the repository.</summary>
public sealed record GuideTopic(
    string Id,
    string Title,
    string Summary,
    string SourcePath,
    IReadOnlyList<DocSection> Sections);

/// <summary>A <c>##</c> section of a document; the text before the first heading is the "Introduction".</summary>
public sealed record DocSection(
    string Heading,
    string Body);

/// <summary>
/// The design documents of the PoC (architecture and walkthroughs), split into sections so the agent can read only the part
/// it needs. The files are copied into <c>Guide/docs</c> of the build output (see the csproj).
/// </summary>
public sealed class GuideDocs
{
    /// <summary>Topic id, file name in the docs directory, repository path (for citations) and summary.</summary>
    private static readonly (string Id, string File, string Path, string Summary)[] Catalog =
    [
        ("architecture", "ARCHITECTURE.md", "doc/ARCHITECTURE.md",
            "Big picture: services, ports, request flow overview, code layout, LLM and MCP config."),
        ("chat-session", "chat-session.md", "doc/walkthroughs/chat-session.md",
            "A chat turn end to end: startup, sessions, tool selection, tool calls, approvals, pauses, streaming."),
        ("auth", "auth.md", "doc/walkthroughs/auth.md",
            "Tokens and roles in practice: three-layer checks, on-behalf-of, transitive roles, error responses."),
        ("durable-fulfillment", "durable-fulfillment.md", "doc/walkthroughs/durable-fulfillment.md",
            "The Aspire setup, the delayed-desk scenario and the durable fulfillment saga.")
    ];

    public GuideDocs(string directory)
    {
        Topics = [.. Catalog
            .Where(entry => File.Exists(Path.Combine(directory, entry.File)))
            .Select(entry =>
            {
                var lines = File.ReadAllLines(Path.Combine(directory, entry.File));
                return new GuideTopic(
                    entry.Id,
                    Title(lines) ?? entry.Id,
                    entry.Summary,
                    entry.Path,
                    Split(lines));
            })];
    }

    public IReadOnlyList<GuideTopic> Topics { get; }

    public GuideTopic? Find(string topic) => Topics.FirstOrDefault(t =>
        t.Id.Equals(topic.Trim(), StringComparison.OrdinalIgnoreCase) ||
        t.Title.Contains(topic.Trim(), StringComparison.OrdinalIgnoreCase));

    /// <summary>Sections ranked by keyword overlap with <paramref name="query"/>; headings weigh more than bodies.</summary>
    public IEnumerable<(GuideTopic Topic, DocSection Section)> Search(string query)
    {
        var terms = Tokenizer.Tokenize(query).ToHashSet();
        if (terms.Count == 0) return [];

        return Topics
            .SelectMany(topic => topic.Sections.Select(section =>
            {
                var heading = Tokenizer.Tokenize(section.Heading).ToHashSet();
                var body = Tokenizer.Tokenize(section.Body).ToList();
                var score = terms.Sum(term =>
                    (heading.Contains(term) ? 5 : 0) + Math.Min(body.Count(word => word == term), 5));
                return (Topic: topic, Section: section, Score: score);
            }))
            .Where(hit => hit.Score > 0)
            .OrderByDescending(hit => hit.Score)
            .Select(hit => (hit.Topic, hit.Section));
    }

    private static string? Title(string[] lines) => lines
        .FirstOrDefault(line => line.StartsWith("# ", StringComparison.Ordinal))
        ?[2..]
        .Trim();

    /// <summary>Splits on <c>##</c> headings, ignoring headings inside fenced code blocks.</summary>
    private static List<DocSection> Split(string[] lines)
    {
        var sections = new List<DocSection>();
        var heading = "Introduction";
        var body = new StringBuilder();
        var inFence = false;

        foreach (var line in lines)
        {
            if (line.TrimStart().StartsWith("```", StringComparison.Ordinal))
                inFence = !inFence;

            if (!inFence && line.StartsWith("## ", StringComparison.Ordinal))
            {
                Add();
                heading = line[3..].Trim();
                continue;
            }
            if (!inFence && line.StartsWith("# ", StringComparison.Ordinal) && sections.Count == 0 && body.Length == 0)
                continue;
            body.AppendLine(line);
        }
        Add();
        return sections;

        void Add()
        {
            var text = body.ToString().Trim();
            if (text.Length > 0)
                sections.Add(new DocSection(heading, text));
            body.Clear();
        }
    }
}
