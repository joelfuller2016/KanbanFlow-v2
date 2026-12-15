using System.Globalization;
using System.Net;
using System.Text;

namespace KanbanFlow.Services;

/// <summary>
/// Pure, DB-free offline SVG renderer for developer burndown / forecast timelines and daily velocity bars.
/// Safe for Interactive Server UI and standalone HTML/PDF executive plan exports.
/// </summary>
public static class VelocitySvgRenderer
{
    public static string RenderForecastChartSvg(
        ProjectVelocitySnapshot snapshot,
        int width = 760,
        int height = 270)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        var left = 52.0;
        var right = 24.0;
        var top = 36.0;
        var bottom = 44.0;
        var plotW = Math.Max(120.0, width - left - right);
        var plotH = Math.Max(80.0, height - top - bottom);

        if (snapshot.TotalPoints <= 0)
        {
            return $"""
                <svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 {width} {height}" role="img" aria-label="Story points burndown and delivery forecast chart" style="width:100%;height:auto;max-width:100%;display:block;">
                  <rect x="0" y="0" width="{width}" height="{height}" rx="8" fill="#ffffff" stroke="#e2e8f0" />
                  <text x="{width / 2}" y="{height / 2}" text-anchor="middle" font-family="Segoe UI, sans-serif" font-size="13" fill="#64748b">No tasks or story points to plot yet.</text>
                </svg>
                """;
        }

        var minDate = snapshot.BurndownHistory.Count > 0
            ? snapshot.BurndownHistory[0].Date
            : snapshot.AsOfDate;
        var maxForecastDate = snapshot.ForecastCurve.Count > 0
            ? snapshot.ForecastCurve[^1].Date
            : snapshot.AsOfDate;
        var maxDate = maxForecastDate > snapshot.AsOfDate ? maxForecastDate : snapshot.AsOfDate;
        if (maxDate == minDate)
            maxDate = minDate.AddDays(7);

        var totalDaySpan = Math.Max(1.0, maxDate.DayNumber - minDate.DayNumber);
        var maxY = Math.Max((double)snapshot.TotalPoints, 10.0);

        double MapX(DateOnly d) => left + ((d.DayNumber - minDate.DayNumber) / totalDaySpan) * plotW;
        double MapY(double pts) => top + plotH - (Math.Clamp(pts, 0, maxY) / maxY) * plotH;

        var sb = new StringBuilder(4096);
        sb.Append(CultureInfo.InvariantCulture,
            $"<svg xmlns=\"http://www.w3.org/2000/svg\" viewBox=\"0 0 {width} {height}\" role=\"img\" aria-label=\"Story points remaining burndown and velocity forecast curve\" style=\"width:100%;height:auto;max-width:100%;display:block;\">");
        sb.Append(CultureInfo.InvariantCulture,
            $"<rect x=\"0\" y=\"0\" width=\"{width}\" height=\"{height}\" rx=\"8\" fill=\"#ffffff\" stroke=\"#e2e8f0\" />");

        // Top legend
        sb.Append("<g font-family=\"Segoe UI, sans-serif\" font-size=\"10.5\" fill=\"#334155\">");
        sb.Append($"<rect x=\"{F(left)}\" y=\"12\" width=\"10\" height=\"3\" fill=\"#2563eb\" rx=\"1\" />");
        sb.Append($"<text x=\"{F(left + 14)}\" y=\"17\">Actual Remaining</text>");
        sb.Append($"<line x1=\"{F(left + 125)}\" y1=\"13.5\" x2=\"{F(left + 142)}\" y2=\"13.5\" stroke=\"#0d9488\" stroke-width=\"2.2\" stroke-dasharray=\"5 3\" />");
        sb.Append($"<text x=\"{F(left + 147)}\" y=\"17\">Planned Forecast ({F1(snapshot.EffectivePointsPerDay)} pts/d)</text>");
        if (snapshot.MeasuredPointsPerDay is > 0 && snapshot.VelocitySource != "Measured")
        {
            sb.Append($"<line x1=\"{F(left + 345)}\" y1=\"13.5\" x2=\"{F(left + 362)}\" y2=\"13.5\" stroke=\"#d97706\" stroke-width=\"1.8\" stroke-dasharray=\"2 3\" />");
            sb.Append($"<text x=\"{F(left + 367)}\" y=\"17\">Measured Pace ({F1(snapshot.MeasuredPointsPerDay.Value)} pts/d)</text>");
        }
        sb.Append("</g>");

