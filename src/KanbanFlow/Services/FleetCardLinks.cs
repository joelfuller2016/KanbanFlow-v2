namespace KanbanFlow.Services;

/// <summary>
/// Card links opened from the Fleet map carry the Fleet URL they came from, so closing
/// the card can return there. Other card links stay unchanged.
/// </summary>
public static class FleetCardLinks
{
    public static string WithFleetReturn(string cardUrl, string? fleetPath)
    {
        if (SafeFleetReturn(fleetPath) is not { } origin) return cardUrl;
        var separator = cardUrl.Contains('?', StringComparison.Ordinal) ? '&' : '?';
        return $"{cardUrl}{separator}from={Uri.EscapeDataString(origin)}";
    }

    /// <summary>
    /// A local Fleet path, including the lane query the map writes with history.pushState.
    /// Anything else is ignored so a card close cannot be redirected off Fleet.
    /// </summary>
    public static string? SafeFleetReturn(string? fleetPath)
    {
        if (string.IsNullOrWhiteSpace(fleetPath)) return null;
        var trimmed = fleetPath.Trim();
        if (trimmed.Contains('\\') || trimmed.Contains('\r') || trimmed.Contains('\n')
            || trimmed.Contains("://", StringComparison.Ordinal)
            || trimmed.StartsWith("//", StringComparison.Ordinal))
            return null;

        var path = trimmed.Split('?', '#')[0];
        if (!path.Equals("/fleet", StringComparison.OrdinalIgnoreCase)
            && !path.Equals("/fleet/", StringComparison.OrdinalIgnoreCase))
            return null;
        return trimmed;
    }

    public static string LanePath(string machine, string lane)
    {
        var query = "lane=" + Uri.EscapeDataString(lane);
        if (!string.IsNullOrEmpty(machine))
            query += "&machine=" + Uri.EscapeDataString(machine);
        return "/fleet?" + query;
    }
}
