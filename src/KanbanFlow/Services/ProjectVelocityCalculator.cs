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

/// <summary>Contiguous scheduled working span for rendering segmented Gantt bars around blocked days.</summary>
public sealed record DateRangeSegment(DateOnly StartDate, DateOnly EndDate);

/// <summary>Summary of a scheduled time-off block affecting project capacity.</summary>
public sealed record ProjectTimeOffSummary(
    int Id,
    string Title,
    DateOnly StartDate,
    DateOnly EndDate,
    double? HoursOff);

/// <summary>Scheduled Gantt bar entry for a task or subtask computed from Story Points, velocity, working hours, holidays &amp; time off.</summary>
public sealed record ScheduledTaskBar(
    int TaskId,
    int FeatureId,
    string FeatureName,
    string PhaseColor,
    int? ParentTaskId,
    int Depth,
    string Name,
    WorkStatus Status,
    TaskPriority Priority,
    int? CompletionRank,
    int EffectivePoints,
    int EarnedPoints,
    int RemainingPoints,
    double EstimatedHours,
    DateOnly ScheduledStartDate,
    DateOnly ScheduledEndDate,
    IReadOnlyList<DateRangeSegment> ActiveSegments,
    bool IsCompleted);

/// <summary>
/// Full dynamic Story Points, measured &amp; target developer velocity, burndown history, forecast curve,
/// per-phase delivery timeline, and calendar-aware Gantt schedule calculated directly from project data.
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
    IReadOnlyDictionary<int, TaskPointsSummary> ByTaskId,
    double WorkingHoursPerDay,
    string WorkdayStartTime,
    bool ExcludeUsHolidaysInForecast,
    double BasePointsPerDay,
    IReadOnlyList<UsHoliday> BlockedHolidaysInForecast,
    int TimeOffDaysInForecast,
    IReadOnlyList<ProjectTimeOffSummary> TimeOffEntries,
    IReadOnlyList<ScheduledTaskBar> ScheduledTasks);

/// <summary>
/// Pure, DB-free cycle-safe engine computing dynamic Story Points (minimum 3 per task/subtask),
/// parent-to-child rollups without double-counting, measured developer velocity, forecast curves,
/// US holiday / Time Off capacity blocks, working-hours scaling, and per-task Gantt schedules.
/// </summary>
public static class ProjectVelocityCalculator
{
    public const int MinStoryPoints = 3;
    public const int MaxStoryPoints = 1000;
    public const double StandardWorkingHoursPerDay = 8.0;
    public const double MinWorkingHoursPerDay = 1.0;
    public const double MaxWorkingHoursPerDay = 16.0;
    public const double DefaultBaselineVelocityPerDay = 6.0;
    public static readonly int[] FibonacciScale = [3, 5, 8, 13, 21];