        // Y-axis gridlines (0%, 25%, 50%, 75%, 100%)
        for (var i = 0; i <= 4; i++)
        {
            var ratio = i / 4.0;
            var val = Math.Round(maxY * ratio);
            var y = MapY(val);
            sb.Append(CultureInfo.InvariantCulture,
                $"<line x1=\"{F(left)}\" y1=\"{F(y)}\" x2=\"{F(left + plotW)}\" y2=\"{F(y)}\" stroke=\"#f1f5f9\" stroke-width=\"1\" />");
            sb.Append(CultureInfo.InvariantCulture,
                $"<text x=\"{F(left - 8)}\" y=\"{F(y + 3.5)}\" text-anchor=\"end\" font-family=\"Segoe UI, sans-serif\" font-size=\"10\" fill=\"#64748b\">{val:0}</text>");
        }

        // X-axis tick labels (start, Today, midpoint, end)
        var xTicks = new SortedSet<DateOnly> { minDate, snapshot.AsOfDate, maxDate };
        if (maxDate.DayNumber - minDate.DayNumber >= 14)
        {
            var mid = snapshot.AsOfDate.AddDays((maxDate.DayNumber - snapshot.AsOfDate.DayNumber) / 2);
            if (mid > minDate && mid < maxDate)
                xTicks.Add(mid);
        }

        var lastLabelX = -100.0;
        foreach (var tick in xTicks)
        {
            var tx = MapX(tick);
            sb.Append(CultureInfo.InvariantCulture,
                $"<line x1=\"{F(tx)}\" y1=\"{F(top + plotH)}\" x2=\"{F(tx)}\" y2=\"{F(top + plotH + 4)}\" stroke=\"#cbd5e1\" stroke-width=\"1\" />");
            if (tx - lastLabelX >= 48)
            {
                var label = tick == snapshot.AsOfDate ? $"Today ({tick:MMM d})" : tick.ToString("MMM d", CultureInfo.InvariantCulture);
                var color = tick == snapshot.AsOfDate ? "#1e293b" : "#64748b";
                var weight = tick == snapshot.AsOfDate ? "600" : "400";
                sb.Append(CultureInfo.InvariantCulture,
                    $"<text x=\"{F(tx)}\" y=\"{F(top + plotH + 17)}\" text-anchor=\"middle\" font-family=\"Segoe UI, sans-serif\" font-size=\"10\" font-weight=\"{weight}\" fill=\"{color}\">{Esc(label)}</text>");
                lastLabelX = tx;
            }
        }

        // Historical area & line
        if (snapshot.BurndownHistory.Count > 0)
        {
            var areaPoints = new StringBuilder();
            var linePoints = new StringBuilder();
            var baselineY = MapY(0);
            areaPoints.Append(CultureInfo.InvariantCulture, $"{F(MapX(snapshot.BurndownHistory[0].Date))},{F(baselineY)} ");
            foreach (var p in snapshot.BurndownHistory)
            {
                var px = F(MapX(p.Date));
                var py = F(MapY(p.RemainingPoints));
                areaPoints.Append(px).Append(',').Append(py).Append(' ');
                linePoints.Append(px).Append(',').Append(py).Append(' ');
            }
            areaPoints.Append(CultureInfo.InvariantCulture, $"{F(MapX(snapshot.BurndownHistory[^1].Date))},{F(baselineY)}");

            sb.Append($"<polygon points=\"{areaPoints}\" fill=\"#2563eb\" fill-opacity=\"0.08\" />");
            sb.Append($"<polyline points=\"{linePoints.ToString().TrimEnd()}\" fill=\"none\" stroke=\"#2563eb\" stroke-width=\"2.4\" stroke-linejoin=\"round\" stroke-linecap=\"round\" />");
        }

        // Measured-pace dotted comparison line (when planning velocity differs)
        if (snapshot.MeasuredPointsPerDay is > 0 && snapshot.VelocitySource != "Measured" && snapshot.ForecastCurve.Count > 1)
        {
            var measuredPts = new StringBuilder();
            foreach (var fp in snapshot.ForecastCurve)
            {
                if (fp.MeasuredRemaining is double mr)
                {
                    measuredPts.Append(CultureInfo.InvariantCulture, $"{F(MapX(fp.Date))},{F(MapY(mr))} ");
                }
            }
            if (measuredPts.Length > 0)
            {
                sb.Append($"<polyline points=\"{measuredPts.ToString().TrimEnd()}\" fill=\"none\" stroke=\"#d97706\" stroke-width=\"1.8\" stroke-dasharray=\"2 3\" stroke-linecap=\"round\" />");
            }
        }

