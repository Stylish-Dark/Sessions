namespace WindowsSessions;

internal readonly record struct ProcessWindow(uint ProcessId, Guid? DesktopId);

internal static class SuspensionSelection
{
    public static uint[] OnDesktop(IEnumerable<ProcessWindow> windows, Guid desktop) =>
        windows.GroupBy(window => window.ProcessId)
            .Where(group => group.All(window => window.DesktopId == desktop))
            .Select(group => group.Key)
            .ToArray();
}