    public static ProjectVelocitySnapshot Calculate(
        Project project,
        IReadOnlyCollection<Feature>? features,
        IReadOnlyCollection<TaskItem>? tasks,
        DateOnly? asOfDate = null,
        double? overrideVelocityPointsPerDay = null,
        bool? overrideIncludeWeekends = null,
        double? overrideWorkingHoursPerDay = null,
        bool? overrideExcludeUsHolidays = null,
        IReadOnlyCollection<ProjectTimeOff>? timeOffEntries = null)
    {
        ArgumentNullException.ThrowIfNull(project);

        var today = asOfDate ?? DateOnly.FromDateTime(DateTime.Now);
        var includeWeekends = overrideIncludeWeekends ?? project.IncludeWeekendsInForecast;
        var excludeUsHolidays = overrideExcludeUsHolidays ?? project.ExcludeUsHolidaysInForecast;
        var rawHours = overrideWorkingHoursPerDay ?? project.WorkingHoursPerDay;
        var workingHours = rawHours is > 0 && double.IsFinite(rawHours)
            ? Math.Round(Math.Clamp(rawHours, MinWorkingHoursPerDay, MaxWorkingHoursPerDay), 2)
            : StandardWorkingHoursPerDay;
        var workdayStartTime = NormalizeWorkdayStartTime(project.WorkdayStartTime);

        var effectiveTimeOff = (timeOffEntries ?? project.TimeOffEntries ?? [])
            .Where(e => e is not null && e.EndDate >= e.StartDate)
            .OrderBy(e => e.StartDate)
            .ThenBy(e => e.EndDate)
            .ThenBy(e => e.Id)
            .ToList();
        var timeOffSummaries = effectiveTimeOff
            .Select(e => new ProjectTimeOffSummary(e.Id, e.Title, e.StartDate, e.EndDate, e.HoursOff))
            .ToList();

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
            activeWorkdaysElapsed = Math.Max(1, CountWorkdaysInclusive(firstDone, today, includeWeekends, excludeUsHolidays));
            measuredPtsPerDay = Math.Round(Math.Max(0.1, (double)completedPoints / activeWorkdaysElapsed), 2, MidpointRounding.AwayFromZero);
            activeDayAvgPtsPerDay = Math.Round((double)completedPoints / Math.Max(1, activeCompletionDays), 2, MidpointRounding.AwayFromZero);

            var windowStart = today.AddDays(-6);
            var windowWorkdays = Math.Max(1, CountWorkdaysInclusive(windowStart, today, includeWeekends, excludeUsHolidays));
            var windowPts = dailyCompleted.Where(kv => kv.Key >= windowStart && kv.Key <= today).Sum(kv => kv.Value);
            trailing7DayPtsPerDay = Math.Round((double)windowPts / windowWorkdays, 2, MidpointRounding.AwayFromZero);
        }

        var effectiveTargetOverride = overrideVelocityPointsPerDay is > 0
            ? Math.Round(overrideVelocityPointsPerDay.Value, 2)
            : project.TargetVelocityPointsPerDay is > 0
                ? Math.Round(project.TargetVelocityPointsPerDay.Value, 2)
                : (double?)null;

        double baseVelocity;
        string velocitySource;
        if (effectiveTargetOverride is > 0)
        {
            baseVelocity = effectiveTargetOverride.Value;
            velocitySource = "Planned";
        }
        else if (measuredPtsPerDay is > 0)
        {
            baseVelocity = measuredPtsPerDay.Value;
            velocitySource = "Measured";
        }
        else
        {
            baseVelocity = DefaultBaselineVelocityPerDay;
            velocitySource = "Baseline";
        }

        var hoursScale = workingHours / StandardWorkingHoursPerDay;
        var effectiveVelocity = Math.Round(Math.Max(0.1, baseVelocity * hoursScale), 2, MidpointRounding.AwayFromZero);
        var measuredScaledVelocity = measuredPtsPerDay is > 0
            ? Math.Round(Math.Max(0.1, measuredPtsPerDay.Value * hoursScale), 2, MidpointRounding.AwayFromZero)
            : (double?)null;

        var plannedSim = SimulateForecast(today, remainingPoints, effectiveVelocity, workingHours, includeWeekends, excludeUsHolidays, effectiveTimeOff);
        var estimatedWorkdaysRemaining = plannedSim.WorkdaysCount;
        DateOnly? projectedCompletionDate = totalPoints == 0
            ? null
            : remainingPoints <= 0
                ? today
                : plannedSim.CompletionDate;

        ForecastSimulation? measuredSim = measuredScaledVelocity is > 0
            ? SimulateForecast(today, remainingPoints, measuredScaledVelocity.Value, workingHours, includeWeekends, excludeUsHolidays, effectiveTimeOff)
            : null;
        int? measuredWorkdaysRemaining = measuredSim is null
            ? null
            : remainingPoints <= 0 ? 0 : measuredSim.Value.WorkdaysCount;
        DateOnly? measuredProjectedDate = measuredSim is null
            ? null
            : remainingPoints <= 0 ? today : measuredSim.Value.CompletionDate;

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

