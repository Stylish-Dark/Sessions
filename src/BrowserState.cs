using System.Text.Json.Serialization;

namespace WindowsSessions;

internal sealed record BrowserTab(string Url, bool Pinned, bool Active, int Group);
internal sealed record BrowserGroup(int Id, string Title, string Color, bool Collapsed);
internal sealed record BrowserContent(BrowserTab[] Tabs, BrowserGroup[] Groups)
{
    [JsonIgnore]
    public bool IsValid =>
        Tabs is { Length: > 0 and <= 1000 } && Groups is { Length: <= 1000 } &&
        Tabs.All(tab => tab is not null && ValidUrl(tab.Url) && tab.Group >= -1 && (!tab.Pinned || tab.Group == -1)) &&
        Tabs.Count(tab => tab.Active) == 1 &&
        Groups.All(group => group is not null && group.Id >= 0 && group.Title is { Length: <= 4096 } &&
            group.Color is "grey" or "blue" or "red" or "yellow" or "green" or "pink" or "purple" or "cyan" or "orange") &&
        Groups.Select(group => group.Id).Distinct().Count() == Groups.Length &&
        Groups.All(group => Tabs.Any(tab => tab.Group == group.Id)) &&
        Tabs.All(tab => tab.Group == -1 || Groups.Any(group => group.Id == tab.Group));

    public bool Matches(BrowserContent other)
    {
        if (Tabs.Length != other.Tabs.Length || Groups.Length != other.Groups.Length) return false;
        var map = new Dictionary<int, int>();
        for (int i = 0; i < Tabs.Length; i++)
        {
            var expected = Tabs[i];
            var current = other.Tabs[i];
            if (expected.Url != current.Url || expected.Pinned != current.Pinned || expected.Active != current.Active)
                return false;
            if (expected.Group < 0 || current.Group < 0)
            {
                if (expected.Group != current.Group) return false;
                continue;
            }
            if (!map.TryAdd(expected.Group, current.Group) && map[expected.Group] != current.Group)
                return false;
        }
        return map.Values.Distinct().Count() == map.Count && Groups.All(group =>
            other.Groups.Contains(group with { Id = map[group.Id] }));
    }

    private static bool ValidUrl(string? url) =>
        url is { Length: <= 65536 } &&
        (url is "about:blank" or "windows-sessions:new-tab" || Uri.TryCreate(url, UriKind.Absolute, out var uri) &&
            (uri.Scheme == "http" || uri.Scheme == "https") && uri.Host.Length > 0);
}

internal sealed record BrowserState(Guid Key, Guid Profile, string Executable, string? ProfileDirectory, BrowserContent Content, WindowLayout Layout)
{
    [JsonIgnore]
    public bool IsValid => Key != Guid.Empty && Profile != Guid.Empty && IsExecutable(Executable) &&
        ValidProfileDirectory(ProfileDirectory) && Content is { IsValid: true } &&
        Layout is { Width: > 0, Height: > 0 };

    public static bool IsExecutable(string? path)
    {
        if (path is null || !SafeFolder.IsPath(path)) return false;
        string name = path[(path.LastIndexOf('\\') + 1)..].ToLowerInvariant();
        return name is "chrome.exe" or "msedge.exe" or "opera.exe";
    }

    public static bool ValidProfileDirectory(string? value) =>
        string.IsNullOrEmpty(value) ||
        value.Length <= 64 && value.All(character => char.IsAsciiLetterOrDigit(character) || character is ' ' or '_' or '-');
}
