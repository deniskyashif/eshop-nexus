namespace EShop.Orchestrator.Tools;

/// <summary>
/// Instructions for a particular kind of work, loaded from <c>{directory}/{skill}/SKILL.md</c>. A skill applies when the
/// conversation shares a word with its description, and the tools its body mentions by name are offered with it.
/// </summary>
public sealed record Skill(string Name, IReadOnlySet<string> Keywords, string Body)
{
    // The demo uses a deliberately small subset of SKILL.md: single-line name and description.
    public static IReadOnlyList<Skill> LoadDirectory(string directory)
    {
        var skills = new List<Skill>();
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
            skills.Add(new Skill(name, keywords, string.Join('\n', lines[(end + 1)..]).Trim()));
        }
        return skills;
    }
}