        // Future forecast curve aligned with calendar holidays / time off / working hours
        var forecastCurve = BuildForecastCurve(today, remainingPoints, plannedSim, measuredSim);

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
        var scheduledTasks = new List<ScheduledTaskBar>(taskList.Count);
        var streamDate = today;
        var streamCapLeft = 0.0;

        IReadOnlyList<DateOnly> ConsumeCapacity(double ptsNeeded)
        {
            if (ptsNeeded <= 1e-6)
                return [streamDate > today ? streamDate : today];

            var dates = new SortedSet<DateOnly>();
            var rem = ptsNeeded;
            var safety = 0;
            while (rem > 1e-6 && safety < 2000)
            {
                safety++;
                if (streamCapLeft <= 1e-6)
                {
                    streamDate = streamDate.AddDays(1);
                    streamCapLeft = EvaluateDaySchedule(streamDate, effectiveVelocity, workingHours, includeWeekends, excludeUsHolidays, effectiveTimeOff).Capacity;
                    continue;
                }

                var take = Math.Min(rem, streamCapLeft);
                rem -= take;
                streamCapLeft -= take;
                dates.Add(streamDate);
            }

            return dates.Count > 0 ? [.. dates] : [streamDate];
        }

        DateOnly LocalDoneDate(TaskItem task)
        {
            var dt = DateOnly.FromDateTime((task.CompletedAt ?? task.UpdatedAt).ToLocalTime());
            return dt > today ? today : dt;
        }

        foreach (var item in orderedPhases)
        {
            var f = item.Feature;
            var phaseColor = phaseColors.TryGetValue(f.Id, out var pc) ? pc : TaskVisuals.DefaultPhaseColor;
            var phaseSet = item.Tasks.Select(t => t.Id).ToHashSet();
            var phaseRoots = item.Tasks
                .Where(t => t.ParentTaskId is null || t.ParentTaskId == t.Id || !phaseSet.Contains(t.ParentTaskId.Value))
                .ToList();
            phaseRoots = TaskCompletionOrdering.OrderTasks(phaseRoots, completionRanks).ToList();

            var phaseRows = new List<PhaseTaskSizingRow>(item.Tasks.Count);
            var rowVisited = new HashSet<int>();
            var schedVisited = new HashSet<int>();
            var scheduledDatesByTaskId = new Dictionary<int, IReadOnlyList<DateOnly>>();
            var orderedScheduleNodes = new List<(TaskItem Task, int Depth, TaskPointsSummary Summary)>();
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

                orderedScheduleNodes.Add((task, depth, summary));

                if (childrenByParent.TryGetValue(task.Id, out var kids))
                {
                    foreach (var kid in kids.Where(k => phaseSet.Contains(k.Id)))
                    {
                        AppendPhaseRow(kid, depth + 1);
                    }
                }
            }

