using KanbanFlow.Models;

namespace KanbanFlow.Services;

/// <summary>Effective Story Points breakdown for a single task or subtask.</summary>
public sealed record TaskPointsSummary(
    int TaskId,
    int EffectivePoints,
    int EarnedPoints,
    int RemainingPoints,
    int? OwnStoryPoints,
    bool IsRolledUpFromChildren,
    bool UsesDefaultBaseline);

/// <summary>Historical daily completed Story Points and cumulative remaining burndown point.</summary>
public sealed record VelocityDatePoint(
    DateOnly Date,
    int CompletedOnDay,
    int CumulativeCompleted,
    int RemainingPoints);

/// <summary>Future projected remaining Story Points point for planned and measured curves.</summary>
public sealed record ForecastDatePoint(
    DateOnly Date,
    double PlannedRemaining,
    double? MeasuredRemaining);

/// <summary>Row inside a Phase timeline representing one task or subtask with its Story Points contribution.</summary>
public sealed record PhaseTaskSizingRow(
    int TaskId,
    int? ParentTaskId,
    int Depth,
    string Name,
    WorkStatus Status,
    TaskPriority Priority,
    int? OwnStoryPoints,
    int EffectivePoints,
    int EarnedPoints,
    bool IsRolledUpFromChildren,
    bool UsesDefaultBaseline,
    int? CompletionRank,
    DateTime? CompletedAt);

/// <summary>Per-phase Story Point rollup, workday duration estimate, and projected date window.</summary>
public sealed record PhaseTimelineForecast(
    int FeatureId,
    string FeatureName,
    string PhaseColor,
    int TotalPoints,
    int CompletedPoints,
    int RemainingPoints,
    double PercentPointsComplete,
    int TaskCount,
    int SubtaskCount,
    double EstimatedWorkdays,
    DateOnly? ProjectedStartDate,
    DateOnly? ProjectedEndDate,
    IReadOnlyList<PhaseTaskSizingRow> Tasks);

/// <summary>
/// Full dynamic Story Points, measured &amp; target developer velocity, burndown history, forecast curve,
/// and per-phase delivery timeline calculated directly from project tasks and completion timestamps.
/// </summary>
public sealed record ProjectVelocitySnapshot(
    int ProjectId,
    string ProjectName,
    DateOnly AsOfDate,
    int TotalPoints,
    int CompletedPoints,
    int RemainingPoints,
    double PercentPointsComplete,
    int TotalLeafItems,
    int CompletedLeafItems,
    int DefaultBaselineLeafCount,
    double? MeasuredPointsPerDay,
    double? Trailing7DayPointsPerDay,
    double? ActiveDayAvgPointsPerDay,
    int ActiveWorkdaysElapsed,
    int ActiveCompletionDays,
    double? TargetVelocityPointsPerDay,
    double EffectivePointsPerDay,
    string VelocitySource,
    bool IncludeWeekendsInForecast,
    int EstimatedWorkdaysRemaining,
    DateOnly? ProjectedCompletionDate,
    int? MeasuredWorkdaysRemaining,
    DateOnly? MeasuredProjectedCompletionDate,
    IReadOnlyList<VelocityDatePoint> BurndownHistory,
    IReadOnlyList<ForecastDatePoint> ForecastCurve,
    IReadOnlyList<PhaseTimelineForecast> PhaseTimelines,
    IReadOnlyDictionary<int, TaskPointsSummary> ByTaskId);

/// <summary>
/// Pure, DB-free cycle-safe engine computing dynamic Story Points (minimum 3 per task/subtask),
/// parent-to-child rollups without double-counting, measured developer velocity, forecast curves,
/// and phase delivery timelines.
/// </summary>
public static class ProjectVelocityCalculator
{
    public const int MinStoryPoints = 3;
    public const int MaxStoryPoints = 1000;
    public const double DefaultBaselineVelocityPerDay = 6.0;
    public static readonly int[] FibonacciScale = [3, 5, 8, 13, 21];

