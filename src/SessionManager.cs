using System.IO;
using System.Diagnostics;

namespace WindowsSessions;

internal sealed record DesktopRow(DesktopInfo? Desktop, Session? Session)
{
    public string Name => Desktop?.Name ?? Session!.Name;
    public string State => Desktop is null ? "Saved" : Session?.RestorePending == true ? "Restore incomplete" : "Open";
}

internal sealed class SessionManager(SessionStore store)
{
    public DesktopRow[] List()
    {
        using var desktop = new VirtualDesktops();
        var saved = store.Load().Sessions;
        var current = desktop.List();
        return current.Select(d => new DesktopRow(d, saved.SingleOrDefault(s => s.DesktopId == d.Id)))
            .Concat(saved.Where(s => current.All(d => d.Id != s.DesktopId)).OrderBy(s => s.Name)
                .Select(s => new DesktopRow(null, s)))
            .ToArray();
    }

    public void New(string name)
    {
        using var desktop = new VirtualDesktops();
        var id = desktop.Create();
        desktop.Name(id, name);
        desktop.Switch(id);
    }

    public void Rename(DesktopRow row, string name)
    {
        using var desktop = new VirtualDesktops();
        if (row.Desktop is { } current)
            desktop.Name(current.Id, name);

        if (row.Session is { } saved)
            store.Put(saved with { Name = name });
    }

    public void Delete(DesktopRow row)
    {
        if (row.Session is { } saved)
            store.Delete(saved.Id);
    }

    public Task Open(DesktopRow row) => Open(row, recover: false);

    public Task Recover(DesktopRow row) => Open(row, recover: true);

    private async Task Open(DesktopRow row, bool recover)
    {
        using var desktop = new VirtualDesktops();
        if (!recover && row.Desktop is { } open && row.Session?.RestorePending != true)
        {
            if (desktop.Current != open.Id)
                desktop.Switch(open.Id);
            return;
        }

        var saved = row.Session!;
        Guid target;
        if (row.Desktop is { } partial)
        {
            target = partial.Id;
            store.Put(saved with { DesktopId = target, RestorePending = true });
        }
        else
        {
            target = desktop.Create();
            store.Put(saved with { DesktopId = target, RestorePending = true });
            desktop.Name(target, saved.Name);
            int last = desktop.List().Length - 1;
            if (saved.DesktopOrder < last)
                desktop.MoveDesktop(target, saved.DesktopOrder);
        }

        await SwitchTo(desktop, target);
        var explorer = new ExplorerWindows(desktop);
        var existing = explorer.Capture(target, includeLayout: false);
        var available = existing.Explorer.ToList();
        var failures = new List<string>();
        foreach (var folder in saved.Folders)
        {
            if (desktop.Current != target)
            {
                failures.Add("The desktop changed while restoring.");
                break;
            }

            try
            {
                int alreadyOpen = available.FindIndex(window => SamePath(window.Folder.Path, folder.Path));
                ExplorerWindow window;
                if (alreadyOpen >= 0)
                {
                    window = available[alreadyOpen];
                    available.RemoveAt(alreadyOpen);
                }
                else
                {
                    var before = ExplorerWindows.TopWindows();
                    ExplorerWindows.OpenFolder(folder.Path);
                    window = await WaitForNewFolder(explorer, desktop, target, folder.Path, before);
                }

                if (!explorer.SameWindow(window) || desktop.ForWindow(window.Handle) != target ||
                    !ExplorerWindows.ApplyLayout(window.Handle, folder.Layout))
                    failures.Add($"Window placement could not be restored — {folder.Path}");
            }
            catch (Exception error) when (error is IOException or InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                failures.Add($"{folder.Path} — {error.Message}");
            }
        }

        if (failures.Count != 0)
            throw new InvalidOperationException(Report("Restore incomplete. The saved session is still available.", failures));

        store.Put(saved with { DesktopId = target, RestorePending = false });
    }