            IReadOnlyList<DateOnly> AllocateSubtreeSchedule(TaskItem task, TaskPointsSummary summary)
            {
                if (scheduledDatesByTaskId.TryGetValue(task.Id, out var cached))
                    return cached;
                if (!schedVisited.Add(task.Id))
                    return [LocalDoneDate(task)];

                childrenByParent.TryGetValue(task.Id, out var kids);
                var phaseKids = kids is { Count: > 0 } ? kids.Where(k => phaseSet.Contains(k.Id)).ToList() : [];

                if (phaseKids.Count > 0 && summary.IsRolledUpFromChildren)
                {
                    var combined = new SortedSet<DateOnly>();
                    foreach (var kid in phaseKids)
                    {
                        var ks = byTaskId.TryGetValue(kid.Id, out var found)
                            ? found
                            : new TaskPointsSummary(kid.Id, Math.Max(MinStoryPoints, kid.StoryPoints ?? MinStoryPoints),
                                kid.Status == WorkStatus.Done ? Math.Max(MinStoryPoints, kid.StoryPoints ?? MinStoryPoints) : 0,
                                kid.Status == WorkStatus.Done ? 0 : Math.Max(MinStoryPoints, kid.StoryPoints ?? MinStoryPoints),
                                kid.StoryPoints, false, !kid.StoryPoints.HasValue);
                        foreach (var d in AllocateSubtreeSchedule(kid, ks))
                            combined.Add(d);
                    }
                    var list = combined.Count > 0 ? [.. combined] : new List<DateOnly> { LocalDoneDate(task) };
                    scheduledDatesByTaskId[task.Id] = list;
                    return list;
                }

                IReadOnlyList<DateOnly> ownDates;
                if (summary.RemainingPoints <= 0)
                {
                    ownDates = [LocalDoneDate(task)];
                }
                else
                {
                    ownDates = ConsumeCapacity(summary.RemainingPoints);
                }
                scheduledDatesByTaskId[task.Id] = ownDates;

                // Ensure any unsized nested children still inherit their parent bar range safely
                foreach (var kid in phaseKids)
                {
                    if (!scheduledDatesByTaskId.ContainsKey(kid.Id))
                        scheduledDatesByTaskId[kid.Id] = ownDates;
                }

                return ownDates;
            }

            foreach (var root in phaseRoots)
            {
                AppendPhaseRow(root, 0);
                if (byTaskId.TryGetValue(root.Id, out var rootSummary))
                {
                    pTotal += rootSummary.EffectivePoints;
                    pDone += rootSummary.EarnedPoints;
                    AllocateSubtreeSchedule(root, rootSummary);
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
                    AllocateSubtreeSchedule(orphan, s);
                }
            }

