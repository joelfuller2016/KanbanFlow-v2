using System.Text.RegularExpressions;
using KanbanFlow.Data;
using KanbanFlow.Models;
using Microsoft.EntityFrameworkCore;

namespace KanbanFlow.Services;

public sealed record CardMatch(int Id, string Title, int ProjectId, string ProjectName, string Column);

public static class CardSearch
{
    public static async Task<List<CardMatch>> FindAsync(AppDbContext db, string? query, int[]? projectIds, CancellationToken ct, GitHubReadCache? cache = null)
    {
        if (string.IsNullOrWhiteSpace(query) || projectIds is []) return [];
        var term = query.Trim();
        var cards = db.Tasks.AsNoTracking();
        if (projectIds != null)
            cards = cards.Where(t => projectIds.Contains(t.Feature.ProjectId));

        if (int.TryParse(term.StartsWith('#') ? term[1..] : term, out var id))
            cards = cards.Where(t => t.Id == id);
        else
        {
            // SQLite's upper() only handles ASCII. Its EF provider runs REGEXP with .NET casing.
            var pattern = "(?i)" + Regex.Escape(term);
            cards = cards.Where(t => Regex.IsMatch(t.Name, pattern));
        }

        var matches = await cards.OrderByDescending(t => t.UpdatedAt).ThenByDescending(t => t.Id).Take(20)
            .Select(t => new CardMatch(t.Id, t.Name, t.Feature.ProjectId, t.Feature.Project.Name,
                t.Status == WorkStatus.InProgress ? "In Progress" : t.Status == WorkStatus.Todo ? "To Do" : t.Status.ToString()))
            .ToListAsync(ct);
        if (matches.Count == 0) return matches;
        var decisions = await FleetDecision.ReadAsync(db, cache, ct, taskIds: matches.Select(m => m.Id).ToArray());
        return matches.Select(m => decisions.TryGetValue(m.Id, out var decision)
            ? m with { Column = decision.StageLabel } : m).ToList();
    }
}
