namespace KanbanFlow.Models;

/// <summary>
/// A Markdown wiki page or folder scoped to a project (folders, sub-folders, links, runbooks, references).
/// Rendered through <c>MarkdownContent</c> and edited through <c>EditableMarkdown</c>.
/// </summary>
public sealed class ProjectDocument
{
    public int Id { get; set; }
    public int ProjectId { get; set; }
    public Project Project { get; set; } = null!;

    public int? ParentDocumentId { get; set; }
    public ProjectDocument? ParentDocument { get; set; }
    public List<ProjectDocument> ChildDocuments { get; set; } = [];

    public bool IsFolder { get; set; }
    public required string Title { get; set; }
    public string? Category { get; set; }
    public string Content { get; set; } = "";
    public bool IsPinned { get; set; }
    public int SortOrder { get; set; }
    public string? UpdatedBy { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
}