    public static ProjectVelocitySnapshot Calculate(
        Project project,
        IReadOnlyCollection<Feature>? features,
        IReadOnlyCollection<TaskItem>? tasks,
        DateOnly? asOfDate = null,
        double? overrideVelocityPointsPerDay = null,
        bool? overrideIncludeWeekends = null)
    {
        ArgumentNullException.ThrowIfNull(project);

        var today = asOfDate ?? DateOnly.FromDateTime(DateTime.Now);
        var includeWeekends = overrideIncludeWeekends ?? project.IncludeWeekendsInForecast;
        var featureList = (features ?? project.Features)
            .OrderBy(f => f.SortOrder)
            .ThenBy(f => f.Id)
            .ToList();
        var taskList = (tasks ?? featureList.SelectMany(f => f.Tasks))
            .Where(t => t is not null)
            .ToList();

        var completionRanks = TaskCompletionOrdering.ComputeRanks(taskList);
        var phaseColors = TaskVisuals.BuildFeaturePhaseColors(featureList);

        var byId = new Dictionary<int, TaskItem>(taskList.Count);
        foreach (var t in taskList)
        {
            byId.TryAdd(t.Id, t);
        }

        var childrenByParent = new Dictionary<int, List<TaskItem>>();
        foreach (var t in byId.Values)
        {
            if (t.ParentTaskId is int pid && pid != t.Id && byId.ContainsKey(pid))
            {
                if (!childrenByParent.TryGetValue(pid, out var list))
                {
                    list = [];
                    childrenByParent[pid] = list;
                }
                list.Add(t);
            }
        }

        foreach (var list in childrenByParent.Values)
        {
            list.Sort((a, b) => TaskOrdering.Compare(a.SortOrder, a.Id, b));
        }

        var byTaskId = new Dictionary<int, TaskPointsSummary>(byId.Count);
        var dailyCompleted = new Dictionary<DateOnly, int>();
        var subtreeActive = new HashSet<int>();
        var explicitCheckActive = new HashSet<int>();
        var hasExplicitDescendantMemo = new Dictionary<int, bool>(byId.Count);
        var summaryMemo = new Dictionary<int, TaskPointsSummary>(byId.Count);
        var leafUnits = 0;
        var completedLeafUnits = 0;
        var defaultBaselineLeafCount = 0;

        bool HasAnyExplicitDescendant(int id)
        {
            if (hasExplicitDescendantMemo.TryGetValue(id, out var cached))
                return cached;
            if (!childrenByParent.TryGetValue(id, out var kids) || kids.Count == 0)
            {
                hasExplicitDescendantMemo[id] = false;
                return false;
            }
            if (!explicitCheckActive.Add(id))
                return false;

            var found = false;
            foreach (var kid in kids)
            {
                if (kid.StoryPoints.HasValue || HasAnyExplicitDescendant(kid.Id))
                {
                    found = true;
                    break;
                }
            }

            explicitCheckActive.Remove(id);
            hasExplicitDescendantMemo[id] = found;
            return found;
        }

        void CreditDate(DateTime? completedAt, DateTime updatedAt, int pts)
        {
            if (pts <= 0) return;
            var localDate = DateOnly.FromDateTime((completedAt ?? updatedAt).ToLocalTime());
            if (localDate > today) localDate = today;
            dailyCompleted[localDate] = dailyCompleted.TryGetValue(localDate, out var cur) ? cur + pts : pts;
        }

        TaskPointsSummary ComputeNodeSummary(TaskItem task, bool attributeWorkToLeaf, bool collectDaily)
        {
            if (summaryMemo.TryGetValue(task.Id, out var existing))
                return existing;

            if (!subtreeActive.Add(task.Id))
            {
                var cycleFallback = new TaskPointsSummary(
                    task.Id,
                    Math.Max(MinStoryPoints, task.StoryPoints ?? MinStoryPoints),
                    task.Status == WorkStatus.Done ? Math.Max(MinStoryPoints, task.StoryPoints ?? MinStoryPoints) : 0,
                    task.Status == WorkStatus.Done ? 0 : Math.Max(MinStoryPoints, task.StoryPoints ?? MinStoryPoints),
                    task.StoryPoints,
                    IsRolledUpFromChildren: false,
                    UsesDefaultBaseline: !task.StoryPoints.HasValue);
                return cycleFallback;
            }

            childrenByParent.TryGetValue(task.Id, out var kids);
            var hasKids = kids is { Count: > 0 };

            TaskPointsSummary summary;
            if (!hasKids)
            {
                var eff = Math.Max(MinStoryPoints, task.StoryPoints ?? MinStoryPoints);
                var earned = task.Status == WorkStatus.Done ? eff : 0;
                var usesBaseline = !task.StoryPoints.HasValue;
                if (attributeWorkToLeaf)
                {
                    leafUnits++;
                    if (task.Status == WorkStatus.Done)
                        completedLeafUnits++;
                    if (usesBaseline)
                        defaultBaselineLeafCount++;
                    if (collectDaily && earned > 0)
                        CreditDate(task.CompletedAt, task.UpdatedAt, earned);
                }

                summary = new TaskPointsSummary(
                    task.Id,
                    eff,
                    earned,
                    eff - earned,
                    task.StoryPoints,
                    IsRolledUpFromChildren: false,
                    UsesDefaultBaseline: usesBaseline);
            }
            else if (HasAnyExplicitDescendant(task.Id) || !task.StoryPoints.HasValue)
            {
                var effSum = 0;
                var earnedSum = 0;
                var anyChildBaseline = false;
                foreach (var kid in kids!)
                {
                    var kidSummary = ComputeNodeSummary(kid, attributeWorkToLeaf, collectDaily);
                    effSum += kidSummary.EffectivePoints;
                    earnedSum += kidSummary.EarnedPoints;
                    if (kidSummary.UsesDefaultBaseline)
                        anyChildBaseline = true;
                }

                summary = new TaskPointsSummary(
                    task.Id,
                    effSum,
                    earnedSum,
                    Math.Max(0, effSum - earnedSum),
                    task.StoryPoints,
                    IsRolledUpFromChildren: true,
                    UsesDefaultBaseline: anyChildBaseline);
            }
            else
            {
                // Parent owns an explicit Story Points override and NO descendant has explicit points.
                var eff = Math.Max(MinStoryPoints, task.StoryPoints!.Value);
                var doneKids = 0;
                var totalKids = kids!.Count;
                foreach (var kid in kids)
                {
                    // Populate child TaskPointsSummary without double-attributing leaf totals/daily points.
                    ComputeNodeSummary(kid, attributeWorkToLeaf: false, collectDaily: false);
                    if (kid.Status == WorkStatus.Done)
                        doneKids++;
                }

                int earned;
                if (task.Status == WorkStatus.Done)
                {
                    earned = eff;
                    if (attributeWorkToLeaf && collectDaily)
                        CreditDate(task.CompletedAt, task.UpdatedAt, earned);
                }
                else if (doneKids > 0 && totalKids > 0)
                {
                    earned = (int)Math.Round(eff * ((double)doneKids / totalKids), MidpointRounding.AwayFromZero);
                    earned = Math.Clamp(earned, 0, eff);
                    if (attributeWorkToLeaf && collectDaily && earned > 0)
                    {
                        var doneChildren = kids.Where(k => k.Status == WorkStatus.Done).ToList();
                        var baseShare = earned / doneChildren.Count;
                        var rem = earned % doneChildren.Count;
                        for (var i = 0; i < doneChildren.Count; i++)
                        {
                            var dk = doneChildren[i];
                            var credit = baseShare + (i < rem ? 1 : 0);
                            CreditDate(dk.CompletedAt, dk.UpdatedAt, credit);
                        }
                    }
                }
                else
                {
                    earned = 0;
                }

                if (attributeWorkToLeaf)
                {
                    leafUnits++;
                    if (task.Status == WorkStatus.Done)
                        completedLeafUnits++;
                }

                summary = new TaskPointsSummary(
                    task.Id,
                    eff,
                    earned,
                    Math.Max(0, eff - earned),
                    task.StoryPoints,
                    IsRolledUpFromChildren: false,
                    UsesDefaultBaseline: false);
            }

            subtreeActive.Remove(task.Id);
            summaryMemo[task.Id] = summary;
            byTaskId[task.Id] = summary;
            return summary;
        }

        var topLevelTasks = byId.Values
            .Where(t => t.ParentTaskId is null || t.ParentTaskId == t.Id || !byId.ContainsKey(t.ParentTaskId.Value))
            .OrderBy(t => t.SortOrder)
            .ThenBy(t => t.Id)
            .ToList();

        var totalPoints = 0;
        var completedPoints = 0;

        foreach (var root in topLevelTasks)
        {
            var s = ComputeNodeSummary(root, attributeWorkToLeaf: true, collectDaily: true);
            totalPoints += s.EffectivePoints;
            completedPoints += s.EarnedPoints;
        }

        // Guard disconnected cycles if any existed outside topLevelTasks
        if (byTaskId.Count < byId.Count)
        {
            foreach (var orphan in byId.Values.OrderBy(t => t.Id))
            {
                if (!byTaskId.ContainsKey(orphan.Id))
                {
                    var s = ComputeNodeSummary(orphan, attributeWorkToLeaf: true, collectDaily: true);
                    totalPoints += s.EffectivePoints;
                    completedPoints += s.EarnedPoints;
                }
            }
        }

        var remainingPoints = Math.Max(0, totalPoints - completedPoints);
        var percentPointsComplete = totalPoints > 0
            ? Math.Round(100.0 * completedPoints / totalPoints, 1, MidpointRounding.ToEven)
            : 0.0;

        double? measuredPtsPerDay = null;
        double? trailing7DayPtsPerDay = null;
        double? activeDayAvgPtsPerDay = null;
        var activeWorkdaysElapsed = 0;
        var activeCompletionDays = dailyCompleted.Count(kv => kv.Value > 0);

        if (completedPoints > 0 && dailyCompleted.Count > 0)
        {
            var firstDone = dailyCompleted.Keys.Min();
            activeWorkdaysElapsed = Math.Max(1, CountWorkdaysInclusive(firstDone, today, includeWeekends));
            measuredPtsPerDay = Math.Round(Math.Max(0.1, (double)completedPoints / activeWorkdaysElapsed), 2, MidpointRounding.AwayFromZero);
            activeDayAvgPtsPerDay = Math.Round((double)completedPoints / Math.Max(1, activeCompletionDays), 2, MidpointRounding.AwayFromZero);

            var windowStart = today.AddDays(-6);
            var windowWorkdays = Math.Max(1, CountWorkdaysInclusive(windowStart, today, includeWeekends));
            var windowPts = dailyCompleted.Where(kv => kv.Key >= windowStart && kv.Key <= today).Sum(kv => kv.Value);
            trailing7DayPtsPerDay = Math.Round((double)windowPts / windowWorkdays, 2, MidpointRounding.AwayFromZero);
        }

        var effectiveTargetOverride = overrideVelocityPointsPerDay is > 0
            ? Math.Round(overrideVelocityPointsPerDay.Value, 2)
            : project.TargetVelocityPointsPerDay is > 0
                ? Math.Round(project.TargetVelocityPointsPerDay.Value, 2)
                : (double?)null;

        double effectiveVelocity;
        string velocitySource;
        if (effectiveTargetOverride is > 0)
        {
            effectiveVelocity = effectiveTargetOverride.Value;
            velocitySource = "Planned";
        }
        else if (measuredPtsPerDay is > 0)
        {
            effectiveVelocity = measuredPtsPerDay.Value;
            velocitySource = "Measured";
        }
        else
        {
            effectiveVelocity = DefaultBaselineVelocityPerDay;
            velocitySource = "Baseline";
        }

        var estimatedWorkdaysRemaining = remainingPoints <= 0
            ? 0
            : (int)Math.Ceiling(remainingPoints / effectiveVelocity);
        DateOnly? projectedCompletionDate = totalPoints == 0
            ? null
            : remainingPoints <= 0
                ? today
                : AddForecastDays(today, estimatedWorkdaysRemaining, includeWeekends);

        int? measuredWorkdaysRemaining = null;
        DateOnly? measuredProjectedDate = null;
        if (measuredPtsPerDay is > 0)
        {
            measuredWorkdaysRemaining = remainingPoints <= 0
                ? 0
                : (int)Math.Ceiling(remainingPoints / measuredPtsPerDay.Value);
            measuredProjectedDate = remainingPoints <= 0
                ? today
                : AddForecastDays(today, measuredWorkdaysRemaining.Value, includeWeekends);
        }

        // Burndown history series
        var burndownHistory = new List<VelocityDatePoint>();
        if (totalPoints > 0)
        {
            var startDate = dailyCompleted.Count > 0 ? dailyCompleted.Keys.Min() : today;
            if (startDate > today) startDate = today;

            // Keep span bounded cleanly on very old projects while keeping recent/all completion days exact
            var spanDays = today.DayNumber - startDate.DayNumber;
            if (spanDays > 90 && dailyCompleted.Count > 0)
            {
                // Preserve exact points on all days with completions plus bounded tail
                var priorPts = dailyCompleted.Where(kv => kv.Key < today.AddDays(-89)).Sum(kv => kv.Value);
                var runningCompleted = priorPts;
                burndownHistory.Add(new VelocityDatePoint(today.AddDays(-90), priorPts, runningCompleted, Math.Max(0, totalPoints - runningCompleted)));
                for (var d = today.AddDays(-89); d <= today; d = d.AddDays(1))
                {
                    var onDay = dailyCompleted.TryGetValue(d, out var pts) ? pts : 0;
                    runningCompleted += onDay;
                    burndownHistory.Add(new VelocityDatePoint(d, onDay, runningCompleted, Math.Max(0, totalPoints - runningCompleted)));
                }
            }
            else
            {
                var runningCompleted = 0;
                for (var d = startDate; d <= today; d = d.AddDays(1))
                {
                    var onDay = dailyCompleted.TryGetValue(d, out var pts) ? pts : 0;
                    runningCompleted += onDay;
                    burndownHistory.Add(new VelocityDatePoint(d, onDay, runningCompleted, Math.Max(0, totalPoints - runningCompleted)));
                }
            }
        }

        // Future forecast curve (sampled up to <= 45 points)
        var forecastCurve = new List<ForecastDatePoint>();
        if (remainingPoints > 0)
        {
            var maxHorizonWorkdays = Math.Max(estimatedWorkdaysRemaining, measuredWorkdaysRemaining ?? 0);
            var step = Math.Max(1, (int)Math.Ceiling(maxHorizonWorkdays / 40.0));
            forecastCurve.Add(new ForecastDatePoint(today, remainingPoints, measuredPtsPerDay is > 0 ? remainingPoints : null));

            for (var wd = step; wd < maxHorizonWorkdays; wd += step)
            {
                var d = AddForecastDays(today, wd, includeWeekends);
                var plannedRem = Math.Round(Math.Max(0, remainingPoints - effectiveVelocity * wd), 1);
                double? measuredRem = measuredPtsPerDay is > 0
                    ? Math.Round(Math.Max(0, remainingPoints - measuredPtsPerDay.Value * wd), 1)
                    : null;
                forecastCurve.Add(new ForecastDatePoint(d, plannedRem, measuredRem));
            }

            if (maxHorizonWorkdays > 0)
            {
                var finalDate = AddForecastDays(today, maxHorizonWorkdays, includeWeekends);
                var finalPlanned = Math.Round(Math.Max(0, remainingPoints - effectiveVelocity * maxHorizonWorkdays), 1);
                double? finalMeasured = measuredPtsPerDay is > 0
                    ? Math.Round(Math.Max(0, remainingPoints - measuredPtsPerDay.Value * maxHorizonWorkdays), 1)
                    : null;
                forecastCurve.Add(new ForecastDatePoint(finalDate, finalPlanned, finalMeasured));
            }
        }
        else if (totalPoints > 0)
        {
            forecastCurve.Add(new ForecastDatePoint(today, 0, measuredPtsPerDay is > 0 ? 0 : null));
        }

        // Phase timelines (top-level features grouped with any child feature tasks)
        var topFeatures = featureList.Where(f => f.ParentFeatureId is null).ToList();
        if (topFeatures.Count == 0)
            topFeatures = featureList;

        var childFeatureIdsMap = BuildFeatureSubtreeIds(featureList);
        var tasksByFeature = taskList.GroupBy(t => t.FeatureId).ToDictionary(g => g.Key, g => g.ToList());

        var orderedPhases = topFeatures
            .Select(f =>
            {
                var scopeFeatureIds = childFeatureIdsMap.TryGetValue(f.Id, out var set) ? set : [f.Id];
                var phaseTasks = scopeFeatureIds
                    .Where(tasksByFeature.ContainsKey)
                    .SelectMany(fid => tasksByFeature[fid])
                    .ToList();
                var earliestRank = phaseTasks
                    .Where(t => t.ParentTaskId is null && completionRanks.ContainsKey(t.Id))
                    .Select(t => completionRanks[t.Id])
                    .DefaultIfEmpty(int.MaxValue)
                    .Min();
                return (Feature: f, Tasks: phaseTasks, EarliestRank: earliestRank);
            })
            .OrderBy(x => x.EarliestRank)
            .ThenBy(x => x.Feature.SortOrder)
            .ThenBy(x => x.Feature.Id)
            .ToList();

        var phaseTimelines = new List<PhaseTimelineForecast>(orderedPhases.Count);
        var cursorWorkday = 0.0;

        foreach (var item in orderedPhases)
        {
            var f = item.Feature;
            var phaseSet = item.Tasks.Select(t => t.Id).ToHashSet();
            var phaseRoots = item.Tasks
                .Where(t => t.ParentTaskId is null || t.ParentTaskId == t.Id || !phaseSet.Contains(t.ParentTaskId.Value))
                .ToList();
            phaseRoots = TaskCompletionOrdering.OrderTasks(phaseRoots, completionRanks).ToList();

            var phaseRows = new List<PhaseTaskSizingRow>(item.Tasks.Count);
            var rowVisited = new HashSet<int>();
            var pTotal = 0;
            var pDone = 0;
            var pTopCount = 0;
            var pSubCount = 0;

            void AppendPhaseRow(TaskItem task, int depth)
            {
                if (!rowVisited.Add(task.Id)) return;
                if (depth == 0) pTopCount++; else pSubCount++;

                var summary = byTaskId.TryGetValue(task.Id, out var found)
                    ? found
                    : new TaskPointsSummary(task.Id, Math.Max(MinStoryPoints, task.StoryPoints ?? MinStoryPoints),
                        task.Status == WorkStatus.Done ? Math.Max(MinStoryPoints, task.StoryPoints ?? MinStoryPoints) : 0,
                        task.Status == WorkStatus.Done ? 0 : Math.Max(MinStoryPoints, task.StoryPoints ?? MinStoryPoints),
                        task.StoryPoints, false, !task.StoryPoints.HasValue);

                phaseRows.Add(new PhaseTaskSizingRow(
                    task.Id,
                    task.ParentTaskId,
                    depth,
                    task.Name,
                    task.Status,
                    task.Priority,
                    task.StoryPoints,
                    summary.EffectivePoints,
                    summary.EarnedPoints,
                    summary.IsRolledUpFromChildren,
                    summary.UsesDefaultBaseline,
                    completionRanks.TryGetValue(task.Id, out var rank) ? rank : null,
                    task.CompletedAt));

                if (childrenByParent.TryGetValue(task.Id, out var kids))
                {
                    foreach (var kid in kids.Where(k => phaseSet.Contains(k.Id)))
                    {
                        AppendPhaseRow(kid, depth + 1);
                    }
                }
            }

            foreach (var root in phaseRoots)
            {
                AppendPhaseRow(root, 0);
                if (byTaskId.TryGetValue(root.Id, out var rootSummary))
                {
                    pTotal += rootSummary.EffectivePoints;
                    pDone += rootSummary.EarnedPoints;
                }
            }

            // Orphans in phase if cyclic
            foreach (var orphan in item.Tasks.Where(t => !rowVisited.Contains(t.Id)).OrderBy(t => t.Id))
            {
                AppendPhaseRow(orphan, 0);
                if (byTaskId.TryGetValue(orphan.Id, out var s))
                {
                    pTotal += s.EffectivePoints;
                    pDone += s.EarnedPoints;
                }
            }

            var pRem = Math.Max(0, pTotal - pDone);
            var pPct = pTotal > 0 ? Math.Round(100.0 * pDone / pTotal, 1, MidpointRounding.ToEven) : 0.0;
            var estWorkdays = pRem <= 0 ? 0.0 : Math.Round(pRem / effectiveVelocity, 1);

            DateOnly? pStart = null;
            DateOnly? pEnd = null;
            if (pTotal > 0)
            {
                if (pRem <= 0)
                {
                    pStart = item.Tasks.Where(t => t.CompletedAt.HasValue).Select(t => DateOnly.FromDateTime(t.CompletedAt!.Value.ToLocalTime())).DefaultIfEmpty(today).Min();
                    pEnd = item.Tasks.Where(t => t.CompletedAt.HasValue).Select(t => DateOnly.FromDateTime(t.CompletedAt!.Value.ToLocalTime())).DefaultIfEmpty(today).Max();
                }
                else
                {
                    var startOffset = (int)Math.Floor(cursorWorkday);
                    cursorWorkday += pRem / effectiveVelocity;
                    var endOffset = Math.Max(startOffset + 1, (int)Math.Ceiling(cursorWorkday));
                    pStart = startOffset == 0 ? today : AddForecastDays(today, startOffset, includeWeekends);
                    pEnd = AddForecastDays(today, endOffset, includeWeekends);
                }
            }

            phaseTimelines.Add(new PhaseTimelineForecast(
                f.Id,
                f.Name,
                phaseColors.TryGetValue(f.Id, out var pColor) ? pColor : TaskVisuals.DefaultPhaseColor,
                pTotal,
                pDone,
                pRem,
                pPct,
                pTopCount,
                pSubCount,
                estWorkdays,
                pStart,
                pEnd,
                phaseRows));
        }

        return new ProjectVelocitySnapshot(
            project.Id,
            project.Name,
            today,
            totalPoints,
            completedPoints,
            remainingPoints,
            percentPointsComplete,
            leafUnits,
            completedLeafUnits,
            defaultBaselineLeafCount,
            measuredPtsPerDay,
            trailing7DayPtsPerDay,
            activeDayAvgPtsPerDay,
            activeWorkdaysElapsed,
            activeCompletionDays,
            effectiveTargetOverride,
            effectiveVelocity,
            velocitySource,
            includeWeekends,
            estimatedWorkdaysRemaining,
            projectedCompletionDate,
            measuredWorkdaysRemaining,
            measuredProjectedDate,
            burndownHistory,
            forecastCurve,
            phaseTimelines,
            byTaskId);
    }