            var phaseActiveOpenDates = new List<DateOnly>();
            var phaseDoneDates = new List<DateOnly>();
            foreach (var node in orderedScheduleNodes)
            {
                var dates = scheduledDatesByTaskId.TryGetValue(node.Task.Id, out var dList) && dList.Count > 0
                    ? dList
                    : [LocalDoneDate(node.Task)];
                var segs = MergeAdjacentDates(dates);
                var startD = dates[0];
                var endD = dates[^1];
                var isDone = node.Summary.RemainingPoints <= 0;
                var estHours = Math.Round((node.Summary.EffectivePoints / Math.Max(0.1, baseVelocity)) * StandardWorkingHoursPerDay, 1);

                scheduledTasks.Add(new ScheduledTaskBar(
                    node.Task.Id,
                    f.Id,
                    f.Name,
                    phaseColor,
                    node.Task.ParentTaskId,
                    node.Depth,
                    node.Task.Name,
                    node.Task.Status,
                    node.Task.Priority,
                    completionRanks.TryGetValue(node.Task.Id, out var cRank) ? cRank : null,
                    node.Summary.EffectivePoints,
                    node.Summary.EarnedPoints,
                    node.Summary.RemainingPoints,
                    estHours,
                    startD,
                    endD,
                    segs,
                    isDone));

                if (isDone)
                    phaseDoneDates.AddRange(dates);
                else
                    phaseActiveOpenDates.AddRange(dates);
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
                    pStart = phaseDoneDates.Count > 0 ? phaseDoneDates.Min() : today;
                    pEnd = phaseDoneDates.Count > 0 ? phaseDoneDates.Max() : today;
                }
                else if (phaseActiveOpenDates.Count > 0)
                {
                    pStart = phaseActiveOpenDates.Min();
                    pEnd = phaseActiveOpenDates.Max();
                }
            }

            phaseTimelines.Add(new PhaseTimelineForecast(
                f.Id,
                f.Name,
                phaseColor,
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
            byTaskId,
            workingHours,
            workdayStartTime,
            excludeUsHolidays,
            baseVelocity,
            plannedSim.BlockedHolidays,
            plannedSim.TimeOffDaysCount,
            timeOffSummaries,
            scheduledTasks);
    }

    public static string NormalizeWorkdayStartTime(string? value)
    {
        if (!string.IsNullOrWhiteSpace(value)
            && TimeOnly.TryParseExact(value.Trim(), ["HH:mm", "H:mm"], System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var parsed))
        {
            return parsed.ToString("HH:mm", System.Globalization.CultureInfo.InvariantCulture);
        }
        return "08:00";
    }

    public static int CountWorkdaysInclusive(DateOnly start, DateOnly end, bool includeWeekends, bool excludeUsHolidays = true)
    {
        if (end < start) return 0;

        var count = 0;
        for (var d = start; d <= end; d = d.AddDays(1))
        {
            if (!includeWeekends && d.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday)
                continue;
            if (excludeUsHolidays && UsHolidayCalendar.TryGetHoliday(d, out _))
                continue;
            count++;
        }
        return count;
    }

    public static DateOnly AddForecastDays(DateOnly start, int workdays, bool includeWeekends, bool excludeUsHolidays = false)
    {
        if (workdays <= 0) return start;

        var remaining = workdays;
        var current = start;
        while (remaining > 0)
        {
            current = current.AddDays(1);
            if (!includeWeekends && current.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday)
                continue;
            if (excludeUsHolidays && UsHolidayCalendar.TryGetHoliday(current, out _))
                continue;
            remaining--;
        }
        return current;
    }

    private readonly record struct DayScheduleEval(
        double Capacity,
        bool IsWeekend,
        UsHoliday? Holiday,
        bool IsFullTimeOff,
        bool IsPartialTimeOff);

    private readonly record struct ForecastSimulation(
        DateOnly CompletionDate,
        int WorkdaysCount,
        IReadOnlyList<(DateOnly Date, double Remaining)> Curve,
        IReadOnlyList<UsHoliday> BlockedHolidays,
        int TimeOffDaysCount);

    private static DayScheduleEval EvaluateDaySchedule(
        DateOnly date,
        double dailyRate,
        double workingHours,
        bool includeWeekends,
        bool excludeUsHolidays,
        IReadOnlyList<ProjectTimeOff> timeOff)
    {
        if (!includeWeekends && date.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday)
            return new DayScheduleEval(0, IsWeekend: true, Holiday: null, IsFullTimeOff: false, IsPartialTimeOff: false);

        if (excludeUsHolidays && UsHolidayCalendar.TryGetHoliday(date, out var hol))
            return new DayScheduleEval(0, IsWeekend: false, Holiday: hol, IsFullTimeOff: false, IsPartialTimeOff: false);

        if (timeOff.Count > 0)
        {
            var matched = timeOff.Where(e => e.StartDate <= date && date <= e.EndDate).ToList();
            if (matched.Count > 0)
            {
                if (matched.Any(m => !m.HoursOff.HasValue || m.HoursOff.Value >= workingHours))
                    return new DayScheduleEval(0, IsWeekend: false, Holiday: null, IsFullTimeOff: true, IsPartialTimeOff: false);

                var totalOff = Math.Min(workingHours, matched.Sum(m => Math.Max(0, m.HoursOff!.Value)));
                if (totalOff >= workingHours)
                    return new DayScheduleEval(0, IsWeekend: false, Holiday: null, IsFullTimeOff: true, IsPartialTimeOff: false);

                var availRatio = Math.Max(0.0, (workingHours - totalOff) / workingHours);
                return new DayScheduleEval(
                    dailyRate * availRatio,
                    IsWeekend: false,
                    Holiday: null,
                    IsFullTimeOff: false,
                    IsPartialTimeOff: totalOff > 0);
            }
        }

        return new DayScheduleEval(dailyRate, IsWeekend: false, Holiday: null, IsFullTimeOff: false, IsPartialTimeOff: false);
    }

    private static ForecastSimulation SimulateForecast(
        DateOnly today,
        double remainingPoints,
        double dailyRate,
        double workingHours,
        bool includeWeekends,
        bool excludeUsHolidays,
        IReadOnlyList<ProjectTimeOff> timeOff)
    {
        if (remainingPoints <= 0)
            return new ForecastSimulation(today, 0, [(today, 0)], [], 0);

        var curve = new List<(DateOnly Date, double Remaining)> { (today, Math.Round(remainingPoints, 1)) };
        var holidays = new List<UsHoliday>();
        var ptoDays = 0;
        var activeWorkdays = 0;
        var rem = remainingPoints;
        var cursor = today;
        var completion = today;
        var guard = 0;

        while (rem > 1e-6 && guard < 1825)
        {
            guard++;
            cursor = cursor.AddDays(1);
            var eval = EvaluateDaySchedule(cursor, dailyRate, workingHours, includeWeekends, excludeUsHolidays, timeOff);
            if (eval.Holiday is not null)
                holidays.Add(eval.Holiday);
            if (eval.IsFullTimeOff || eval.IsPartialTimeOff)
                ptoDays++;

            if (eval.Capacity > 0)
            {
                activeWorkdays++;
                rem = Math.Max(0, rem - eval.Capacity);
                completion = cursor;
            }

            curve.Add((cursor, Math.Round(rem, 1)));
        }

        return new ForecastSimulation(completion, activeWorkdays, curve, holidays, ptoDays);
    }

    private static List<ForecastDatePoint> BuildForecastCurve(
        DateOnly today,
        int remainingPoints,
        ForecastSimulation plannedSim,
        ForecastSimulation? measuredSim)
    {
        if (remainingPoints <= 0)
        {
            return plannedSim.Curve.Count > 0 || measuredSim is not null
                ? [new ForecastDatePoint(today, 0, measuredSim is not null ? 0 : null)]
                : [];
        }

        var plannedByDate = plannedSim.Curve.ToDictionary(x => x.Date, x => x.Remaining);
        var measuredByDate = measuredSim?.Curve.ToDictionary(x => x.Date, x => x.Remaining);
        var endDate = plannedSim.CompletionDate;
        if (measuredSim is { } ms && ms.CompletionDate > endDate)
            endDate = ms.CompletionDate;

        var totalCalendarDays = Math.Max(1, endDate.DayNumber - today.DayNumber);
        var step = Math.Max(1, (int)Math.Ceiling(totalCalendarDays / 42.0));
        var lastPlanned = (double)remainingPoints;
        double? lastMeasured = measuredSim is not null ? remainingPoints : null;

        var result = new List<ForecastDatePoint>();
        for (var offset = 0; offset <= totalCalendarDays; offset++)
        {
            var d = today.AddDays(offset);
            if (plannedByDate.TryGetValue(d, out var pRem))
                lastPlanned = pRem;
            else if (d >= plannedSim.CompletionDate)
                lastPlanned = 0;

            if (measuredByDate is not null)
            {
                if (measuredByDate.TryGetValue(d, out var mRem))
                    lastMeasured = mRem;
                else if (d >= measuredSim!.Value.CompletionDate)
                    lastMeasured = 0;
            }

            if (offset == 0 || offset == totalCalendarDays || offset % step == 0)
            {
                result.Add(new ForecastDatePoint(d, lastPlanned, lastMeasured));
            }
        }

        return result;
    }

    private static IReadOnlyList<DateRangeSegment> MergeAdjacentDates(IReadOnlyList<DateOnly> sortedDates)
    {
        if (sortedDates.Count == 0) return [];
        var segments = new List<DateRangeSegment>();
        var segStart = sortedDates[0];
        var segEnd = sortedDates[0];
        for (var i = 1; i < sortedDates.Count; i++)
        {
            var d = sortedDates[i];
            if (d == segEnd.AddDays(1))
            {
                segEnd = d;
            }
            else if (d > segEnd)
            {
                segments.Add(new DateRangeSegment(segStart, segEnd));
                segStart = d;
                segEnd = d;
            }
        }
        segments.Add(new DateRangeSegment(segStart, segEnd));
        return segments;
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
