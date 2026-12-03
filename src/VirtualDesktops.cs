using System.Runtime.InteropServices;

namespace WindowsSessions;

internal sealed record DesktopInfo(Guid Id, string Name, int Order);

internal sealed class VirtualDesktops : IDisposable
{
    // Private shell interface layout adapted from MScholtes/VirtualDesktop (MIT).
    // Keep the ABI deliberately bounded to these build families.
    private readonly object shell;
    private readonly IDesktopManager manager;
    private readonly IWindowDesktop publicManager;

    public VirtualDesktops()
    {
        if (Environment.OSVersion.Version.Build is not (26100 or 26200))
            throw new PlatformNotSupportedException("This preview targets Windows 11 24H2 and 25H2 (build families 26100 and 26200).");

        shell = CreateCom("C2F03A33-21F5-47FA-B4BB-156362A2F239");
        try
        {
            var service = new Guid("C5E0CDCA-7B6E-41B2-9FC4-D93975CC467B");
            var iid = typeof(IDesktopManager).GUID;
            manager = (IDesktopManager)((IShellServices)shell).QueryService(ref service, ref iid);
            try { publicManager = (IWindowDesktop)CreateCom("AA509086-5CA9-4C25-8F95-589D3C07B48A"); }
            catch { Marshal.ReleaseComObject(manager); throw; }
        }
        catch
        {
            Marshal.ReleaseComObject(shell);
            throw;
        }
    }

    private static object CreateCom(string id) =>
        Activator.CreateInstance(Type.GetTypeFromCLSID(new Guid(id), throwOnError: true)!)!;

    public Guid Current
    {
        get
        {
            var desktop = manager.GetCurrentDesktop();
            try { return desktop.GetId(); }
            finally { Marshal.ReleaseComObject(desktop); }
        }
    }

    public DesktopInfo[] List()
    {
        manager.GetDesktops(out var array);
        try
        {
            array.GetCount(out var count);
            var iid = typeof(IDesktop).GUID;
            var desktops = new DesktopInfo[count];
            for (uint i = 0; i < count; i++)
            {
                array.GetAt(i, ref iid, out var desktop);
                try
                {
                    string? name = ReadName(desktop);
                    desktops[i] = new DesktopInfo(desktop.GetId(), string.IsNullOrWhiteSpace(name) ? $"Desktop {i + 1}" : name, (int)i);
                }
                finally { Marshal.ReleaseComObject(desktop); }
            }
            return desktops;
        }
        finally { Marshal.ReleaseComObject(array); }
    }

    public Guid Create()
    {
        var desktop = manager.CreateDesktop();
        try { return desktop.GetId(); }
        finally { Marshal.ReleaseComObject(desktop); }
    }

    public void Name(Guid id, string name)
    {
        var desktop = manager.FindDesktop(ref id);
        nint value = 0;
        try
        {
            Marshal.ThrowExceptionForHR(WindowsCreateString(name, (uint)name.Length, out value));
            manager.SetDesktopName(desktop, value);
        }
        finally
        {
            if (value != 0) WindowsDeleteString(value);
            Marshal.ReleaseComObject(desktop);
        }
    }

    public void MoveDesktop(Guid id, int order)
    {
        var desktop = manager.FindDesktop(ref id);
        try { manager.MoveDesktop(desktop, order); }
        finally { Marshal.ReleaseComObject(desktop); }
    }

    public void Switch(Guid id)
    {
        var desktop = manager.FindDesktop(ref id);
        try { manager.SwitchDesktopWithAnimation(desktop); }
        finally { Marshal.ReleaseComObject(desktop); }
    }

    public void Remove(Guid id, Guid fallbackId)
    {
        var desktop = manager.FindDesktop(ref id);
        try
        {
            var fallback = manager.FindDesktop(ref fallbackId);
            try { manager.RemoveDesktop(desktop, fallback); }
            finally { Marshal.ReleaseComObject(fallback); }
        }
        finally { Marshal.ReleaseComObject(desktop); }
    }

    public Guid? ForWindow(nint handle) =>
        publicManager.GetWindowDesktopId(handle, out var id) == 0 && id != Guid.Empty ? id : null;

    public bool OnCurrentDesktop(nint handle) =>
        publicManager.IsWindowOnCurrentVirtualDesktop(handle, out var current) == 0 && current != 0;

    private static string? ReadName(IDesktop desktop)
    {
        var value = desktop.GetName();
        if (value == 0) return null;
        try
        {
            var buffer = WindowsGetStringRawBuffer(value, out var length);
            return Marshal.PtrToStringUni(buffer, checked((int)length));
        }
        finally { WindowsDeleteString(value); }
    }

    public void Dispose()
    {
        Marshal.ReleaseComObject(publicManager);
        Marshal.ReleaseComObject(manager);
        Marshal.ReleaseComObject(shell);
    }

    [DllImport("combase.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int WindowsCreateString(string source, uint length, out nint value);

    [DllImport("combase.dll", ExactSpelling = true)]
    private static extern nint WindowsGetStringRawBuffer(nint value, out uint length);

    [DllImport("combase.dll", ExactSpelling = true)]
    private static extern int WindowsDeleteString(nint value);

    [ComImport, Guid("6D5140C1-7436-11CE-8034-00AA006009FA"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellServices
    {
        [return: MarshalAs(UnmanagedType.IUnknown)]
        object QueryService(ref Guid service, ref Guid iid);
    }

    [ComImport, Guid("A5CD92FF-29BE-454C-8D04-D82879FB3F1B"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IWindowDesktop
    {
        [PreserveSig]
        int IsWindowOnCurrentVirtualDesktop(nint window, out int isCurrent);

        [PreserveSig]
        int GetWindowDesktopId(nint window, out Guid id);
    }

    [ComImport, Guid("3F07F4BE-B107-441A-AF0F-39D82529072C"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDesktop
    {
        int IsViewVisible(nint view);
        Guid GetId();
        nint GetName();
    }

    [ComImport, Guid("92CA9DCD-5622-4BBA-A805-5E9F541BD8C9"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IObjectArray
    {
        void GetCount(out uint count);
        void GetAt(uint index, ref Guid iid, [MarshalAs(UnmanagedType.Interface)] out IDesktop desktop);
    }

    [ComImport, Guid("53F5CA0B-158F-4124-900C-057158060B27"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDesktopManager
    {
        int GetCount();
        void MoveViewToDesktop(nint view, IDesktop desktop);
        int CanViewMoveDesktops(nint view);
        IDesktop GetCurrentDesktop();
        void GetDesktops(out IObjectArray desktops);
        [PreserveSig]
        int GetAdjacentDesktop(IDesktop from, int direction, out IDesktop desktop);
        void SwitchDesktop(IDesktop desktop);
        void SwitchDesktopAndMoveForegroundView(IDesktop desktop);
        IDesktop CreateDesktop();
        void MoveDesktop(IDesktop desktop, int order);
        void RemoveDesktop(IDesktop desktop, IDesktop fallback);
        IDesktop FindDesktop(ref Guid id);
        void GetDesktopSwitchIncludeExcludeViews(IDesktop desktop, out IObjectArray include, out IObjectArray exclude);
        void SetDesktopName(IDesktop desktop, nint name);
        void SetDesktopWallpaper(IDesktop desktop, nint path);
        void UpdateWallpaperPathForAllDesktops(nint path);
        void CopyDesktopState(nint source, nint target);
        void CreateRemoteDesktop(nint path, out IDesktop desktop);
        void SwitchRemoteDesktop(IDesktop desktop, nint switchType);
        void SwitchDesktopWithAnimation(IDesktop desktop);
    }
}
