using System.ComponentModel;
using System.Text;
using EShop.Orchestrator.Auth;
using EShop.Orchestrator.Tools;
using Microsoft.Extensions.AI;

namespace EShop.Orchestrator.Guide;

/// <summary>
/// Learning mode: orchestrator-local tools that explain how this PoC works. They read the design docs, the live MCP
/// tool catalog and the signed-in user's access, and point to the code. They are read-only, need no role and are
/// offered only when the request looks like a question about the system itself (see <see cref="IsLearningRequest"/>).
/// </summary>
public sealed class GuideTools
{
    public const string Prefix = "Guide_";
    private const int MaxSectionChars = 6000;

    public const string Instructions = """
        ## Guide (learning mode)
        The user is learning how this PoC (eShop.Nexus) works. For questions about its architecture, request flow,
        MCP servers and tools, authentication and roles, workflows, prompts or code, use the Guide_ tools:
        - Guide_DescribeSystem / Guide_DescribeTool for the current, live state (servers, tools, roles, approval).
        - Guide_ExplainMyAccess for what the signed-in user can do and why.
        - Guide_ListTopics, Guide_ReadTopic and Guide_SearchDocs for current designs and step-by-step walkthroughs.
        - Guide_FindCode for where something is implemented.
        Prefer live tools over docs for current state; the docs explain why and how. Answer only from tool results,
        cite file paths (e.g. src/EShop.Orchestrator/Tools/ToolRegistry.cs) and doc sections, and keep answers
        structured and concise for a developer. For a broad "how does this work" question give a short guided tour:
        components, a chat turn, MCP tools, auth, the PlaceOrder workflow, then suggest follow-up questions.
        When a diagram helps, use a fenced ```mermaid block (flowchart or sequenceDiagram); the chat renders it.
        Prefer reusing a diagram from the docs. Keep new ones small (at most 12 nodes), use simple node ids
        (letters and digits) and put labels with spaces or punctuation in double quotes, e.g. A["Orchestrator /api"].
        Guide_ tools never change anything and need no role.
        """;

    private static readonly HashSet<string> LearningTerms =
    [
        "architecture", "architect", "design", "how", "why", "explain", "learn", "understand", "internal",
        "poc", "nexus", "orchestrator", "agent", "maf", "framework", "llm", "model", "prompt", "instruction",
        "mcp", "server", "tool", "catalog", "meta", "annotation", "playbook", "workflow", "executor", "continuation",
        "auth", "authentication", "authorization", "permission", "role", "token", "jwt", "entra", "obo", "access",
        "session", "stream", "approval", "code", "implement", "implemented", "file", "flow", "guide", "tour"
    ];

    private readonly ToolRegistry registry;
    private readonly ToolPolicy policy;
    private readonly ToolSelectionOptions selection;
    private readonly GuideDocs docs;
    private readonly ToolAccessProvider? access;
    private readonly string llmName;
    private readonly string authMode;

    public GuideTools(
        ToolRegistry registry,
        ToolPolicy policy,
        ToolSelectionOptions selection,
        GuideDocs docs,
        string llmName,
        string authMode,
        ToolAccessProvider? access = null)
    {
        this.registry = registry;
        this.policy = policy;
        this.selection = selection;
        this.docs = docs;
        this.llmName = llmName;
        this.authMode = authMode;
        this.access = access;

        Tools =
        [
            Create(ListTopics, "ListTopics",
                "List the learning topics about how this PoC works (design docs and flow walkthroughs)."),
            Create(ReadTopic, "ReadTopic",
                "Read a learning topic. Without a section, returns its table of contents and introduction; " +
                "then read a specific section by its heading or number."),
            Create(SearchDocs, "SearchDocs",
                "Search all design docs and flow walkthroughs; returns the best matching sections."),
            Create(DescribeSystem, "DescribeSystem",
                "Live overview of the running PoC: LLM backend, auth mode, tool selection and approval policy, " +
                "connected MCP servers with their instructions and tools (annotations, required roles, metadata)."),
            Create(DescribeTool, "DescribeTool",
                "Live details of one tool: description, input schema, annotations, required roles (including " +
                "those of tools it uses), approval, workflow metadata and the file that implements it."),
            Create(ExplainMyAccess, "ExplainMyAccess",
                "Explain the signed-in user's roles per MCP server, which tools they can and cannot use and why. " +
                "Optionally for one tool."),
            Create(FindCode, "FindCode",
                "Find where a concept is implemented (file and symbol). Areas: startup, llm, agent, mcp, chat, " +
                "auth, workflow, ui, guide.")
        ];
    }

