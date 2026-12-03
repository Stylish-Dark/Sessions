using System.IO;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Automation;

namespace WindowsSessions;

internal sealed record ExplorerWindow(nint Handle, uint ProcessId, uint ThreadId, FolderState Folder);
internal sealed record DesktopCapture(ExplorerWindow[] Explorer, BrowserHandle[] Browsers, string[] Blockers);

internal sealed class ExplorerWindows(VirtualDesktops desktops)
{
    private static readonly Guid PinnedApp = new("BB64D5B7-4DE3-4AB2-A87C-DB7601AEA7DC");
    private static readonly Guid PinnedWindow = new("C2DDEA68-66F2-4CF9-8264-1BFD00FBBBAC");

    public DesktopCapture Capture(Guid desktop, bool includeLayout = true)
    {
        bool isCurrent = desktops.Current == desktop;
        var folders = new List<ExplorerWindow>();
        var blockers = new List<string>();
        var browsers = new List<BrowserHandle>();
        var shellFolders = ReadShellFolders();

        foreach (var handle in TopWindows())
        {
            uint thread = GetWindowThreadProcessId(handle, out uint process);
            if (thread == 0 || process == Environment.ProcessId)
                continue;

            string windowClass = GetWindowClass(handle);
            if (windowClass is "Progman" or "WorkerW" or "Shell_TrayWnd" or "Shell_SecondaryTrayWnd" or "DV2ControlHost")
                continue;

            var membership = desktops.ForWindow(handle);
            if (membership == PinnedApp || membership == PinnedWindow)
                continue;

            if (membership != desktop)
            {
                if (membership is null && isCurrent && desktops.OnCurrentDesktop(handle) &&
                    (GetWindowTextLength(handle) > 0 || windowClass == "CabinetWClass"))
                    blockers.Add($"Unknown desktop membership — {Label(handle, windowClass)}");
                continue;
            }

            if (windowClass == "Chrome_WidgetWin_1" && ReadBrowser(handle) is { } browser)
            {
                browsers.Add(browser);
                continue;
            }
            if (windowClass != "CabinetWClass" || !shellFolders.TryGetValue(handle, out var paths))
            {
                blockers.Add(Label(handle, windowClass));
                continue;
            }

            if (paths.Count != 1 || !SafeFolder.IsPath(paths[0]) || !Directory.Exists(paths[0]) ||
                !IsWindowEnabled(handle) || !HasOneExplorerTab(handle))
            {
                blockers.Add($"Explorer folder or tabs could not be verified — {Label(handle, windowClass)}");
                continue;
            }

            var layout = includeLayout ? ReadLayout(handle) : null;
            if (includeLayout && layout is null)
            {
                blockers.Add($"Explorer window placement could not be captured — {Label(handle, windowClass)}");
                continue;
            }
            folders.Add(new ExplorerWindow(handle, process, thread, new FolderState(paths[0]!, layout)));
        }

        return new DesktopCapture(folders.ToArray(), browsers.ToArray(), blockers.ToArray());
    }

    public bool SameWindow(ExplorerWindow window) =>
        GetWindowThreadProcessId(window.Handle, out uint pid) == window.ThreadId && pid == window.ProcessId;

    public bool RequestClose(ExplorerWindow window) => SameWindow(window) &&
        PostMessage(window.Handle, 0x0010, 0, 0); // WM_CLOSE preserves the regular window close path.

    public static BrowserHandle? ReadBrowser(nint handle)
    {
        if (handle == 0 || GetWindowClass(handle) != "Chrome_WidgetWin_1") return null;
        uint thread = GetWindowThreadProcessId(handle, out var pid);
        if (thread == 0) return null;
        try
        {
            using var process = Process.GetProcessById(checked((int)pid));
            var exe = process.MainModule?.FileName;
            if (!BrowserState.IsExecutable(exe)) return null;
            return new BrowserHandle(handle, pid, thread, exe!, process.StartTime.ToUniversalTime().Ticks);
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return null;
        }
    }

    public static bool RequestClose(BrowserHandle window) =>
        ReadBrowser(window.Handle) == window && PostMessage(window.Handle, 0x0010, 0, 0);

    public static void OpenFolder(string path)
    {
        if (!SafeFolder.IsPath(path) || !Directory.Exists(path))
            throw new DirectoryNotFoundException(path);

        var start = new ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe"))
        {
            UseShellExecute = false,
            Arguments = "/n,\"" + path + "\""
        };
        using var process = Process.Start(start);
    }

