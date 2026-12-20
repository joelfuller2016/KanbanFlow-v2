using System.Text.RegularExpressions;

namespace KanbanFlow.Tests;

/// <summary>
/// KF-53: a Markdown heading inside a Home card's description reads as the card's text.
/// </summary>
/// <remarks>
/// Home renders each project's description as Markdown inside a two-line card, so a description that
/// starts with "### Purpose ..." showed a page-size heading that filled the card. There is no CSS
/// engine in this process, so this guards the rule's presence and what it sets; the browser suite
/// (<c>scripts/text-attributes-card-headings.browser.mjs</c>) measures the rendered sizes.
/// </remarks>
public sealed class ProjectCardDescriptionCssTests
{
    private const string StylesheetPath = "src/KanbanFlow/wwwroot/app.css";

    [Fact]
    public void HeadingsInACardDescription_InheritTheCardTextSize()
    {
        var css = Regex.Replace(RepositorySource.Read(StylesheetPath), @"/\*.*?\*/", string.Empty, RegexOptions.Singleline);
        var rule = Regex.Match(
            css,
            @"\.project-card-description\s+:is\(\s*h1\s*,\s*h2\s*,\s*h3\s*,\s*h4\s*,\s*h5\s*,\s*h6\s*\)\s*\{(?<body>[^}]*)\}");

        Assert.True(rule.Success, "app.css has no rule for headings inside .project-card-description");
        var body = rule.Groups["body"].Value;
        Assert.Matches(@"font-size\s*:\s*inherit\s*;", body);
        Assert.Matches(@"line-height\s*:\s*inherit\s*;", body);
        Assert.Matches(@"margin\s*:\s*0\s*;", body);
    }
}