    /// <summary>The tools as offered to the agent (all read-only, no approval).</summary>
    public IReadOnlyList<AIFunction> Tools { get; }

    public IEnumerable<string> LocalNames => Tools.Select(tool => tool.Name[Prefix.Length..]);

    /// <summary>True when the request is about the system itself rather than about business data.</summary>
    public static bool IsLearningRequest(string query) =>
        Tokenizer.Tokenize(query).Any(LearningTerms.Contains);

    private AIFunction Create(Delegate method, string name, string description) =>
        AIFunctionFactory.Create(
            method,
            new AIFunctionFactoryOptions
            {
                Name = Prefix + name,
                Description = description
            });

    private string ListTopics()
    {
        var text = new StringBuilder().AppendLine("Learning topics (read with Guide_ReadTopic):");
        foreach (var topic in docs.Topics)
            text.AppendLine($"- {topic.Id}: {topic.Title}. {topic.Summary} ({topic.SourcePath})");
        text.AppendLine()
            .AppendLine("Live views: Guide_DescribeSystem, Guide_DescribeTool, Guide_ExplainMyAccess. " +
                "Code locations: Guide_FindCode.");
        return text.ToString();
    }

    private string ReadTopic(
        [Description("Topic id from Guide_ListTopics, e.g. 'architecture', 'chat-session', 'auth', 'durable-fulfillment'.")]
        string topic,
        [Description("Optional section heading (or part of it) or 1-based section number.")]
        string? section = null)
    {
        if (docs.Find(topic) is not { } found)
            return $"Unknown topic '{topic}'. Known topics: {string.Join(", ", docs.Topics.Select(t => t.Id))}.";

        if (string.IsNullOrWhiteSpace(section))
        {
            var toc = new StringBuilder()
                .AppendLine($"# {found.Title} ({found.SourcePath})")
                .AppendLine("Sections:");
            for (var i = 0; i < found.Sections.Count; i++)
                toc.AppendLine($"{i + 1}. {found.Sections[i].Heading}");
            return toc
                .AppendLine()
                .AppendLine(Truncate(found.Sections[0].Body, MaxSectionChars / 2))
                .ToString();
        }

        var match = int.TryParse(section, out var number) && number >= 1 && number <= found.Sections.Count
            ? found.Sections[number - 1]
            : found.Sections.FirstOrDefault(s =>
                s.Heading.Contains(section.Trim(), StringComparison.OrdinalIgnoreCase));
        return match is null
            ? $"No section '{section}' in {found.Id}. Sections: " +
                string.Join("; ", found.Sections.Select(s => s.Heading))
            : $"# {found.Title} > {match.Heading} ({found.SourcePath})\n\n{Truncate(match.Body, MaxSectionChars)}";
    }

    private string SearchDocs(
        [Description("What to look for, e.g. 'on-behalf-of token', 'tool selection', 'compensation'.")]
        string query)
    {
        var hits = docs.Search(query).Take(3).ToList();
        if (hits.Count == 0)
            return $"No documentation matches '{query}'. Try Guide_ListTopics or Guide_FindCode.";

        var text = new StringBuilder();
        foreach (var (topic, section) in hits)
            text.AppendLine($"## {topic.Title} > {section.Heading} ({topic.SourcePath}; topic '{topic.Id}')")
                .AppendLine(Truncate(section.Body, 1800))
                .AppendLine();
        return text.ToString();
    }

