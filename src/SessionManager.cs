using System.IO;
using System.Diagnostics;

namespace WindowsSessions;

internal sealed record DesktopRow(DesktopInfo? Desktop, Session? Session)
{
    public string Name => Desktop?.Name ?? Session!.Name;
    public string State => Desktop is null ? "Saved" : Session?.RestorePending == true ? "Restore incomplete" : "Open";
}

internal sealed class SessionManager(SessionStore store, BrowserBridge browser)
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

        foreach (var state in saved.Browsers ?? [])
        {
            try
            {
                var restored = await browser.Restore(state, desktop, target);
                if (ExplorerWindows.ReadBrowser(restored.Handle) != restored || desktop.ForWindow(restored.Handle) != target ||
                    !ExplorerWindows.ApplyLayout(restored.Handle, state.Layout))
                    failures.Add("Browser window placement could not be restored.");
            }
            catch (Exception error) when (error is IOException or InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                failures.Add($"{Path.GetFileName(state.Executable)} — {error.Message}");
            }
        }

        if (failures.Count != 0)
            throw new InvalidOperationException(Report("Restore incomplete. The saved session is still available.", failures));

        store.Put(saved with { DesktopId = target, RestorePending = false });
    }

    public async Task<bool> Save(DesktopRow row, bool close, Func<bool>? confirmBrowserClose = null)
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

        var browserWindows = new List<BrowserCapture>();
        foreach (var window in captured.Browsers)
            browserWindows.Add(await browser.Capture(window, includeLayout: true));

        if (close && browserWindows.Count > 0 && confirmBrowserClose?.Invoke() != true)
            return false;

        var browserStates = new List<BrowserState>();
        foreach (var window in browserWindows)
        {
            var key = Guid.NewGuid();
            await browser.Track(window, key);
            browserStates.Add(new BrowserState(key, window.Profile, window.Window.Executable,
                window.ProfileDirectory, window.Content, window.Layout!));
        }

        var saved = new Session(row.Session?.Id ?? Guid.NewGuid(), current.Name, current.Id, current.Order,
            captured.Explorer.Select(w => w.Folder).ToArray(), Browsers: browserStates.ToArray());
        if (desktop.Current != current.Id)
            throw new InvalidOperationException("The desktop changed before the snapshot could be committed.");

        // An interrupted close leaves the catalog pointing at the surviving desktop and
        // exposes Retry Restore. It never resumes closing windows automatically.
        store.Put(saved with { RestorePending = close });
        if (!close) return true;

        var remaining = captured.Explorer.ToList();
        while (remaining.Count > 0 || browserWindows.Count > 0)
        {
            if (desktop.Current != current.Id)
                throw new InvalidOperationException("The desktop changed. The snapshot was saved. Closing stopped.");

            var live = explorer.Capture(current.Id, includeLayout: false);
            if (live.Blockers.Length != 0 || live.Explorer.Length != remaining.Count ||
                !remaining.All(expected => live.Explorer.Any(actual => Matches(expected, actual))) ||
                live.Browsers.Length != browserWindows.Count ||
                !browserWindows.All(expected => live.Browsers.Contains(expected.Window)))
                throw new InvalidOperationException("The windows changed after saving. Closing stopped and the snapshot is available.");

            if (browserWindows.Count > 0)
            {
                var candidate = browserWindows[0];
                var actual = await browser.Capture(candidate.Window, includeLayout: false);
                if (actual.Profile != candidate.Profile || actual.BrowserId != candidate.BrowserId ||
                    !actual.Content.Tabs.SequenceEqual(candidate.Content.Tabs) ||
                    !actual.Content.Groups.SequenceEqual(candidate.Content.Groups) ||
                    desktop.Current != current.Id || desktop.ForWindow(candidate.Window.Handle) != current.Id)
                    throw new InvalidOperationException("Browser tabs or desktop membership changed. Closing stopped.");

                await CloseWindow(() => ExplorerWindows.RequestClose(candidate.Window),
                    () => ExplorerWindows.ReadBrowser(candidate.Window.Handle) == candidate.Window,
                    "The browser kept a window open. Check any prompts and retry the saved session.");
                browserWindows.RemoveAt(0);
                continue;
            }

            var folder = remaining[0];
            if (desktop.ForWindow(folder.Handle) != current.Id)
                throw new InvalidOperationException("An Explorer window changed desktops. Closing stopped.");
            await CloseWindow(() => explorer.RequestClose(folder), () => explorer.SameWindow(folder),
                $"Explorer kept {folder.Folder.Path} open. The desktop and snapshot were kept.");
            remaining.RemoveAt(0);
        }

        var fallback = desktop.List().Where(d => d.Id != current.Id).OrderBy(d => Math.Abs(d.Order - current.Order))
            .FirstOrDefault()?.Id ?? desktop.Create();

        if (desktop.Current != current.Id)
            throw new InvalidOperationException("The desktop changed. The snapshot was saved and the native desktop was kept.");

        var last = explorer.Capture(current.Id, includeLayout: false);
        if (last.Explorer.Length != 0 || last.Browsers.Length != 0 || last.Blockers.Length != 0)
            throw new InvalidOperationException("A window is still open. The desktop and snapshot were kept.");

        desktop.Remove(current.Id, fallback);
        if (desktop.List().Any(d => d.Id == current.Id))
            throw new InvalidOperationException("Windows kept the native desktop. The snapshot is available.");

        store.Put(saved with { DesktopId = null, RestorePending = false });
        return true;
    }

    private static async Task CloseWindow(Func<bool> request, Func<bool> stillOpen, string message)
    {
        if (!request()) throw new InvalidOperationException(message);
        var watch = Stopwatch.StartNew();
        while (stillOpen() && watch.Elapsed < TimeSpan.FromSeconds(8))
            await Task.Delay(100);

        if (stillOpen()) throw new InvalidOperationException(message);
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
