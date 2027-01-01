using System.Text.RegularExpressions;

namespace KanbanFlow.Tests;

/// <summary>
/// Structural guards for the board-card description overlay: the excerpt expands without
/// growing the card, so the Queue-for-Fleet footer stays put.
/// </summary>
/// <remarks>
/// There is no CSS engine in this process. These cases prove the stylesheet and markup still
/// carry the overlay contract; <c>scripts/card-queue-hover.browser.mjs</c> measures the
/// rendered Queue-for-Fleet button.
/// </remarks>
public sealed class BoardCardDescriptionOverlayCssTests
{
    private const string StylesheetPath = "src/KanbanFlow/wwwroot/app.css";
    private const string CardMarkupPath = "src/KanbanFlow/Components/Shared/KanbanCard.razor";

    [Fact]
    public void CardHover_DoesNotExpandTheDescriptionOrUnclampTheTitle()
    {
        var css = StripComments(RepositorySource.Read(StylesheetPath));

        Assert.DoesNotMatch(
            @"\.board-card:hover\s*>\s*\.card-body\s*>\s*\.board-card-reveal",
            css);
        Assert.DoesNotMatch(
            @"\.board-card:hover\s+\.board-card-title-text",
            css);
        Assert.DoesNotMatch(
            @"\.board-card:focus-within\s*>\s*\.card-body\s*>\s*\.board-card-reveal",
            css);
        Assert.DoesNotMatch(
            @"\.board-card:focus-within\s+\.board-card-title-text",
            css);
    }

    [Fact]
    public void DescriptionHoverFocusAndExpandedClass_OverlayTheExcerpt()
    {
        var css = StripComments(RepositorySource.Read(StylesheetPath));

        Assert.Matches(@"\.board-card-reveal:hover:not\(\.is-collapsed\)\s+\.board-card-excerpt-full[^{]*\{[^}]*position\s*:\s*absolute", css);
        Assert.Matches(@"\.board-card-reveal:focus-within:not\(\.is-collapsed\)\s+\.board-card-excerpt-full[^{]*\{[^}]*position\s*:\s*absolute", css);
        Assert.Matches(@"\.board-card-reveal\.is-expanded\s+\.board-card-excerpt-full[^{]*\{[^}]*position\s*:\s*absolute", css);
        Assert.DoesNotMatch(@"\.board-card-reveal:hover\s+\.board-card-excerpt-full", css);
        var hoverMedia = css.IndexOf(".board-card-reveal:hover:not(.is-collapsed) .board-card-excerpt-full", StringComparison.Ordinal);
        Assert.True(hoverMedia > 0, "hover overlay rule is missing");
        var mediaBefore = css.LastIndexOf("@media (hover: hover)", hoverMedia, StringComparison.Ordinal);
        Assert.True(mediaBefore >= 0, "description hover overlay must be gated behind (hover: hover)");
    }

    [Fact]
    public void FleetFooter_StaysAboveTheOverlay()
    {
        var css = StripComments(RepositorySource.Read(StylesheetPath));
        var footer = Regex.Match(css, @"\.board-card-fleet-row\s*\{(?<body>[^}]*)\}");
        Assert.True(footer.Success, "app.css has no .board-card-fleet-row rule");
        Assert.Matches(@"z-index\s*:\s*8\s*;", footer.Groups["body"].Value);
        Assert.Matches(@"position\s*:\s*relative\s*;", footer.Groups["body"].Value);
    }

    [Fact]
    public void FleetRail_HasNamedSegmentsAndOneStatusChip()
    {
        var markup = RepositorySource.Read(CardMarkupPath);
        var css = StripComments(RepositorySource.Read(StylesheetPath));
        Assert.Contains("@if (journey.Visible)", markup);
        Assert.Contains("role=\"img\" aria-label=\"@journey.Label\"", markup);
        Assert.Contains("title=\"@segment.Title\"", markup);
        Assert.Single(Regex.Matches(markup, "board-card-fleet-chip"));
        Assert.DoesNotContain("board-card-queue-badge", markup);
        Assert.Matches(@"\.board-card-rail span\s*\{[^}]*height:\s*5px", css);
        foreach (var state in new[] { "done", "current", "your-turn", "stuck" })
            Assert.Contains($".board-card-rail .{state}", css);
        foreach (var status in new[] { "fleet", "you", "stuck", "done", "idle" })
            Assert.Contains($".board-card-fleet-chip.is-{status}", css);
    }

