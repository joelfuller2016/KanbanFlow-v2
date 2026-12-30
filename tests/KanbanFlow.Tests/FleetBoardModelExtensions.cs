using KanbanFlow.Services;

namespace KanbanFlow.Tests;

internal static class FleetBoardModelExtensions
{
    /// <summary>
    /// The running lanes that the org chart counts, one for each physical slot. <see cref="FleetBoardModel.WorkingCount"/>
    /// is narrower, since it counts only lanes with a lease or a dispatched card.
    /// </summary>
    public static int RunningLanes(this FleetBoardModel model) => model.Org.Computers.Sum(pc => pc.Working);
}
