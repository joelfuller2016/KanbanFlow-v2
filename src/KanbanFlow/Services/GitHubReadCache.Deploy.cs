using System.Text.Json;

namespace KanbanFlow.Services;

public sealed partial class GitHubReadCache
{
    internal async Task<bool> ContainsMergeAsync(string owner, string repo, string mergeSha, string deploySha, CancellationToken ct)
    {
        var repository = Normalize(owner, repo);
        await allowlist.EnsureApprovedAsync(owner, repo, ct);
        ThrowIfPullCooldown(clock.GetUtcNow());
        try
        {
            var credential = await client.ResolveCredentialAsync(ct);
            var url = $"https://api.github.com/repos/{repository}/compare/{Uri.EscapeDataString(mergeSha)}...{Uri.EscapeDataString(deploySha)}?per_page=1";
            var json = await GetCachedAsync(url, credential, ct);
            using var comparison = JsonDocument.Parse(json);
            var root = comparison.RootElement;
            var status = root.GetProperty("status").GetString();
            if (status is "behind" or "diverged") return false;
            if (status is not ("ahead" or "identical"))
                throw new JsonException("GitHub returned an unknown comparison status.");
            return string.Equals(root.GetProperty("merge_base_commit").GetProperty("sha").GetString(),
                mergeSha, StringComparison.OrdinalIgnoreCase);
        }
        catch (GitHubReadException ex) when (IsGitHubCooldown(ex))
        {
            RememberPullCooldown(ex);
            throw;
        }
    }
}
