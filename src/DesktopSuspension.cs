using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace WindowsSessions;

internal readonly record struct SuspensionResult(int Suspended, int Skipped);

internal sealed class DesktopSuspension : IDisposable
{
    private const uint QueryLimitedInformation = 0x1000;
    private const uint SetInformation = 0x0200;
    private const uint SuspendResume = 0x0800;
    private const uint Synchronize = 0x00100000;
    private const uint ProcessStateChangeState = 1;
    private const uint WaitTimeout = 258;

    private static readonly HashSet<string> ShellProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "explorer.exe", "dwm.exe", "winlogon.exe", "csrss.exe", "ShellExperienceHost.exe",
        "StartMenuExperienceHost.exe", "SearchHost.exe", "TextInputHost.exe", "ApplicationFrameHost.exe",
        "RuntimeBroker.exe", "Taskmgr.exe", "LockApp.exe", "LogonUI.exe", "sihost.exe"
    };

    private readonly Dictionary<Guid, List<FrozenProcess>> sessions = [];
    private readonly uint loginSession = (uint)Process.GetCurrentProcess().SessionId;

    public bool Any => sessions.Count != 0;
    public bool Contains(Guid desktop) => sessions.ContainsKey(desktop);

    public SuspensionResult Suspend(Guid target)
    {
        using var desktops = new VirtualDesktops();
        if (desktops.Current == target)
            throw new InvalidOperationException("Switch to another desktop before suspending this one.");
        if (!desktops.List().Any(item => item.Id == target))
            throw new InvalidOperationException("This desktop is no longer open.");
        if (Contains(target))
            throw new InvalidOperationException("This desktop is already suspended.");

        var inventory = Inventory(desktops);
        int count = inventory.Where(window => window.DesktopId == target)
            .Select(window => window.ProcessId).Distinct().Count();
        var candidates = SuspensionSelection.OnDesktop(inventory, target);
        var processes = new List<FrozenProcess>();
        try
        {
            // Hold kernel handles before the second scan so process identity survives PID reuse.
            foreach (uint pid in candidates)
            {
                var process = OpenProcess(QueryLimitedInformation | SetInformation | SuspendResume | Synchronize, false, pid);
                if (process.IsInvalid || !CanSuspend(pid, process))
                {
                    process.Dispose();
                    continue;
                }

                processes.Add(new FrozenProcess(pid, process));
            }

            var stillOwned = SuspensionSelection.OnDesktop(Inventory(desktops), target).ToHashSet();
            foreach (var process in processes.ToArray())
            {
                if (desktops.Current == target)
                    throw new InvalidOperationException("This desktop became active. Suspension was released.");

                if (!stillOwned.Contains(process.Id) || !process.IsAlive || !process.TrySuspend())
                {
                    process.Dispose();
                    processes.Remove(process);
                }
            }

            if (desktops.Current == target)
                throw new InvalidOperationException("This desktop became active. Suspension was released.");

            if (processes.Count != 0)
                sessions.Add(target, processes);

            return new SuspensionResult(processes.Count, count - processes.Count);
        }
        catch (EntryPointNotFoundException error)
        {
            foreach (var process in processes) process.Dispose();
            throw new PlatformNotSupportedException("This Windows build does not provide recoverable process suspension.", error);
        }
        catch
        {
            foreach (var process in processes) process.Dispose();
            throw;
        }
    }

    public bool Resume(Guid target)
    {
        if (!sessions.Remove(target, out var processes))
            return false;

        foreach (var process in processes) process.Dispose();
        return true;
    }

    public bool CheckDesktops()
    {
        if (!Any) return false;
        try
        {
            using var desktops = new VirtualDesktops();
            var active = desktops.Current;
            var live = desktops.List().Select(item => item.Id).ToHashSet();
            bool changed = false;
            foreach (var (id, processes) in sessions.ToArray())
            {
                foreach (var process in processes.Where(process => !process.IsAlive).ToArray())
                {
                    process.Dispose();
                    processes.Remove(process);
                    changed = true;
                }
                if (processes.Count == 0 || id == active || !live.Contains(id))
                    changed |= Resume(id);
            }
            return changed;
        }
        catch (Exception error) when (error is COMException or InvalidCastException or PlatformNotSupportedException)
        {
            ReleaseAll();
            return true;
        }
    }

    private bool CanSuspend(uint pid, SafeProcessHandle process) =>
        pid != ShellProcess() &&
        ProcessIdToSessionId(pid, out uint session) && session == loginSession &&
        IsProcessCritical(process, out bool critical) && !critical &&
        TryGetProgram(process, out string path) &&
        !ShellProcesses.Contains(System.IO.Path.GetFileName(path)) &&
        !string.Equals(path, Environment.ProcessPath, StringComparison.OrdinalIgnoreCase);

    private static bool TryGetProgram(SafeProcessHandle process, out string path)
    {
        var buffer = new char[32768];
        uint length = (uint)buffer.Length;
        bool found = QueryFullProcessImageName(process, 0, buffer, ref length);
        path = found ? new string(buffer, 0, (int)length) : "";
        return found;
    }

    private static uint ShellProcess()
    {
        GetWindowThreadProcessId(GetShellWindow(), out uint pid);
        return pid;
    }

    private static ProcessWindow[] Inventory(VirtualDesktops desktops)
    {
        var windows = new List<ProcessWindow>();
        foreach (nint handle in ExplorerWindows.TopWindows())
        {
            uint thread = GetWindowThreadProcessId(handle, out uint pid);
            if (thread == 0 || pid == 0 || pid == Environment.ProcessId)
                continue;

            var membership = desktops.ForWindow(handle);
            if (membership is null)
            {
                var owner = GetAncestor(handle, 3); // GA_ROOTOWNER
                if (owner != 0 && owner != handle && GetWindowThreadProcessId(owner, out uint ownerPid) != 0 && ownerPid == pid)
                    membership = desktops.ForWindow(owner);
            }

            if (GetWindowThreadProcessId(handle, out uint observedPid) != thread || observedPid != pid)
                continue;

            windows.Add(new ProcessWindow(pid, membership));
        }
        return windows.ToArray();
    }

    public void Dispose() => ReleaseAll();

    private void ReleaseAll()
    {
        foreach (Guid id in sessions.Keys.ToArray()) Resume(id);
    }

    private sealed class FrozenProcess(uint id, SafeProcessHandle process) : IDisposable
    {
        private SafeProcessHandle? state;

        public uint Id { get; } = id;
        public bool IsAlive => WaitForSingleObject(process, 0) == WaitTimeout;

        public bool TrySuspend()
        {
            int result = NtCreateProcessStateChange(out var change, ProcessStateChangeState, 0, process, 0);
            if (result < 0 || change.IsInvalid)
            {
                change.Dispose();
                return false;
            }

            // Keep the state object alive only after Windows accepts the suspension.
            // Closing its last handle undoes this suspension, including on process exit.
            try
            {
                if (NtChangeProcessState(change, process, 0, 0, 0, 0) < 0)
                    return false;
                state = change;
                return true;
            }
            finally
            {
                if (state is null) change.Dispose();
            }
        }

        public void Dispose()
        {
            state?.Dispose();
            process.Dispose();
        }
    }

    [DllImport("ntdll.dll")]
    private static extern int NtCreateProcessStateChange(out SafeProcessHandle state, uint access,
        nint attributes, SafeProcessHandle process, uint reserved);

    [DllImport("ntdll.dll")]
    private static extern int NtChangeProcessState(SafeProcessHandle state, SafeProcessHandle process,
        int operation, nint information, nuint length, uint reserved);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeProcessHandle OpenProcess(uint access, bool inherit, uint processId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool IsProcessCritical(SafeProcessHandle process, out bool critical);

    [DllImport("kernel32.dll")]
    private static extern uint WaitForSingleObject(SafeProcessHandle process, uint milliseconds);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool ProcessIdToSessionId(uint processId, out uint sessionId);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool QueryFullProcessImageName(SafeProcessHandle process, uint flags,
        [Out] char[] name, ref uint size);

    [DllImport("user32.dll")]
    private static extern nint GetShellWindow();

    [DllImport("user32.dll")]
    private static extern nint GetAncestor(nint window, uint flags);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint window, out uint processId);
}