    public static int CountWorkdaysInclusive(DateOnly start, DateOnly end, bool includeWeekends)
    {
        if (end < start) return 0;
        if (includeWeekends) return end.DayNumber - start.DayNumber + 1;

        var count = 0;
        for (var d = start; d <= end; d = d.AddDays(1))
        {
            if (d.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday))
                count++;
        }
        return count;
    }

    public static DateOnly AddForecastDays(DateOnly start, int workdays, bool includeWeekends)
    {
        if (workdays <= 0) return start;
        if (includeWeekends) return start.AddDays(workdays);

        var remaining = workdays;
        var current = start;
        while (remaining > 0)
        {
            current = current.AddDays(1);
            if (current.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday))
                remaining--;
        }
        return current;
    }

    private static Dictionary<int, HashSet<int>> BuildFeatureSubtreeIds(IReadOnlyList<Feature> features)
    {
        var childrenByParent = new Dictionary<int, List<int>>();
        foreach (var f in features)
        {
            if (f.ParentFeatureId is int pid && pid != f.Id)
            {
                if (!childrenByParent.TryGetValue(pid, out var list))
                {
                    list = [];
                    childrenByParent[pid] = list;
                }
                list.Add(f.Id);
            }
        }

        var result = new Dictionary<int, HashSet<int>>(features.Count);
        foreach (var f in features)
        {
            var set = new HashSet<int>();
            var stack = new Stack<int>();
            stack.Push(f.Id);
            while (stack.Count > 0)
            {
                var id = stack.Pop();
                if (!set.Add(id)) continue;
                if (childrenByParent.TryGetValue(id, out var kids))
                {
                    foreach (var k in kids) stack.Push(k);
                }
            }
            result[f.Id] = set;
        }
        return result;
    }
}
