using System.Text;

namespace EShop.Orchestrator.Tools;

public enum ToolSelectionMode
{
    /// <summary>Offer every visible tool on every turn. Fine for small catalogs.</summary>
    All,
    /// <summary>Offer only the tools (and playbooks) relevant to the current request, up to MaxTools.</summary>
    Search
}

/// <summary>Bound from <c>Tools:Selection</c>.</summary>
public sealed class ToolSelectionOptions
{
    public ToolSelectionMode Mode { get; set; } = ToolSelectionMode.All;
    public int MaxTools { get; set; } = 12;
    /// <summary>Tool names offered on every turn in Search mode.</summary>
    public string[] AlwaysInclude { get; set; } = [];
}

public sealed record ToolSelection(IReadOnlyList<ToolDescriptor> Tools, IReadOnlyList<Playbook> Playbooks);

/// <summary>
/// Picks the tools and playbooks for one agent turn. Search mode ranks tools by keyword overlap between
/// the request and each tool's name, system and description; replace <see cref="Score"/> with embeddings
/// when catalogs outgrow keywords.
/// </summary>
public sealed class ToolSelector(ToolRegistry registry, ToolPolicy policy, IReadOnlyList<Playbook> playbooks, ToolSelectionOptions options)
{
    public ToolSelectionOptions Options => options;

    /// <param name="query">The user's latest request.</param>
    /// <param name="pinned">Tools that must stay available, e.g. ones already called or awaiting approval.</param>
    /// <param name="allowed">Tools the current user may use; others are never offered, not even when pinned.</param>
    public ToolSelection Select(string query, IReadOnlySet<string> pinned, Func<ToolDescriptor, bool>? allowed = null)
    {
        var visible = registry.Tools.Where(tool => policy.IsVisible(tool) && (allowed?.Invoke(tool) ?? true)).ToList();
        var terms = Tokenizer.Tokenize(query).ToHashSet();
        var matchedPlaybooks = playbooks.Where(p => p.Keywords.Overlaps(terms)).ToList();
        if (options.Mode == ToolSelectionMode.All)
            return new ToolSelection(visible, [.. playbooks.Where(p => !p.OnDemand || p.Keywords.Overlaps(terms))]);

        var forced = visible.Where(tool => pinned.Contains(tool.Name) || options.AlwaysInclude.Contains(tool.Name) ||
            matchedPlaybooks.Any(p => p.Body.Contains(tool.Name, StringComparison.Ordinal)))
            .Select(tool => tool.Name).ToHashSet();

        // Interleave the best candidates of each matching system so one large system cannot crowd out the rest;
        // on equal scores prefer read-only tools, which are safe to offer.
        var ranked = visible.Where(tool => !forced.Contains(tool.Name))
            .Select(tool => (Tool: tool, Score: Score(tool, terms)))
            .Where(candidate => candidate.Score > 0)
            .GroupBy(candidate => candidate.Tool.Source)
            .SelectMany(group => group
                .OrderByDescending(candidate => candidate.Score)
                .ThenByDescending(candidate => candidate.Tool.ReadOnly)
                .Select((candidate, rank) => (candidate.Tool, candidate.Score, Rank: rank)))
            .OrderBy(candidate => candidate.Rank)
            .ThenByDescending(candidate => candidate.Score)
            .Take(Math.Max(0, options.MaxTools - forced.Count))
            .Select(candidate => candidate.Tool.Name);
        forced.UnionWith(ranked);

        return new ToolSelection([.. visible.Where(tool => forced.Contains(tool.Name))], matchedPlaybooks);
    }

    private static int Score(ToolDescriptor tool, IReadOnlySet<string> terms)
    {
        var name = Tokenizer.Tokenize(tool.LocalName).ToHashSet();
        var source = Tokenizer.Tokenize(tool.Source).ToHashSet();
        var description = Tokenizer.Tokenize(tool.Description).ToHashSet();
        return terms.Sum(term => (name.Contains(term) ? 3 : 0) + (source.Contains(term) ? 2 : 0) + (description.Contains(term) ? 1 : 0));
    }
}

/// <summary>Lower-cased, singularized words; identifiers are split on case changes, digits and separators.</summary>
public static class Tokenizer
{
    private static readonly HashSet<string> StopWords =
    [
        "a", "an", "and", "are", "as", "be", "by", "do", "for", "from", "i", "if", "in", "is", "it", "its", "me", "my",
        "no", "not", "of", "on", "or", "our", "please", "show", "that", "the", "their", "then", "this", "to", "use", "we",
        "what", "with", "you", "your"
    ];

    public static IEnumerable<string> Tokenize(string? text)
    {
        if (string.IsNullOrEmpty(text)) yield break;
        var word = new StringBuilder();
        for (var i = 0; i <= text.Length; i++)
        {
            var c = i < text.Length ? text[i] : ' ';
            var boundary = !char.IsLetter(c) || (char.IsUpper(c) && word.Length > 0 && char.IsLower(text[i - 1]));
            if (boundary && word.Length > 0)
            {
                var token = Normalize(word.ToString());
                if (token.Length > 1 && !StopWords.Contains(token)) yield return token;
                word.Clear();
            }
            if (char.IsLetter(c)) word.Append(char.ToLowerInvariant(c));
        }
    }

    private static string Normalize(string word) => word switch
    {
        { Length: > 4 } when word.EndsWith("ies", StringComparison.Ordinal) => word[..^3] + "y",
        { Length: > 3 } when word.EndsWith('s') && !word.EndsWith("ss", StringComparison.Ordinal) => word[..^1],
        _ => word
    };
}
