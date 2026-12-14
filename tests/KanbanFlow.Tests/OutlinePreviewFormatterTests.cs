using KanbanFlow.Services;

namespace KanbanFlow.Tests;

public sealed class OutlinePreviewFormatterTests
{
    [Fact]
    public void BuildExcerpt_PrefersPlainOverviewAndExcludesTechnicalDetails()
    {
        var description = """
            ### Overview
            Explain why **this milestone** improves deployment speed and reliability.

            ### Technical Details & Workflow
            - Run `dotnet publish -c Release` against internal host `10.0.1.50`.
            """;

        var excerpt = OutlinePreviewFormatter.BuildExcerpt(description);

        Assert.Equal("Explain why this milestone improves deployment speed and reliability.", excerpt);
        Assert.DoesNotContain("dotnet publish", excerpt, StringComparison.Ordinal);
        Assert.DoesNotContain("10.0.1.50", excerpt, StringComparison.Ordinal);
    }

    [Fact]
    public void BuildExcerpt_StripsGitHubSyncHeaderAndReturnsBodyText()
    {
        var description = """
            <!-- kanbanflow-sync -->
            **Issue:** https://github.com/example/repo/issues/42
            **State:** OPEN · **Milestone:** M1 · **Labels:** ui
            **Open PR:** none
            **Synced:** 2026-12-14T10:00:00.000Z
            <!-- /kanbanflow-sync -->

            Highlight the matching board card when hovering an outline task.
            """;

        var excerpt = OutlinePreviewFormatter.BuildExcerpt(description);

        Assert.Equal("Highlight the matching board card when hovering an outline task.", excerpt);
        Assert.DoesNotContain("kanbanflow-sync", excerpt, StringComparison.Ordinal);
    }

    [Fact]
    public void BuildExcerpt_HandlesTruncationWhitespaceAndSimpleProse()
    {
        Assert.Equal(string.Empty, OutlinePreviewFormatter.BuildExcerpt(null));
        Assert.Equal(string.Empty, OutlinePreviewFormatter.BuildExcerpt("   \r\n  "));

        Assert.Equal("Simple plain summary.", OutlinePreviewFormatter.BuildExcerpt("Simple **plain** summary."));

        var longText = string.Join(" ", Enumerable.Repeat("milestone", 30));
        var truncated = OutlinePreviewFormatter.BuildExcerpt(longText, maxLength: 60);

        Assert.True(truncated.Length <= 60);
        Assert.EndsWith("…", truncated, StringComparison.Ordinal);
    }
}