    private string DescribeSystem()
    {
        var text = new StringBuilder()
            .AppendLine("# eShop.Nexus (live)")
            .AppendLine("Chat UI (Angular) / console client -> Orchestrator /api (one MAF ChatClientAgent) " +
                "-> MCP servers over Streamable HTTP. Each MCP server owns its tools and enforces its own roles.")
            .AppendLine($"- LLM backend: {llmName}")
            .AppendLine($"- Auth mode: {authMode}")
            .AppendLine($"- Tool selection: {selection.Mode} (max {selection.MaxTools} tools per turn in Search mode)")
            .AppendLine("- Tool names are namespaced {Server}_{Tool}; Guide_ tools are local to the orchestrator.")
            .AppendLine();

        foreach (var source in registry.Sources)
        {
            text.AppendLine($"## MCP server: {source.Name}");
            if (!string.IsNullOrWhiteSpace(source.Instructions))
                text.AppendLine($"Instructions: {source.Instructions.Trim()}");
            foreach (var tool in source.Tools)
                text.AppendLine($"- {tool.LocalName} [{Traits(tool)}]");
            text.AppendLine();
        }
        return text.ToString();
    }

    private string DescribeTool(
        [Description("Tool name, with or without the server prefix, e.g. 'Orders_PlaceOrder' or 'GetStockLevel'.")]
        string name)
    {
        if (Tools.FirstOrDefault(t => t.Name.Equals(name, StringComparison.OrdinalIgnoreCase)) is { } guide)
            return $"{guide.Name}: {guide.Description}\nLocal to the orchestrator " +
                "(src/EShop.Orchestrator/Guide/GuideTools.cs); read-only; no role required.";

        var tool = Lookup(name);
        if (tool is null)
            return $"Unknown tool '{name}'. Tools: {string.Join(", ", registry.Tools.Select(t => t.Name))}.";

        var text = new StringBuilder()
            .AppendLine($"# {tool.Name}")
            .AppendLine($"Server: {tool.Source}; MCP tool name: {tool.LocalName}")
            .AppendLine($"Implemented in: {CodeMap.SourceFile(tool.Source, tool.LocalName) ?? "unknown"}")
            .AppendLine($"Description: {tool.Description}")
            .AppendLine($"Traits: {Traits(tool)}")
            .AppendLine($"Input schema: {tool.Function.JsonSchema}");

        var roles = registry.RequiredRoles(tool).ToList();
        text.AppendLine(roles.Count == 0
            ? "Required roles: none"
            : $"Required roles: {string.Join(", ", roles.Select(r => $"{r.Role} on {r.Server}"))}" +
                (tool.Uses is { Count: > 0 } ? " (its own role plus the roles of the tools it uses)" : ""));
        if (tool.Uses is { Count: > 0 } uses)
            text.AppendLine($"Uses (calls these tools itself, with the user's identity): " +
                string.Join(", ", uses.Select(u => $"{u.Server}/{u.Tool}")));
        if (tool.Continuation is { } c)
            text.AppendLine($"Continuation (user-only tools that resume a paused run): answer={c.Answer}, " +
                $"decide={c.Decide}, cancel={c.Cancel}. The orchestrator calls them directly with the user's input.");
        if (!string.IsNullOrWhiteSpace(tool.Guidance))
            text.AppendLine("Guidance added to the agent prompt when offered:").AppendLine(tool.Guidance.Trim());
        return text.ToString();
    }

