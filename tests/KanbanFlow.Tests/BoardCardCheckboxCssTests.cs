using System.Text.RegularExpressions;

namespace KanbanFlow.Tests;

public sealed class BoardCardCheckboxCssTests
{
    [Fact]
    public void CheckedCardCheckboxesUseAContrastingFill()
    {
        var css = Regex.Replace(
            RepositorySource.Read("src/KanbanFlow/wwwroot/app.css"),
            @"/\*.*?\*/",
            string.Empty,
            RegexOptions.Singleline);
        var uncheckedRule = Regex.Match(
            css,
            @"\.board-card\s+\.form-check-input:not\(:checked\)\s*\{(?<body>[^}]*)\}");
        var checkedRule = Regex.Match(
            css,
            @"\.board-card\s+\.form-check-input:checked\s*\{(?<body>[^}]*)\}");
        var baseRule = Regex.Match(
            css,
            @"\.board-card\s+\.form-check-input\s*\{(?<body>[^}]*)\}");

        Assert.True(baseRule.Success);
        Assert.DoesNotMatch(@"background-color\s*:\s*#fff", baseRule.Groups["body"].Value);
        Assert.True(uncheckedRule.Success);
        Assert.Matches(@"background-color\s*:\s*#fff", uncheckedRule.Groups["body"].Value);
        Assert.True(checkedRule.Success);
        Assert.Matches(@"background-color\s*:\s*#0d6efd", checkedRule.Groups["body"].Value);
        Assert.Matches(@"border-color\s*:\s*#0d6efd", checkedRule.Groups["body"].Value);
    }
}
