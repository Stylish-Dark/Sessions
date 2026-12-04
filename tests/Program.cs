using WindowsSessions;

var directory = Path.Combine(Path.GetTempPath(), "WindowsSessions-check-" + Guid.NewGuid());
try
{
    var store = new SessionStore(directory);
    Expect(store.Load().Sessions.Length == 0, "Empty installation");

    string folder = @"C:\Users\Example\Project";
    var layout = new WindowLayout(-500, 100, 800, 680, 3, @"\\.\DISPLAY2", 144);
    var session = new Session(Guid.NewGuid(), "Project", Guid.NewGuid(), 2, [new FolderState(folder, layout)]);
    store.Put(session);
    var loaded = new SessionStore(directory).Load().Sessions.Single();
    Expect(loaded.Id == session.Id && loaded.DesktopId == session.DesktopId && loaded.DesktopOrder == 2 &&
        loaded.Folders.Single() == session.Folders.Single(), "Durable snapshot round trip");

    store.Put(session with { DesktopId = null, Name = "Saved project" });
    loaded = store.Load().Sessions.Single();
    Expect(loaded.DesktopId is null && loaded.Name == "Saved project", "Closed binding round trip");
    var primary = Path.Combine(directory, "sessions.json");
    var backup = Path.Combine(directory, "sessions.previous.json");
    File.WriteAllText(primary, "{incomplete");
    loaded = store.Load().Sessions.Single();
    Expect(loaded.DesktopId == session.DesktopId, "Corrupt primary uses previous generation");

    var restore = session with { Name = "Recovered", DesktopId = Guid.NewGuid(), RestorePending = true };
    store.Put(restore);
    Expect(store.Load().Sessions.Single().RestorePending, "Interrupted restore flag round trip");
    File.WriteAllText(primary, "invalid again");
    Expect(store.Load().Sessions.Single().Name == session.Name, "Recovery write preserves previous valid backup");

    store.Put(restore);
    var other = new Session(Guid.NewGuid(), "Other", null, 0, []);
    store.Put(other);
    store.Delete(restore.Id);
    Expect(store.Load().Sessions.Single().Id == other.Id, "Delete affects only selected session");

    File.WriteAllText(primary, "{\"Version\":2,\"Sessions\":[]}");
    File.WriteAllText(backup, "bad backup");
    try
    {
        store.Put(session);
        throw new Exception("An unreadable catalog was overwritten.");
    }
    catch (InvalidDataException)
    {
        Expect(File.ReadAllText(backup) == "bad backup" && File.ReadAllText(primary).Contains("\"Version\":2"),
            "Unreadable state remains intact");
    }

    Expect(SafeFolder.IsPath(@"C:\") && SafeFolder.IsPath(folder) && !SafeFolder.IsPath(@"C:\folder,option") &&
        !SafeFolder.IsPath(@"\\server\share") && !SafeFolder.IsPath("file:///C:/folder") &&
        !SafeFolder.IsPath(null), "Folder argument policy");

    var browserDirectory = Path.Combine(directory, "browser");
    var browserStore = new SessionStore(browserDirectory);
    var tabs = new BrowserTab[] { new("https://example.com/a", true, true, -1),
        new("https://example.com/b", false, false, 3), new("windows-sessions:new-tab", false, false, -1) };
    var content = new BrowserContent(tabs, [new BrowserGroup(3, "Work", "blue", true)]);
    var browser = new BrowserState(Guid.NewGuid(), Guid.NewGuid(), @"C:\Program Files\Google\Chrome\Application\chrome.exe",
        "Profile 1", content, layout);
    Expect(browser.IsValid, "Browser snapshot validation");
    browserStore.Put(session with { Browsers = [browser] });
    var retrieved = browserStore.Load().Sessions.Single().Browsers!.Single();
    Expect(retrieved.Profile == browser.Profile && retrieved.Content.Tabs.SequenceEqual(tabs) &&
        retrieved.Content.Groups.SequenceEqual(content.Groups) && retrieved.Layout == layout, "Browser snapshot round trip");
    Expect(!(content with { Tabs = [new BrowserTab("javascript:alert(1)", false, true, -1)], Groups = [] }).IsValid &&
        !(content with { Groups = [] }).IsValid &&
        !(browser with { ProfileDirectory = @"..\Other" }).IsValid, "Invalid browser URLs, groups and profiles rejected");

    var target = Guid.NewGuid();
    var otherDesktop = Guid.NewGuid();
    var pinned = Guid.Parse("C2DDEA68-66F2-4CF9-8264-1BFD00FBBBAC");
    var windows = new ProcessWindow[]
    {
        new(1, target), new(1, target), new(2, target), new(2, otherDesktop),
        new(3, target), new(3, pinned), new(4, target), new(4, null),
        new(5, otherDesktop), new(6, target)
    };
    Expect(SuspensionSelection.OnDesktop(windows, target).SequenceEqual(new uint[] { 1, 6 }),
        "Suspend only processes whose observed windows belong to the target desktop");

    Console.WriteLine("All Windows Sessions storage checks passed.");
}
finally
{
    if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
}

static void Expect(bool condition, string name)
{
    if (!condition) throw new Exception("Failed: " + name);
    Console.WriteLine("PASS " + name);
}
