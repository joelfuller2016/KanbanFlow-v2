using KanbanFlow.Services;

namespace KanbanFlow.Tests;

internal static class FleetBoardModelExtensions
{
    /// <summary>
    /// The running lanes that the org chart counts, one for each physical slot. Header
    /// <see cref="FleetBoardModel.WorkingCount"/> matches the running bots listed under Working here.
    /// </summary>
    public static int RunningLanes(this FleetBoardModel model) => model.Org.Computers.Sum(pc => pc.Working);
}