    public async Task Save(DesktopRow row, bool close)
    {
        if (row.Desktop is not { } requested)
            throw new InvalidOperationException("Select an open desktop.");
        if (row.Session?.RestorePending == true)
            throw new InvalidOperationException("Finish restoring the saved session before replacing it.");

        using var desktop = new VirtualDesktops();
        await SwitchTo(desktop, requested.Id);
        var current = desktop.List().Single(d => d.Id == requested.Id);
        var explorer = new ExplorerWindows(desktop);
        var captured = explorer.Capture(current.Id);
        if (captured.Blockers.Length > 0)
            throw new InvalidOperationException(Report("These windows need a supported restore method before this desktop can be saved.", captured.Blockers));

        var saved = new Session(row.Session?.Id ?? Guid.NewGuid(), current.Name, current.Id, current.Order,
            captured.Explorer.Select(w => w.Folder).ToArray());
        if (desktop.Current != current.Id)
            throw new InvalidOperationException("The desktop changed before the snapshot could be committed.");

        // An interrupted close leaves the catalog pointing at the surviving desktop and
        // exposes Retry Restore. It never resumes closing windows automatically.
        store.Put(saved with { RestorePending = close });
        if (!close) return;

        var remaining = captured.Explorer.ToList();
        while (remaining.Count > 0)
        {
            var candidate = remaining[0];
            if (desktop.Current != current.Id)
                throw new InvalidOperationException("The desktop changed. The snapshot was saved. Closing stopped.");

            var live = explorer.Capture(current.Id, includeLayout: false);
            bool inventoriesMatch = live.Blockers.Length == 0 && live.Explorer.Length == remaining.Count &&
                remaining.All(expected => live.Explorer.Any(actual => Matches(expected, actual)));
            if (!inventoriesMatch)
                throw new InvalidOperationException("The windows changed after saving. Closing stopped and the snapshot is available.");

            if (!explorer.RequestClose(candidate))
                throw new InvalidOperationException($"Explorer did not accept the close request for {candidate.Folder.Path}.");

            var watch = Stopwatch.StartNew();
            while (explorer.SameWindow(candidate) && watch.Elapsed < TimeSpan.FromSeconds(6))
                await Task.Delay(100);

            if (explorer.SameWindow(candidate))
                throw new InvalidOperationException($"Explorer kept {candidate.Folder.Path} open. The desktop and snapshot were kept.");
            remaining.RemoveAt(0);
        }

        var fallback = desktop.List().Where(d => d.Id != current.Id).OrderBy(d => Math.Abs(d.Order - current.Order))
            .FirstOrDefault()?.Id ?? desktop.Create();

        if (desktop.Current != current.Id)
            throw new InvalidOperationException("The desktop changed. The snapshot was saved and the native desktop was kept.");

        var last = explorer.Capture(current.Id, includeLayout: false);
        if (last.Explorer.Length != 0 || last.Blockers.Length != 0)
            throw new InvalidOperationException("A window is still open. The desktop and snapshot were kept.");

        desktop.Remove(current.Id, fallback);
        if (desktop.List().Any(d => d.Id == current.Id))
            throw new InvalidOperationException("Windows kept the native desktop. The snapshot is available.");

        store.Put(saved with { DesktopId = null, RestorePending = false });
    }

    private static async Task SwitchTo(VirtualDesktops desktop, Guid target)
    {
        if (desktop.Current != target)
            desktop.Switch(target);
        var watch = Stopwatch.StartNew();
        while (desktop.Current != target && watch.Elapsed < TimeSpan.FromSeconds(3))
            await Task.Delay(80);
        if (desktop.Current != target)
            throw new InvalidOperationException("Windows did not switch to the requested desktop.");
    }

    private static async Task<ExplorerWindow> WaitForNewFolder(ExplorerWindows explorer, VirtualDesktops desktop,
        Guid target, string path, HashSet<nint> before)
    {
        var watch = Stopwatch.StartNew();
        while (watch.Elapsed < TimeSpan.FromSeconds(10))
        {
            if (desktop.Current != target)
                throw new InvalidOperationException("The desktop changed while Explorer was opening.");
            var matches = explorer.Capture(target, includeLayout: false).Explorer
                .Where(w => !before.Contains(w.Handle) && SamePath(w.Folder.Path, path)).ToArray();
            if (matches.Length == 1) return matches[0];
            if (matches.Length > 1)
                throw new InvalidOperationException("More than one matching Explorer window appeared.");
            await Task.Delay(220);
        }

        throw new InvalidOperationException("A new Explorer window on the target desktop could not be verified.");
    }

    private static bool Matches(ExplorerWindow expected, ExplorerWindow actual) =>
        expected.Handle == actual.Handle && expected.ProcessId == actual.ProcessId && expected.ThreadId == actual.ThreadId &&
        SamePath(expected.Folder.Path, actual.Folder.Path);

    private static bool SamePath(string left, string right) =>
        string.Equals(Path.TrimEndingDirectorySeparator(left), Path.TrimEndingDirectorySeparator(right), StringComparison.OrdinalIgnoreCase);

    private static string Report(string message, IEnumerable<string> items)
    {
        var lines = items.Distinct().ToArray();
        return message + Environment.NewLine + string.Join(Environment.NewLine, lines.Take(8)) +
            (lines.Length > 8 ? $"{Environment.NewLine}And {lines.Length - 8} more." : "");
    }
}