    private static Dictionary<nint, List<string?>> ReadShellFolders()
    {
        var result = new Dictionary<nint, List<string?>>();
        object shell = Activator.CreateInstance(Type.GetTypeFromProgID("Shell.Application", throwOnError: true)!)!;
        try
        {
            object windows = ((dynamic)shell).Windows();
            try
            {
                int count = ((dynamic)windows).Count;
                for (int i = 0; i < count; i++)
                {
                    object? entry = ((dynamic)windows).Item(i);
                    if (entry is null) continue;
                    try
                    {
                        nint handle = new(Convert.ToInt64(((dynamic)entry).HWND));
                        if (!result.TryGetValue(handle, out var paths))
                            result.Add(handle, paths = []);
                        string? location = ((dynamic)entry).LocationURL;
                        paths.Add(Uri.TryCreate(location, UriKind.Absolute, out var uri) && uri.IsFile && !uri.IsUnc ?
                            uri.LocalPath : null);
                    }
                    catch (COMException) { /* A shell entry can vanish during enumeration. */ }
                    finally { Marshal.ReleaseComObject(entry); }
                }
            }
            finally { Marshal.ReleaseComObject(windows); }
        }
        finally { Marshal.ReleaseComObject(shell); }
        return result;
    }

    private static bool HasOneExplorerTab(nint handle)
    {
        try
        {
            var root = AutomationElement.FromHandle(handle);
            var tabStrip = new OrCondition(
                new PropertyCondition(AutomationElement.AutomationIdProperty, "TabView"),
                new PropertyCondition(AutomationElement.ClassNameProperty, "TabView"));
            var strips = root.FindAll(TreeScope.Descendants, tabStrip);
            return strips.Count == 1 && strips[0].FindAll(TreeScope.Descendants,
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.TabItem)).Count == 1;
        }
        catch (Exception error) when (error is ElementNotAvailableException or InvalidOperationException or COMException)
        {
            return false;
        }
    }

    public static HashSet<nint> TopWindows()
    {
        var handles = new HashSet<nint>();
        if (!EnumWindows((handle, _) =>
        {
            if (IsWindowVisible(handle)) handles.Add(handle);
            return true;
        }, 0))
            throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
        return handles;
    }

    private static string GetWindowClass(nint handle)
    {
        var buffer = new StringBuilder(256);
        GetClassName(handle, buffer, buffer.Capacity);
        return buffer.ToString();
    }

    internal static string Label(nint handle, string windowClass)
    {
        var buffer = new StringBuilder(512);
        return GetWindowText(handle, buffer, buffer.Capacity) == 0 ? windowClass : buffer.ToString();
    }

    internal static WindowLayout? ReadLayout(nint handle)
    {
        var placement = new Placement { Length = (uint)Marshal.SizeOf<Placement>() };
        if (!GetWindowPlacement(handle, ref placement)) return null;

        var rect = placement.Normal;
        return new WindowLayout(rect.Left, rect.Top, rect.Right - rect.Left, rect.Bottom - rect.Top,
            placement.Show, Screen.FromHandle(handle).DeviceName, GetDpiForWindow(handle));
    }

    public static bool ApplyLayout(nint handle, WindowLayout? saved)
    {
        if (saved is null) return true;
        var placement = new Placement { Length = (uint)Marshal.SizeOf<Placement>() };
        if (!GetWindowPlacement(handle, ref placement)) return false;

        Screen monitor = Screen.AllScreens.FirstOrDefault(screen => screen.DeviceName == saved.Monitor)
            ?? Screen.FromHandle(handle);
        var work = monitor.WorkingArea;
        var bounds = monitor.Bounds;
        // WINDOWPLACEMENT uses workspace coordinates (offset by a taskbar on the left/top).
        uint dpi = GetDpiForWindow(handle);
        double ratio = saved.Dpi == 0 || dpi == 0 || monitor.DeviceName != Screen.FromHandle(handle).DeviceName
            ? 1 : (double)dpi / saved.Dpi;
        int width = (int)Math.Clamp(saved.Width * ratio, 1, work.Width);
        int height = (int)Math.Clamp(saved.Height * ratio, 1, work.Height);
        int left = Math.Clamp(saved.Left, bounds.Left, bounds.Left + work.Width - width);
        int top = Math.Clamp(saved.Top, bounds.Top, bounds.Top + work.Height - height);

        placement.Normal = new Rect { Left = left, Top = top, Right = left + width, Bottom = top + height };
        placement.Show = saved.Show switch { 2 => 2, 3 => 3, _ => 1 };
        return SetWindowPlacement(handle, ref placement);
    }

    private delegate bool EnumWindowsCallback(nint handle, nint data);

    [StructLayout(LayoutKind.Sequential)]
    private struct Point { public int X, Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct Placement
    {
        public uint Length, Flags;
        public int Show;
        public Point Min, Max;
        public Rect Normal;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool EnumWindows(EnumWindowsCallback callback, nint data);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(nint handle);

    [DllImport("user32.dll")]
    private static extern bool IsWindowEnabled(nint handle);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint handle, out uint process);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(nint handle, StringBuilder text, int maxCount);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowTextLength(nint handle);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(nint handle, StringBuilder text, int maxCount);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool PostMessage(nint handle, uint message, nint wParam, nint lParam);

    [DllImport("user32.dll")]
    private static extern bool GetWindowPlacement(nint handle, ref Placement placement);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPlacement(nint handle, ref Placement placement);

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(nint handle);
}
