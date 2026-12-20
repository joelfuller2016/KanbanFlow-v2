using System.Globalization;
using System.Net;
using System.Text;

namespace KanbanFlow.Services.Exports;

public sealed record DiagramLegendEntry(
    int Number,
    string Title,
    string Subtitle,
    string Type,
    string Status,
    string StatusBg,
    string StatusFg,
    string Summary,
    string? TechnicalSummary = null);

public sealed record DiagramLegendZone(
    string ZoneId,
    string Title,
    string Subtitle,
    string Accent,
    IReadOnlyList<DiagramLegendEntry> Entries);

public sealed record DiagramEdgeLegendEntry(
    string Label,
    string Color,
    string Dash);

public sealed record RenderedMapDiagram(
    string ViewKey,
    string Title,
    string Subtitle,
    int NodeCount,
    int EdgeCount,
    string SvgMarkup,
    IReadOnlyList<DiagramLegendZone> LegendZones,
    IReadOnlyList<DiagramEdgeLegendEntry> EdgeTypeLegend);

/// <summary>
/// Renders <see cref="SystemMapView"/> diagrams into print-optimized standalone vector SVGs
/// with numbered node callouts and grouped explanatory legends.
/// </summary>
public static class SystemMapSvgRenderer
{
    private static readonly Dictionary<string, string> LayeredEdgeColors = new(StringComparer.OrdinalIgnoreCase)
    {
        ["deploy"] = "#2563eb",
        ["runtime"] = "#059669",
        ["config"] = "#d97706",
        ["planned"] = "#475569",
        ["package"] = "#9333ea",
        ["cms"] = "#db2777",
        ["schema"] = "#0891b2"
    };

