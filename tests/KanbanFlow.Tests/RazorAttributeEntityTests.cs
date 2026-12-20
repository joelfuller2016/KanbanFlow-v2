using System.Text.RegularExpressions;

namespace KanbanFlow.Tests;

/// <summary>
/// KF-51: an HTML element attribute in a <c>.razor</c> file must spell its characters plainly, never
/// as HTML entities.
/// </summary>
/// <remarks>
/// <para>
/// Blazor sets an element attribute to the value as written in the source, so
/// <c>placeholder="execution &amp;amp; verification"</c> reached the page as the text
/// "execution &amp;amp; verification" (the Plan box from #652, the docs filter, a folder badge's
/// title). A plain <c>&amp;</c> is what the page should show, and Razor encodes it correctly
/// wherever the markup is rendered as HTML.
/// </para>
/// <para>
/// A COMPONENT attribute is different: the Razor compiler decodes the entities in its literal values,
/// which is why <c>Label="Overview &amp;amp; README"</c> always displayed "Overview &amp; README".
/// Component tags start with a capital letter, so the guard skips them.
/// </para>
/// </remarks>
public sealed class RazorAttributeEntityTests
{
    private static readonly Regex EntityInAttribute = new(
        @"\s(?<name>[A-Za-z][\w:.-]*)=""(?<value>[^""]*&(?:[A-Za-z]+|#\d+|#x[0-9A-Fa-f]+);[^""]*)""",
        RegexOptions.Compiled);

    private static readonly Regex TagName = new(@"\G[A-Za-z][\w.:-]*", RegexOptions.Compiled);

    /// <summary>Every element attribute in <paramref name="razor"/> whose value holds an HTML entity.</summary>
    internal static List<string> FindEntityElementAttributes(string razor)
    {
        var found = new List<string>();
        foreach (Match match in EntityInAttribute.Matches(razor))
        {
            var tagStart = razor.LastIndexOf('<', match.Index);
            if (tagStart < 0) continue;
            var tag = TagName.Match(razor, tagStart + 1).Value;
            if (tag.Length == 0 || char.IsUpper(tag[0])) continue;
            var line = razor.AsSpan(0, match.Index).Count('\n') + 1;
            found.Add($"line {line}: <{tag} {match.Groups["name"].Value}=\"{match.Groups["value"].Value}\">");
        }
        return found;
    }

    [Fact]
    public void TheDetector_FlagsAnEntityInAnElementAttribute_AndNotInAComponentParameter()
    {
        // NON-VACUITY: a guard that finds nothing in its own counterexample proves nothing.
        Assert.Single(FindEntityElementAttributes("<textarea placeholder=\"Plan &amp; verify\" @bind=\"plan\"></textarea>"));
        Assert.Single(FindEntityElementAttributes("<span class=\"badge\" title=\"Files &amp; links\">3</span>"));
        Assert.Empty(FindEntityElementAttributes("<WikiTreeItem Label=\"Overview &amp; README\" />"));
        Assert.Empty(FindEntityElementAttributes("<InputTextArea placeholder=\"- Goal 1&#10;- Goal 2\" />"));
        Assert.Empty(FindEntityElementAttributes("<input placeholder=\"Pages & links\" />"));
    }

    [Fact]
    public void NoElementAttribute_SpellsACharacterAsAnHtmlEntity()
    {
        var root = RepositorySource.Root();
        var razorFiles = Directory.EnumerateFiles(Path.Combine(root, "src"), "*.razor", SearchOption.AllDirectories).ToList();
        Assert.NotEmpty(razorFiles);

        var offenders = razorFiles
            .SelectMany(file => FindEntityElementAttributes(File.ReadAllText(file))
                .Select(hit => $"{Path.GetRelativePath(root, file)} {hit}"))
            .ToList();

        Assert.True(
            offenders.Count == 0,
            "These element attributes spell a character as an HTML entity, which the page shows as text; "
            + "write the character itself:" + Environment.NewLine + string.Join(Environment.NewLine, offenders));
    }
}