    private async Task<string> ExplainMyAccess(
        [Description("Optional tool name to explain, e.g. 'Orders_CancelOrder'.")]
        string? tool = null,
        CancellationToken cancellationToken = default)
    {
        var current = access is null ? ToolAccess.Unrestricted : await access.GetAsync(cancellationToken);
        if (!current.IsRestricted)
            return $"Auth mode is {authMode}: authentication is off, so every visible tool is allowed. " +
                "Enable Auth:Mode Development or Entra to see per-tool authorization (see topic 'auth').";

        var text = new StringBuilder()
            .AppendLine($"Signed-in user: {current.UserName ?? "unknown"}")
            .AppendLine("Roles come from the token issued for each MCP server (on-behalf-of in Entra mode); " +
                "each server enforces them again on every call, so the agent is only offered allowed tools.");

        if (!string.IsNullOrWhiteSpace(tool))
        {
            var descriptor = Lookup(tool);
            if (descriptor is null)
                return text.AppendLine($"Unknown tool '{tool}'.").ToString();

            var missing = current.MissingRoles(descriptor, registry);
            text.AppendLine(missing.Count == 0
                ? $"{descriptor.Name}: allowed."
                : $"{descriptor.Name}: not allowed. Missing: " +
                    string.Join(", ", missing.Select(m => $"{m.Role} on {m.Server}")) + ".");
            if (descriptor.Uses is { Count: > 0 })
                text.AppendLine("It runs other servers' tools on the user's behalf, so their roles are required too.");
            if (policy.RequiresApproval(descriptor))
                text.AppendLine("It also requires the user's approval before it runs.");
            return text.ToString();
        }

        foreach (var source in registry.Sources)
        {
            var roles = current.Roles.TryGetValue(source.Name, out var granted) && granted.Count > 0
                ? string.Join(", ", granted.Order())
                : "none";
            text.AppendLine($"## {source.Name} (roles: {roles})");
            foreach (var descriptor in source.Tools.Where(policy.IsVisible))
            {
                var missing = current.MissingRoles(descriptor, registry);
                text.AppendLine(missing.Count == 0
                    ? $"- {descriptor.LocalName}: allowed"
                    : $"- {descriptor.LocalName}: denied (missing " +
                        string.Join(", ", missing.Select(m => $"{m.Role} on {m.Server}")) + ")");
            }
        }
        return text.ToString();
    }

    private static string FindCode(
        [Description("Concept or area, e.g. 'tool selection', 'on-behalf-of', 'paused runs', 'auth', 'mcp'.")]
        string query)
    {
        var terms = Tokenizer.Tokenize(query).ToHashSet();
        var hits = CodeMap.Entries
            .Select(entry => (
                Entry: entry,
                Score: entry.Area.Equals(query.Trim(), StringComparison.OrdinalIgnoreCase)
                    ? 100
                    : terms.Count(term =>
                        Tokenizer.Tokenize($"{entry.Area} {entry.Concept} {entry.Symbol} {entry.Note}")
                            .Contains(term))))
            .Where(hit => hit.Score > 0)
            .OrderByDescending(hit => hit.Score)
            .Take(8)
            .Select(hit => hit.Entry)
            .ToList();
        if (hits.Count == 0)
            hits = [.. CodeMap.Entries];

        var text = new StringBuilder();
        foreach (var entry in hits)
            text.AppendLine($"- [{entry.Area}] {entry.Concept}: {entry.File} ({entry.Symbol}). {entry.Note}");
        return text.ToString();
    }

    private ToolDescriptor? Lookup(string name)
    {
        var trimmed = name.Trim();
        return registry.Tools.FirstOrDefault(t => t.Name.Equals(trimmed, StringComparison.OrdinalIgnoreCase))
            ?? registry.Tools.FirstOrDefault(t => t.LocalName.Equals(trimmed, StringComparison.OrdinalIgnoreCase));
    }

    private string Traits(ToolDescriptor tool)
    {
        var traits = new List<string>
        {
            tool.ReadOnly ? "read-only" : tool.Destructive ? "destructive" : "mutating"
        };
        if (tool.RequiredRole is { } role) traits.Add($"role {role}");
        if (tool.UserOnly) traits.Add("user-only (never offered to the model)");
        else if (!policy.IsVisible(tool)) traits.Add("hidden from the agent by config");
        if (policy.RequiresApproval(tool)) traits.Add("requires approval");
        if (tool.Continuation is not null) traits.Add("workflow (can pause for input/approval)");
        if (tool.Uses is { Count: > 0 }) traits.Add($"uses {tool.Uses.Count} other tools");
        return string.Join(", ", traits);
    }

    private static string Truncate(string text, int max) =>
        text.Length <= max ? text : text[..max] + "\n... (truncated; ask for a narrower section or search)";
}