    [Fact]
    public void SelectionButton_AccessibleNameStartsWithVisibleLabelInBothStates()
    {
        var markup = RepositorySource.Read(CardMarkupPath);
        Assert.Contains("var selectionLabel = IsSelected ? \"Selected\" : \"Select\";", markup);
        Assert.Contains("aria-label=\"@selectionLabel @Task.Name for Fleet queue\"", markup);
        Assert.Contains(">@selectionLabel</button>", markup);
    }

    [Fact]
    public void QueueButton_IsLabeledAndBulkSelectionIsSeparateFromDone()
    {
        var markup = RepositorySource.Read(CardMarkupPath);
        Assert.Single(Regex.Matches(markup, "type=\"checkbox\""));
        Assert.Contains("checked=\"@IsDone\"", markup);
        Assert.Contains("aria-pressed=\"@(IsSelected", markup);
        Assert.Contains("@onclick=\"OnSelectClick\"", markup);
        var footer = markup[markup.IndexOf("board-card-fleet-row", StringComparison.Ordinal)..];
        Assert.Contains("@onclick=\"OnQueueButtonClick\"", footer);
        Assert.Contains("IsQueued ? \"Queued ▾\" : \"Send to fleet\"", footer);
        Assert.Contains("open menu to remove from queue", footer);
        Assert.Contains("IsQueued ? OnQueuedButton.InvokeAsync(Task) : OnQueueForFleet.InvokeAsync(Task)", footer);
        Assert.Contains(".board-card-fleet-row button:focus-visible", RepositorySource.Read(StylesheetPath));
    }

    [Fact]
    public void TouchBranch_DoesNotForceTheDescriptionOpen()
    {
        var css = StripComments(RepositorySource.Read(StylesheetPath));
        Assert.Contains("@media (hover: none)", css, StringComparison.Ordinal);
        Assert.DoesNotMatch(@"\.board-card-reveal\s*\{[^}]*grid-template-rows\s*:\s*1fr", css);
        Assert.DoesNotMatch(@"@media\s*\(\s*hover\s*:\s*none\s*\)[\s\S]*\.board-card-reveal\s*\{[^}]*opacity\s*:\s*1", css);
    }

    [Fact]
    public void CardMarkup_MakesTheDescriptionAFocusableTapTargetThatStopsCardOpen()
    {
        var markup = RepositorySource.Read(CardMarkupPath);
        Assert.Contains("board-card-@Task.Id-description", markup, StringComparison.Ordinal);
        Assert.Contains("tabindex=\"0\"", markup, StringComparison.Ordinal);
        Assert.Contains("@onclick:stopPropagation=\"true\"", markup, StringComparison.Ordinal);
        Assert.Contains("@onpointerdown:stopPropagation=\"true\"", markup, StringComparison.Ordinal);
        Assert.Contains("is-expanded", markup, StringComparison.Ordinal);
        Assert.Contains("is-collapsed", markup, StringComparison.Ordinal);
        Assert.Contains("ToggleDescription", markup, StringComparison.Ordinal);
        Assert.Contains("board-card-excerpt-full", markup, StringComparison.Ordinal);
        Assert.Contains("aria-describedby=", markup, StringComparison.Ordinal);
        Assert.Contains("board-card-@Task.Id-excerpt-full", markup, StringComparison.Ordinal);
        Assert.DoesNotContain("board-card-excerpt-full mb-0\" aria-hidden=\"true\"", markup, StringComparison.Ordinal);
        Assert.Contains("board-card-@Task.Id-queue-fleet-btn", markup, StringComparison.Ordinal);
        Assert.Contains("board-card-fleet-row", markup, StringComparison.Ordinal);
    }

    [Fact]
    public void BoardDrag_IgnoresTheDescriptionTarget()
    {
        var js = RepositorySource.Read("src/KanbanFlow/wwwroot/js/kanbanflow.js");
        var init = js.IndexOf("initBoardDragDrop:", StringComparison.Ordinal);
        Assert.True(init >= 0, "kanbanflow.js has no initBoardDragDrop");
        var next = js.IndexOf("initLeftNavDragDrop:", init, StringComparison.Ordinal);
        Assert.True(next > init, "initBoardDragDrop is not followed by initLeftNavDragDrop");
        var boardInit = js[init..next];
        Assert.Contains("filter: '.board-card-reveal, .board-card-reveal *'", boardInit, StringComparison.Ordinal);
        Assert.Contains("preventOnFilter: false", boardInit, StringComparison.Ordinal);
    }

    private static string StripComments(string css) =>
        Regex.Replace(css, @"/\*.*?\*/", string.Empty, RegexOptions.Singleline);
}
