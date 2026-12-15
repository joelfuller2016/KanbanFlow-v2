namespace KanbanFlow.Services;

public interface IMarkdownRenderer
{
    string RenderToSafeHtml(string? markdown);

    string RenderToSafeHtmlWithSourceLines(string? markdown) => RenderToSafeHtml(markdown);

    string RenderToSafeHtmlForWiki(string? markdown, bool includeSourceLines = false) =>
        includeSourceLines ? RenderToSafeHtmlWithSourceLines(markdown) : RenderToSafeHtml(markdown);
}