        // Planned forecast dashed line
        if (snapshot.ForecastCurve.Count > 1)
        {
            var forecastPts = new StringBuilder();
            foreach (var fp in snapshot.ForecastCurve)
            {
                forecastPts.Append(CultureInfo.InvariantCulture, $"{F(MapX(fp.Date))},{F(MapY(fp.PlannedRemaining))} ");
            }
            sb.Append($"<polyline points=\"{forecastPts.ToString().TrimEnd()}\" fill=\"none\" stroke=\"#0d9488\" stroke-width=\"2.4\" stroke-dasharray=\"6 3\" stroke-linejoin=\"round\" stroke-linecap=\"round\" />");
        }

        // Today vertical marker + dot
        var todayX = MapX(snapshot.AsOfDate);
        var todayY = MapY(snapshot.RemainingPoints);
        sb.Append(CultureInfo.InvariantCulture,
            $"<line x1=\"{F(todayX)}\" y1=\"{F(top)}\" x2=\"{F(todayX)}\" y2=\"{F(top + plotH)}\" stroke=\"#94a3b8\" stroke-width=\"1.2\" stroke-dasharray=\"3 3\" />");
        sb.Append(CultureInfo.InvariantCulture,
            $"<circle cx=\"{F(todayX)}\" cy=\"{F(todayY)}\" r=\"4.2\" fill=\"#2563eb\" stroke=\"#ffffff\" stroke-width=\"1.5\"><title>Today: {snapshot.RemainingPoints} pts remaining ({snapshot.CompletedPoints} completed)</title></circle>");

        // Projected finish marker dot
        if (snapshot.ProjectedCompletionDate is DateOnly projDate && snapshot.RemainingPoints > 0)
        {
            var endX = MapX(projDate);
            var endY = MapY(0);
            sb.Append(CultureInfo.InvariantCulture,
                $"<circle cx=\"{F(endX)}\" cy=\"{F(endY)}\" r=\"4.2\" fill=\"#0d9488\" stroke=\"#ffffff\" stroke-width=\"1.5\"><title>Projected Finish: {projDate:MMM d, yyyy} ({snapshot.EstimatedWorkdaysRemaining} workdays @ {F1(snapshot.EffectivePointsPerDay)} pts/day)</title></circle>");
        }