    private static readonly Dictionary<string, (string Bg, string Fg)> PrintStatusPalette = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Live"] = ("#d1fae5", "#065f46"),
        ["Active"] = ("#dbeafe", "#1e40af"),
        ["CMS Layer"] = ("#fce7f3", "#9d174d"),
        ["Code Layer"] = ("#ede9fe", "#5b21b6"),
        ["Browser JS"] = ("#cffafe", "#155e75"),
        ["API Endpoint"] = ("#ccfbf1", "#115e59"),
        ["Pages Hub"] = ("#e0f2fe", "#075985"),
        ["Manual"] = ("#e0e7ff", "#3730a3"),
        ["Private VNet"] = ("#fef3c7", "#92400e"),
        ["Planned"] = ("#f1f5f9", "#475569"),
        ["Legacy Live"] = ("#fee2e2", "#991b1b"),
        ["Legacy Test"] = ("#ffedd5", "#9a3412"),
        ["Retiring"] = ("#fce7f3", "#9d174d"),
        ["Prototype"] = ("#f3e8ff", "#6b21a8"),
        ["Pending"] = ("#fef9c3", "#854d0e"),
        ["Local PC"] = ("#e0f2fe", "#075985"),
        ["SQL DB"] = ("#cffafe", "#155e75"),
        ["Stored Proc"] = ("#dbeafe", "#1e40af"),
        ["SQL Table"] = ("#d1fae5", "#065f46"),
        ["CMS Table"] = ("#fce7f3", "#9d174d"),
        ["SaaS License"] = ("#ccfbf1", "#115e59"),
        ["Disabled"] = ("#f1f5f9", "#475569"),
        ["Orphan"] = ("#fee2e2", "#991b1b")
    };

    private static readonly Dictionary<string, string> ExecutiveEdgeLabels = new(StringComparer.OrdinalIgnoreCase)
    {
        ["deploy"] = "Release Flow",
        ["runtime"] = "Website Data Flow",
        ["config"] = "Security & Settings",
        ["planned"] = "Planned Connection",
        ["package"] = "Shared Software Components",
        ["cms"] = "Content & Media Updates",
        ["schema"] = "Database Structure"
    };

    private static readonly Dictionary<string, (string Label, string Bg, string Fg)> ExecutiveStatusMap = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Live"] = ("Active", "#ecfdf5", "#065f46"),
        ["Active"] = ("Active", "#eff6ff", "#1e40af"),
        ["CMS Layer"] = ("CMS Layer", "#f8fafc", "#334155"),
        ["Code Layer"] = ("Application Code", "#f8fafc", "#334155"),
        ["Browser JS"] = ("Web Page Script", "#f8fafc", "#334155"),
        ["API Endpoint"] = ("Data Service", "#f0fdfa", "#115e59"),
        ["Pages Hub"] = ("Page Layouts", "#f8fafc", "#334155"),
        ["Manual"] = ("Manual Process", "#f3f4f6", "#374151"),
        ["Private VNet"] = ("Built (Internal)", "#f3f4f6", "#374151"),
        ["Planned"] = ("Planned", "#f3f4f6", "#4b5563"),
        ["Legacy Live"] = ("Current Live", "#fef2f2", "#991b1b"),
        ["Legacy Test"] = ("Legacy Test", "#fff7ed", "#9a3412"),
        ["Retiring"] = ("Retiring", "#fdf2f8", "#9d174d"),
        ["Prototype"] = ("Early Draft", "#f3f4f6", "#4b5563"),
        ["Pending"] = ("In Progress", "#fef3c7", "#92400e"),
        ["Local PC"] = ("Workstation", "#f3f4f6", "#374151"),
        ["SQL DB"] = ("Database", "#f0f9ff", "#075985"),
        ["Stored Proc"] = ("Database Query", "#f0f9ff", "#075985"),
        ["SQL Table"] = ("Database Table", "#ecfdf5", "#065f46"),
        ["CMS Table"] = ("CMS Table", "#f8fafc", "#334155"),
        ["SaaS License"] = ("Software License", "#f0fdfa", "#115e59"),
        ["Sandbox VM"] = ("Separate Cloud", "#f3f4f6", "#374151"),
        ["Sandbox"] = ("Separate Cloud", "#f3f4f6", "#374151"),
        ["Stopped"] = ("Inactive", "#f3f4f6", "#4b5563"),
        ["Disabled"] = ("Paused", "#f3f4f6", "#4b5563"),
        ["Orphan"] = ("Unused", "#fef2f2", "#991b1b")
    };

    public static RenderedMapDiagram? RenderView(
        SystemMapData data,
        string viewKey,
        string title,
        string subtitle,
        bool executiveMode = true)
    {
        ArgumentNullException.ThrowIfNull(data);
        // Same nodes-aware resolution as SystemMapLoader.ResolveExportViews: a populated
        // dictionary entry wins, otherwise fall back to the populated ordered view, so an
        // empty metadata stub under the same key never renders an empty diagram.
        data.Views.TryGetValue(viewKey, out var fromDict);
        var ordered = data.ViewOrder.FirstOrDefault(v => string.Equals(v.Id?.Trim(), viewKey, StringComparison.OrdinalIgnoreCase));
        var view = fromDict is { Nodes.Count: > 0 } ? fromDict : (ordered ?? fromDict);
        if (view is null)
            return null;

        var nodeW = data.NodeW > 0 ? data.NodeW : 244;
        var nodeH = data.NodeH > 0 ? data.NodeH : 66;
        var zoneById = new Dictionary<string, SystemMapZone>(StringComparer.OrdinalIgnoreCase);
        var zoneIndexById = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < view.Zones.Count; i++)
        {
            // A zone without an id cannot be looked up, and a null key would throw.
            if (string.IsNullOrWhiteSpace(view.Zones[i].Id))
                continue;
            zoneById[view.Zones[i].Id] = view.Zones[i];
            zoneIndexById[view.Zones[i].Id] = i;
        }

        // Studio bundles are outside input: a node with no id, or a repeated id, must not fail the
        // whole export. Draw the nodes that have an id, keeping the first of any repeated one.
        var nodes = SystemMapLoader.UsableNodes(view);
        var nodeById = nodes.ToDictionary(n => n.Id, StringComparer.OrdinalIgnoreCase);

        // Deterministic left-to-right, top-to-bottom scan order within each zone.
        var orderedNodes = nodes
            .OrderBy(n => n.Zone is not null && zoneIndexById.TryGetValue(n.Zone, out var zi) ? zi : int.MaxValue)
            .ThenBy(n => (int)Math.Round(n.Y / 20.0))
            .ThenBy(n => n.X)
            .ThenBy(n => n.Id, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var numberByNodeId = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < orderedNodes.Count; i++)
        {
            numberByNodeId[orderedNodes[i].Id] = i + 1;
        }

        var sb = new StringBuilder(32768);
        sb.Append(CultureInfo.InvariantCulture,
            $"<svg class=\"map-svg\" viewBox=\"0 0 {Fmt(view.WorldW)} {Fmt(view.WorldH)}\" xmlns=\"http://www.w3.org/2000/svg\" role=\"img\" aria-label=\"{Esc(title)}\">\n");

        // Arrowhead marker definitions for all edge types.
        sb.Append("  <defs>\n");
        var allEdgeTypes = new HashSet<string>(LayeredEdgeColors.Keys, StringComparer.OrdinalIgnoreCase);
        foreach (var k in data.EdgeStyle.Keys) allEdgeTypes.Add(k);
        foreach (var edge in view.Edges)
        {
            if (!string.IsNullOrWhiteSpace(edge.Type))
                allEdgeTypes.Add(edge.Type!);
        }

        foreach (var edgeType in allEdgeTypes)
        {
            var color = ResolveEdgeColor(data, view, edgeType);
            var safeType = SanitizeIdToken(edgeType);
            sb.Append(CultureInfo.InvariantCulture,
                $"    <marker id=\"arrow-{safeType}-{SanitizeIdToken(viewKey)}\" viewBox=\"0 0 10 10\" refX=\"8.5\" refY=\"5\" markerWidth=\"6.5\" markerHeight=\"6.5\" orient=\"auto-start-reverse\">\n");
            sb.Append(CultureInfo.InvariantCulture,
                $"      <path d=\"M 0 1.2 L 9 5 L 0 8.8 z\" fill=\"{Esc(color)}\" />\n");
            sb.Append("    </marker>\n");
        }
        sb.Append("  </defs>\n");

        // Light print background
        sb.Append(CultureInfo.InvariantCulture,
            $"  <rect x=\"0\" y=\"0\" width=\"{Fmt(view.WorldW)}\" height=\"{Fmt(view.WorldH)}\" rx=\"12\" fill=\"#ffffff\" />\n");

        // Zones
        foreach (var z in view.Zones)
        {
            var rawZoneTitle = (executiveMode ? (z.ExecutiveTitle ?? z.Title) : z.Title) ?? string.Empty;
            var rawZoneSub = (executiveMode ? (z.ExecutiveSub ?? z.Sub) : z.Sub) ?? string.Empty;
            var zoneTitleMaxChars = Math.Max(16, (int)((z.W - 24) / 6.6));
            var zoneSubMaxChars = Math.Max(20, (int)((z.W - 24) / 5.7));
            var zoneTitle = Truncate(rawZoneTitle, zoneTitleMaxChars);
            var zoneSub = Truncate(rawZoneSub, zoneSubMaxChars);
            var accent = NormalizeHexColor(z.Accent, "#3b82f6");
            sb.Append("  <g>\n");
            sb.Append(CultureInfo.InvariantCulture,
                $"    <rect x=\"{Fmt(z.X)}\" y=\"{Fmt(z.Y)}\" width=\"{Fmt(z.W)}\" height=\"{Fmt(z.H)}\" rx=\"12\" fill=\"#fafafa\" fill-opacity=\"0.9\" stroke=\"{Esc(accent)}\" stroke-opacity=\"0.42\" stroke-width=\"1.4\" />\n");
            sb.Append(CultureInfo.InvariantCulture,
                $"    <rect x=\"{Fmt(z.X)}\" y=\"{Fmt(z.Y)}\" width=\"{Fmt(z.W)}\" height=\"42\" rx=\"12\" fill=\"{Esc(accent)}\" fill-opacity=\"0.08\" />\n");
            sb.Append(CultureInfo.InvariantCulture,
                $"    <text x=\"{Fmt(z.X + 12)}\" y=\"{Fmt(z.Y + 19)}\" fill=\"#111827\" font-family=\"Segoe UI, Arial, sans-serif\" font-size=\"11.8\" font-weight=\"700\">{Esc(zoneTitle)}</text>\n");
            sb.Append(CultureInfo.InvariantCulture,
                $"    <text x=\"{Fmt(z.X + 12)}\" y=\"{Fmt(z.Y + 35)}\" fill=\"#4b5563\" font-family=\"Segoe UI, Arial, sans-serif\" font-size=\"10.8\">{Esc(zoneSub)}</text>\n");
            sb.Append("  </g>\n");
        }

        // Highlights (e.g. "YET TO BE BUILT" or "TARGET MODE")
        if (view.Highlights is not null)
        {
            foreach (var hl in view.Highlights)
            {
                var color = NormalizeHexColor(hl.Color, "#ea580c");
                var fillOp = Fmt(hl.FillOpacity ?? 0.065);
                var hlLabel = executiveMode ? (hl.ExecutiveLabel ?? hl.Label) : hl.Label;
                sb.Append("  <g>\n");
                if (!string.IsNullOrWhiteSpace(hl.Path))
                {
                    sb.Append(CultureInfo.InvariantCulture,
                        $"    <path d=\"{Esc(hl.Path)}\" fill=\"{Esc(color)}\" fill-opacity=\"{fillOp}\" stroke=\"{Esc(color)}\" stroke-width=\"2.5\" stroke-dasharray=\"9,5\" />\n");
                }
                else if (hl.X.HasValue && hl.Y.HasValue && hl.W.HasValue && hl.H.HasValue)
                {
                    sb.Append(CultureInfo.InvariantCulture,
                        $"    <rect x=\"{Fmt(hl.X.Value)}\" y=\"{Fmt(hl.Y.Value)}\" width=\"{Fmt(hl.W.Value)}\" height=\"{Fmt(hl.H.Value)}\" rx=\"16\" fill=\"{Esc(color)}\" fill-opacity=\"{fillOp}\" stroke=\"{Esc(color)}\" stroke-width=\"2.5\" stroke-dasharray=\"9,5\" />\n");
                }

                if (!string.IsNullOrWhiteSpace(hlLabel))
                {
                    var bw = Math.Max(hl.BadgeW ?? 180, hlLabel!.Length * 6.4 + 26);
                    var bx = hl.BadgeX ?? ((hl.X ?? 0) + 18);
                    var by = hl.BadgeY ?? ((hl.Y ?? 0) - 12);
                    sb.Append(CultureInfo.InvariantCulture,
                        $"    <rect x=\"{Fmt(bx)}\" y=\"{Fmt(by)}\" width=\"{Fmt(bw)}\" height=\"24\" rx=\"12\" fill=\"{Esc(color)}\" />\n");
                    sb.Append(CultureInfo.InvariantCulture,
                        $"    <text x=\"{Fmt(bx + bw / 2)}\" y=\"{Fmt(by + 16)}\" fill=\"#ffffff\" font-family=\"Segoe UI, Arial, sans-serif\" font-size=\"11\" font-weight=\"700\" text-anchor=\"middle\">{Esc(hlLabel)}</text>\n");
                }
                sb.Append("  </g>\n");
            }
        }

        // Edges + optional edge labels
        var isLayered = string.Equals(view.EdgeFlow, "layered", StringComparison.OrdinalIgnoreCase);
        var usedEdgeTypes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var edgeLabelMarkup = new StringBuilder();

        for (var idx = 0; idx < view.Edges.Count; idx++)
        {
            var e = view.Edges[idx];
            if (!nodeById.TryGetValue(e.From, out var fromNode) || !nodeById.TryGetValue(e.To, out var toNode))
                continue;

            var edgeType = string.IsNullOrWhiteSpace(e.Type) ? "runtime" : e.Type!;
            usedEdgeTypes.Add(edgeType);

            var geom = ComputeEdgeGeom(view, zoneById, fromNode, toNode, nodeW, nodeH, e, idx % 3);
            var color = ResolveEdgeColor(data, view, edgeType);
            var dash = ResolveEdgeDash(data, view, edgeType);
            var markerId = $"arrow-{SanitizeIdToken(edgeType)}-{SanitizeIdToken(viewKey)}";
            var dashAttr = string.IsNullOrEmpty(dash) ? string.Empty : $" stroke-dasharray=\"{Esc(dash)}\"";

            sb.Append(CultureInfo.InvariantCulture,
                $"  <path d=\"{geom.PathData}\" fill=\"none\" stroke=\"{Esc(color)}\" stroke-width=\"{(isLayered ? "2.6" : "1.8")}\" stroke-opacity=\"0.92\"{dashAttr} marker-end=\"url(#{markerId})\" />\n");

            if (!executiveMode && view.ShowEdgeLabels && !geom.HideLabel && !string.IsNullOrWhiteSpace(e.Label))
            {
                var lbl = Truncate(e.Label!, 24);
                var lw = Math.Max(46, lbl.Length * 5.6 + 12);
                var lx = geom.MidX - lw / 2;
                var ly = geom.MidY - 8;
                edgeLabelMarkup.Append(CultureInfo.InvariantCulture,
                    $"  <g>\n    <rect x=\"{Fmt(lx)}\" y=\"{Fmt(ly)}\" width=\"{Fmt(lw)}\" height=\"16\" rx=\"4\" fill=\"#ffffff\" fill-opacity=\"0.94\" stroke=\"{Esc(color)}\" stroke-opacity=\"0.45\" stroke-width=\"0.9\" />\n    <text x=\"{Fmt(geom.MidX)}\" y=\"{Fmt(geom.MidY + 3)}\" fill=\"{Esc(color)}\" font-family=\"Segoe UI, Arial, sans-serif\" font-size=\"9.2\" font-weight=\"600\" text-anchor=\"middle\">{Esc(lbl)}</text>\n  </g>\n");
            }
        }

        sb.Append(edgeLabelMarkup);

        // Node cards with numbered callouts
        foreach (var n in orderedNodes)
        {
            var number = numberByNodeId[n.Id];
            var accent = n.Zone is not null && zoneById.TryGetValue(n.Zone, out var z)
                ? NormalizeHexColor(z.Accent, "#334155")
                : "#334155";
            var badgeBg = executiveMode ? "#1f2937" : accent;
            var (statusText, statusBg, statusFg) = ResolveStatusPresentation(data, n.Status, executiveMode);

            var rawTitle = executiveMode ? (n.ExecutiveTitle ?? n.Title) : n.Title;
            var rawSub = executiveMode ? (n.ExecutiveSub ?? n.Sub ?? string.Empty) : (n.Sub ?? string.Empty);
            var titleText = Truncate(rawTitle, 24);
            var subText = Truncate(rawSub, 30);
            var pillW = Math.Max(46, statusText.Length * 6.3 + 14);
            var pillY = nodeH - 20;

            sb.Append(CultureInfo.InvariantCulture, $"  <g transform=\"translate({Fmt(n.X)}, {Fmt(n.Y)})\">\n");
            sb.Append(CultureInfo.InvariantCulture,
                $"    <rect x=\"0\" y=\"0\" width=\"{Fmt(nodeW)}\" height=\"{Fmt(nodeH)}\" rx=\"8\" fill=\"#ffffff\" stroke=\"#cbd5e1\" stroke-width=\"1.2\" />\n");
            sb.Append(CultureInfo.InvariantCulture,
                $"    <rect x=\"0\" y=\"0\" width=\"4.5\" height=\"{Fmt(nodeH)}\" rx=\"2\" fill=\"{Esc(accent)}\" fill-opacity=\"0.82\" />\n");
            sb.Append(CultureInfo.InvariantCulture,
                $"    <text x=\"12\" y=\"21\" fill=\"#111827\" font-family=\"Segoe UI, Arial, sans-serif\" font-size=\"12\" font-weight=\"700\">{Esc(titleText)}</text>\n");
            sb.Append(CultureInfo.InvariantCulture,
                $"    <text x=\"12\" y=\"38\" fill=\"#4b5563\" font-family=\"Segoe UI, Arial, sans-serif\" font-size=\"10.6\">{Esc(subText)}</text>\n");
            sb.Append(CultureInfo.InvariantCulture,
                $"    <rect x=\"12\" y=\"{Fmt(pillY)}\" width=\"{Fmt(pillW)}\" height=\"15\" rx=\"7.5\" fill=\"{Esc(statusBg)}\" />\n");
            sb.Append(CultureInfo.InvariantCulture,
                $"    <text x=\"{Fmt(12 + pillW / 2)}\" y=\"{Fmt(pillY + 11)}\" fill=\"{Esc(statusFg)}\" font-family=\"Segoe UI, Arial, sans-serif\" font-size=\"9.5\" font-weight=\"600\" text-anchor=\"middle\">{Esc(statusText)}</text>\n");

            // Numbered callout circle (top-right inside card)
            var cx = nodeW - 15;
            const double cy = 14;
            sb.Append(CultureInfo.InvariantCulture,
                $"    <circle cx=\"{Fmt(cx)}\" cy=\"{Fmt(cy)}\" r=\"10.5\" fill=\"{Esc(badgeBg)}\" stroke=\"#ffffff\" stroke-width=\"1.5\" />\n");
            sb.Append(CultureInfo.InvariantCulture,
                $"    <text x=\"{Fmt(cx)}\" y=\"{Fmt(cy)}\" dy=\"0.35em\" fill=\"#ffffff\" font-family=\"Segoe UI, Arial, sans-serif\" font-size=\"10\" font-weight=\"700\" text-anchor=\"middle\">{number}</text>\n");
            sb.Append("  </g>\n");
        }

        sb.Append("</svg>");

        // Grouped legend matching exact zone order
        var legendZones = new List<DiagramLegendZone>();
        var groupedByZone = orderedNodes
            .GroupBy(n => n.Zone ?? string.Empty, StringComparer.OrdinalIgnoreCase)
            .OrderBy(g => zoneIndexById.TryGetValue(g.Key, out var zi) ? zi : int.MaxValue);

        foreach (var group in groupedByZone)
        {
            zoneById.TryGetValue(group.Key, out var zone);
            var entries = group.Select(n =>
            {
                var (statusLabel, statusBg, statusFg) = ResolveStatusPresentation(data, n.Status, executiveMode);
                var entryTitle = executiveMode ? (n.ExecutiveTitle ?? n.Title) : n.Title;
                var entrySub = executiveMode ? (n.ExecutiveRole ?? n.ExecutiveSub ?? n.Sub ?? string.Empty) : (n.Sub ?? string.Empty);
                var plainSummary = n.ExecutiveSummary ?? n.Summary ?? string.Empty;
                var techSummary = !executiveMode && !string.IsNullOrWhiteSpace(n.ExecutiveSummary) && !string.Equals(n.ExecutiveSummary, n.Summary, StringComparison.Ordinal)
                    ? n.Summary
                    : null;

                return new DiagramLegendEntry(
                    Number: numberByNodeId[n.Id],
                    Title: entryTitle,
                    Subtitle: entrySub,
                    Type: n.Type ?? string.Empty,
                    Status: statusLabel,
                    StatusBg: statusBg,
                    StatusFg: statusFg,
                    Summary: plainSummary,
                    TechnicalSummary: techSummary);
            }).ToList();

            var zTitle = executiveMode
                ? (zone?.ExecutiveTitle ?? zone?.Title ?? (string.IsNullOrWhiteSpace(group.Key) ? "Additional Items" : group.Key))
                : (zone?.Title ?? (string.IsNullOrWhiteSpace(group.Key) ? "Additional Nodes" : group.Key));
            var zSub = executiveMode ? (zone?.ExecutiveSub ?? zone?.Sub ?? string.Empty) : (zone?.Sub ?? string.Empty);

            legendZones.Add(new DiagramLegendZone(
                ZoneId: group.Key,
                Title: zTitle,
                Subtitle: zSub,
                Accent: NormalizeHexColor(zone?.Accent, "#334155"),
                Entries: entries));
        }

        var edgeTypeLegend = usedEdgeTypes
            .Select(et =>
            {
                var fallbackLabel = data.EdgeStyle.TryGetValue(et, out var st) && !string.IsNullOrWhiteSpace(st.Label) ? st.Label! : et;
                var label = executiveMode && ExecutiveEdgeLabels.TryGetValue(et, out var execLbl) ? execLbl : fallbackLabel;
                return new DiagramEdgeLegendEntry(
                    Label: label,
                    Color: ResolveEdgeColor(data, view, et),
                    Dash: ResolveEdgeDash(data, view, et));
            })
            .ToList();

        return new RenderedMapDiagram(
            ViewKey: viewKey,
            Title: title,
            Subtitle: subtitle,
            NodeCount: orderedNodes.Count,
            EdgeCount: view.Edges.Count,
            SvgMarkup: sb.ToString(),
            LegendZones: legendZones,
            EdgeTypeLegend: edgeTypeLegend);
    }

    private readonly record struct EdgeGeometry(string PathData, double MidX, double MidY, bool HideLabel);

    private static EdgeGeometry ComputeEdgeGeom(
        SystemMapView view,
        IReadOnlyDictionary<string, SystemMapZone> zoneById,
        SystemMapNode a,
        SystemMapNode b,
        double nodeW,
        double nodeH,
        SystemMapEdge edge,
        int idxOffset)
    {
        var ax = a.X;
        var ay = a.Y;
        var bx = b.X;
        var by = b.Y;
        var aCx = ax + nodeW / 2;
        var aCy = ay + nodeH / 2;
        var bCx = bx + nodeW / 2;
        var bCy = by + nodeH / 2;
        var dx = bCx - aCx;
        var dy = bCy - aCy;

        if (string.Equals(view.EdgeFlow, "layered", StringComparison.OrdinalIgnoreCase))
        {
            SystemMapZone? zoneA = null;
            SystemMapZone? zoneB = null;
            var hasZoneA = a.Zone is not null && zoneById.TryGetValue(a.Zone, out zoneA);
            var hasZoneB = b.Zone is not null && zoneById.TryGetValue(b.Zone, out zoneB);

            if (string.Equals(edge.Route, "left-trunk", StringComparison.OrdinalIgnoreCase) && hasZoneA)
            {
                var trunkX = zoneA!.X + 8;
                var y1 = ay + nodeH * 0.72;
                var y2 = by + nodeH * 0.5;
                const double r = 4;
                var d = string.Create(CultureInfo.InvariantCulture,
                    $"M {Fmt(ax)} {Fmt(y1)} L {Fmt(trunkX + r)} {Fmt(y1)} Q {Fmt(trunkX)} {Fmt(y1)} {Fmt(trunkX)} {Fmt(y1 + r)} L {Fmt(trunkX)} {Fmt(y2 - r)} Q {Fmt(trunkX)} {Fmt(y2)} {Fmt(trunkX + r)} {Fmt(y2)} L {Fmt(bx)} {Fmt(y2)}");
                return new EdgeGeometry(d, trunkX, (y1 + y2) / 2, true);
            }

            if (string.Equals(edge.Route, "right-trunk", StringComparison.OrdinalIgnoreCase) && hasZoneA)
            {
                var trunkX = zoneA!.X + zoneA.W - 8;
                var y1 = ay + nodeH * 0.72;
                var y2 = by + nodeH * 0.5;
                const double r = 4;
                var d = string.Create(CultureInfo.InvariantCulture,
                    $"M {Fmt(ax + nodeW)} {Fmt(y1)} L {Fmt(trunkX - r)} {Fmt(y1)} Q {Fmt(trunkX)} {Fmt(y1)} {Fmt(trunkX)} {Fmt(y1 + r)} L {Fmt(trunkX)} {Fmt(y2 - r)} Q {Fmt(trunkX)} {Fmt(y2)} {Fmt(trunkX - r)} {Fmt(y2)} L {Fmt(bx + nodeW)} {Fmt(y2)}");
                return new EdgeGeometry(d, trunkX, (y1 + y2) / 2, true);
            }

            double x1, yStart, x2, yEnd, c1x, c1y, c2x, c2y, mx, my;
            if (by >= ay + nodeH + 10)
            {
                x1 = aCx; yStart = ay + nodeH; x2 = bCx; yEnd = by;
                c1x = x1; c1y = yStart + (yEnd - yStart) * 0.5;
                c2x = x2; c2y = yEnd - (yEnd - yStart) * 0.5;
                mx = (x1 + x2) / 2;
                my = hasZoneA && hasZoneB && !string.Equals(zoneA!.Id, zoneB!.Id, StringComparison.OrdinalIgnoreCase)
                    ? (zoneA.Y + zoneA.H + zoneB.Y) / 2
                    : (yStart + yEnd) / 2;
            }
            else if (ay >= by + nodeH + 10)
            {
                x1 = aCx; yStart = ay; x2 = bCx; yEnd = by + nodeH;
                c1x = x1; c1y = yStart - (yStart - yEnd) * 0.5;
                c2x = x2; c2y = yEnd + (yStart - yEnd) * 0.5;
                mx = (x1 + x2) / 2;
                my = hasZoneA && hasZoneB && !string.Equals(zoneA!.Id, zoneB!.Id, StringComparison.OrdinalIgnoreCase)
                    ? (zoneB.Y + zoneB.H + zoneA.Y) / 2
                    : (yStart + yEnd) / 2;
            }
            else
            {
                if (dx >= 0) { x1 = ax + nodeW; yStart = aCy; x2 = bx; yEnd = bCy; }
                else { x1 = ax; yStart = aCy; x2 = bx + nodeW; yEnd = bCy; }
                c1x = (x1 + x2) / 2; c1y = yStart;
                c2x = (x1 + x2) / 2; c2y = yEnd;
                mx = (x1 + x2) / 2;
                my = (yStart + yEnd) / 2;
            }

            var path = string.Create(CultureInfo.InvariantCulture,
                $"M {Fmt(x1)} {Fmt(yStart)} C {Fmt(c1x)} {Fmt(c1y)}, {Fmt(c2x)} {Fmt(c2y)}, {Fmt(x2)} {Fmt(yEnd)}");
            return new EdgeGeometry(path, mx, my, false);
        }

        double ox1, oy1, ox2, oy2, oc1x, oc1y, oc2x, oc2y;
        if (Math.Abs(dx) < 110)
        {
            var distY = Math.Abs(dy);
            if (distY <= 110)
            {
                ox1 = aCx; ox2 = bCx;
                if (dy > 0) { oy1 = ay + nodeH; oy2 = by; }
                else { oy1 = ay; oy2 = by + nodeH; }
                oc1x = ox1; oc1y = (oy1 + oy2) / 2;
                oc2x = ox2; oc2y = (oy1 + oy2) / 2;
            }
            else
            {
                var bow = 34 + Math.Min(distY * 0.14, 64) + idxOffset * 10;
                ox1 = ax + nodeW; oy1 = aCy;
                ox2 = bx + nodeW; oy2 = bCy;
                oc1x = ox1 + bow; oc1y = oy1;
                oc2x = ox2 + bow; oc2y = oy2;
            }
        }
        else if (dx > 0)
        {
            ox1 = ax + nodeW; oy1 = aCy;
            ox2 = bx; oy2 = bCy;
            var pull = Math.Min(Math.Abs(dx) * 0.42, 185);
            oc1x = ox1 + pull; oc1y = oy1;
            oc2x = ox2 - pull; oc2y = oy2;
        }
        else
        {
            ox1 = ax; oy1 = aCy;
            ox2 = bx + nodeW; oy2 = bCy;
            var pull = Math.Min(Math.Abs(dx) * 0.42, 185);
            oc1x = ox1 - pull; oc1y = oy1;
            oc2x = ox2 + pull; oc2y = oy2;
        }

        var midX = 0.125 * ox1 + 0.375 * oc1x + 0.375 * oc2x + 0.125 * ox2;
        var midY = 0.125 * oy1 + 0.375 * oc1y + 0.375 * oc2y + 0.125 * oy2;
        var bezier = string.Create(CultureInfo.InvariantCulture,
            $"M {Fmt(ox1)} {Fmt(oy1)} C {Fmt(oc1x)} {Fmt(oc1y)}, {Fmt(oc2x)} {Fmt(oc2y)}, {Fmt(ox2)} {Fmt(oy2)}");
        return new EdgeGeometry(bezier, midX, midY, false);
    }

    private static string ResolveEdgeColor(SystemMapData data, SystemMapView view, string edgeType)
    {
        if (string.Equals(view.EdgeFlow, "layered", StringComparison.OrdinalIgnoreCase)
            && LayeredEdgeColors.TryGetValue(edgeType, out var layered))
        {
            return layered;
        }

        if (data.EdgeStyle.TryGetValue(edgeType, out var st) && !string.IsNullOrWhiteSpace(st.Color))
            return st.Color!;

        return "#475569";
    }

    private static string ResolveEdgeDash(SystemMapData data, SystemMapView view, string edgeType)
    {
        if (string.Equals(view.EdgeFlow, "layered", StringComparison.OrdinalIgnoreCase))
        {
            if (string.Equals(edgeType, "planned", StringComparison.OrdinalIgnoreCase)) return "8,5";
            if (string.Equals(edgeType, "config", StringComparison.OrdinalIgnoreCase)) return "7,4";
        }

        return data.EdgeStyle.TryGetValue(edgeType, out var st) ? (st.Dash ?? string.Empty) : string.Empty;
    }

    private static (string Label, string Bg, string Fg) ResolveStatusPresentation(SystemMapData data, string? status, bool executiveMode)
    {
        if (!string.IsNullOrWhiteSpace(status))
        {
            if (executiveMode && ExecutiveStatusMap.TryGetValue(status, out var exec))
                return exec;

            var (bg, fg) = ResolveStatusColors(data, status);
            return (status, bg, fg);
        }

        return ("Active", "#f1f5f9", "#334155");
    }

    private static (string Bg, string Fg) ResolveStatusColors(SystemMapData data, string? status)
    {
        if (!string.IsNullOrWhiteSpace(status))
        {
            if (PrintStatusPalette.TryGetValue(status, out var palette))
                return palette;

            if (data.StatusMeta.TryGetValue(status, out var meta) && !string.IsNullOrWhiteSpace(meta.Fg))
                return ("#f1f5f9", "#334155");
        }

        return ("#f1f5f9", "#334155");
    }

    private static string NormalizeHexColor(string? color, string fallback)
    {
        if (string.IsNullOrWhiteSpace(color)) return fallback;
        var trimmed = color.Trim();
        return trimmed.StartsWith('#') && (trimmed.Length == 4 || trimmed.Length == 7) ? trimmed : fallback;
    }

    private static string Truncate(string value, int maxLength) =>
        value.Length <= maxLength ? value : string.Concat(value.AsSpan(0, maxLength - 1), "…");

    private static string SanitizeIdToken(string value)
    {
        var sb = new StringBuilder(value.Length);
        foreach (var ch in value)
        {
            sb.Append(char.IsLetterOrDigit(ch) ? ch : '-');
        }
        return sb.Length > 0 ? sb.ToString() : "default";
    }

    private static string Fmt(double v) => v.ToString("0.##", CultureInfo.InvariantCulture);

    private static string Esc(string? s) => WebUtility.HtmlEncode(s ?? string.Empty);
}
