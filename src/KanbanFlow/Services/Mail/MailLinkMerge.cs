using KanbanFlow.Models.Mail;

namespace KanbanFlow.Services.Mail;

/// <summary>
/// Collapses email links that come to share one target: when conversations merge, or when a deleted task or
/// feature turns its links into project links.
/// </summary>
internal static class MailLinkMerge
{
    /// <summary>
    /// The links to remove from links that all have the same email or conversation as their target. Per project:
    /// where a "not this project" mark meets a link, the latest decision wins, as when a person links or rejects. Only
    /// a verified link or one a person made is such a decision; a suggestion from a rule, the thread, AI or a tie never
    /// outweighs a mark and goes with it. Then one link stays per task and feature, the verified one first, then the
    /// most recent; one mark stays too.
    /// </summary>
    public static IReadOnlyList<MailLink> Redundant(IEnumerable<MailLink> sameTarget)
    {
        var remove = new List<MailLink>();
        foreach (var project in sameTarget.GroupBy(l => l.ProjectId))
        {
            var rejections = project.Where(l => l.State == MailLinkState.Rejected).ToList();
            var links = project.Where(l => l.State != MailLinkState.Rejected).ToList();
            if (rejections.Count > 0 && links.Count > 0)
            {
                var decisions = links.Where(l => l.State == MailLinkState.Verified || l.Source == MailLinkSource.User).ToList();
                if (decisions.Count == 0 || rejections.Max(l => l.UpdatedAt) >= decisions.Max(l => l.UpdatedAt))
                {
                    remove.AddRange(links);
                    links.Clear();
                }
                else
                {
                    remove.AddRange(rejections);
                    rejections.Clear();
                }
            }
            remove.AddRange(rejections.OrderByDescending(l => l.UpdatedAt).ThenByDescending(l => l.Id).Skip(1));
            foreach (var same in links.GroupBy(l => (l.TaskItemId, l.FeatureId)))
            {
                remove.AddRange(same.OrderBy(l => l.State == MailLinkState.Verified ? 0 : 1)
                    .ThenByDescending(l => l.UpdatedAt).ThenByDescending(l => l.Id).Skip(1));
            }
        }
        return remove;
    }
}