        sb.Append("</svg>");
        return sb.ToString();
    }

    public static string RenderDailyVelocityChartSvg(
        ProjectVelocitySnapshot snapshot,
        int width = 460,
        int height = 270)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        var left = 42.0;
        var right = 18.0;
        var top = 36.0;
        var bottom = 44.0;
        var plotW = Math.Max(100.0, width - left - right);
        var plotH = Math.Max(80.0, height - top - bottom);

        var recent = snapshot.BurndownHistory
            .TakeLast(14)
            .ToList();
        if (recent.Count == 0)
        {
            recent = [new VelocityDatePoint(snapshot.AsOfDate, 0, 0, snapshot.RemainingPoints)];
        }

        var maxBar = recent.Select(r => (double)r.CompletedOnDay).DefaultIfEmpty(0).Max();
        var maxRef = Math.Max(snapshot.EffectivePointsPerDay, snapshot.MeasuredPointsPerDay ?? 0);
        var maxY = Math.Max(6.0, Math.Ceiling(Math.Max(maxBar, maxRef) * 1.2));

        double MapY(double v) => top + plotH - (Math.Clamp(v, 0, maxY) / maxY) * plotH;

        var sb = new StringBuilder(3072);
        sb.Append(CultureInfo.InvariantCulture,
            $"<svg xmlns=\"http://www.w3.org/2000/svg\" viewBox=\"0 0 {width} {height}\" role=\"img\" aria-label=\"Daily completed story points vs developer velocity chart\" style=\"width:100%;height:auto;max-width:100%;display:block;\">");
        sb.Append(CultureInfo.InvariantCulture,
            $"<rect x=\"0\" y=\"0\" width=\"{width}\" height=\"{height}\" rx=\"8\" fill=\"#ffffff\" stroke=\"#e2e8f0\" />");

        // Header legend
        sb.Append("<g font-family=\"Segoe UI, sans-serif\" font-size=\"10.5\" fill=\"#334155\">");
        sb.Append($"<rect x=\"{F(left)}\" y=\"10\" width=\"10\" height=\"8\" rx=\"2\" fill=\"#3b82f6\" />");
        sb.Append($"<text x=\"{F(left + 14)}\" y=\"17\">Daily Completed</text>");
        sb.Append($"<line x1=\"{F(left + 108)}\" y1=\"14\" x2=\"{F(left + 124)}\" y2=\"14\" stroke=\"#0d9488\" stroke-width=\"2\" />");
        sb.Append($"<text x=\"{F(left + 128)}\" y=\"17\">Target ({F1(snapshot.EffectivePointsPerDay)}/d)</text>");
        if (snapshot.MeasuredPointsPerDay is > 0)
        {
            sb.Append($"<line x1=\"{F(left + 232)}\" y1=\"14\" x2=\"{F(left + 248)}\" y2=\"14\" stroke=\"#d97706\" stroke-width=\"2\" stroke-dasharray=\"4 2\" />");
            sb.Append($"<text x=\"{F(left + 252)}\" y=\"17\">Measured ({F1(snapshot.MeasuredPointsPerDay.Value)}/d)</text>");
        }
        sb.Append("</g>");

        for (var i = 0; i <= 3; i++)
        {
            var val = Math.Round(maxY * (i / 3.0));
            var y = MapY(val);
            sb.Append(CultureInfo.InvariantCulture,
                $"<line x1=\"{F(left)}\" y1=\"{F(y)}\" x2=\"{F(left + plotW)}\" y2=\"{F(y)}\" stroke=\"#f1f5f9\" stroke-width=\"1\" />");
            sb.Append(CultureInfo.InvariantCulture,
                $"<text x=\"{F(left - 6)}\" y=\"{F(y + 3.5)}\" text-anchor=\"end\" font-family=\"Segoe UI, sans-serif\" font-size=\"10\" fill=\"#64748b\">{val:0}</text>");
        }

        var slotW = plotW / Math.Max(1, recent.Count);
        var barW = Math.Clamp(slotW * 0.62, 6.0, 26.0);
        var baseY = MapY(0);

        for (var i = 0; i < recent.Count; i++)
        {
            var item = recent[i];
            var cx = left + slotW * (i + 0.5);
            var bx = cx - barW / 2.0;
            var topY = MapY(item.CompletedOnDay);
            var h = Math.Max(item.CompletedOnDay > 0 ? 3.0 : 0.0, baseY - topY);
            var fill = item.CompletedOnDay >= snapshot.EffectivePointsPerDay ? "#16a34a" : "#3b82f6";

            if (h > 0)
            {
                sb.Append(CultureInfo.InvariantCulture,
                    $"<rect x=\"{F(bx)}\" y=\"{F(baseY - h)}\" width=\"{F(barW)}\" height=\"{F(h)}\" rx=\"2.5\" fill=\"{fill}\"><title>{item.Date:MMM d, yyyy}: {item.CompletedOnDay} pts completed</title></rect>");
                sb.Append(CultureInfo.InvariantCulture,
                    $"<text x=\"{F(cx)}\" y=\"{F(baseY - h - 4)}\" text-anchor=\"middle\" font-family=\"Segoe UI, sans-serif\" font-size=\"9.5\" font-weight=\"600\" fill=\"#1e293b\">{item.CompletedOnDay}</text>");
            }

            var showTick = recent.Count <= 7 || i == 0 || i == recent.Count - 1 || i % 3 == 0;
            if (showTick)
            {
                sb.Append(CultureInfo.InvariantCulture,
                    $"<text x=\"{F(cx)}\" y=\"{F(top + plotH + 17)}\" text-anchor=\"middle\" font-family=\"Segoe UI, sans-serif\" font-size=\"9.5\" fill=\"#64748b\">{item.Date:M/d}</text>");
            }
        }

        // Measured avg dashed line
        if (snapshot.MeasuredPointsPerDay is > 0)
        {
            var my = MapY(snapshot.MeasuredPointsPerDay.Value);
            sb.Append(CultureInfo.InvariantCulture,
                $"<line x1=\"{F(left)}\" y1=\"{F(my)}\" x2=\"{F(left + plotW)}\" y2=\"{F(my)}\" stroke=\"#d97706\" stroke-width=\"1.8\" stroke-dasharray=\"5 3\" />");
        }

        // Target velocity solid line
        var ty = MapY(snapshot.EffectivePointsPerDay);
        sb.Append(CultureInfo.InvariantCulture,
            $"<line x1=\"{F(left)}\" y1=\"{F(ty)}\" x2=\"{F(left + plotW)}\" y2=\"{F(ty)}\" stroke=\"#0d9488\" stroke-width=\"2\" />");

        sb.Append("</svg>");
        return sb.ToString();
    }

    private static string F(double val) => val.ToString("0.0", CultureInfo.InvariantCulture);
    private static string F1(double val) => val.ToString("0.#", CultureInfo.InvariantCulture);
    private static string Esc(string text) => WebUtility.HtmlEncode(text);
}
