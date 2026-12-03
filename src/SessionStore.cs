using System.IO;
using System.Text.Json;

namespace WindowsSessions;

internal sealed record FolderState(string Path, WindowLayout? Layout);
internal sealed record WindowLayout(int Left, int Top, int Width, int Height, int Show, string Monitor, uint Dpi);
internal sealed record Session(Guid Id, string Name, Guid? DesktopId, int DesktopOrder, FolderState[] Folders, bool RestorePending = false, BrowserState[]? Browsers = null);
internal sealed record Catalog(int Version, Session[] Sessions);

internal sealed class SessionStore(string directory)
{
    private readonly string path = Path.Combine(directory, "sessions.json");
    private readonly string backup = Path.Combine(directory, "sessions.previous.json");

    public Catalog Load()
    {
        // Only an absent catalog and backup constitute a new installation.
        try { return Read(path); }
        catch (FileNotFoundException) when (!File.Exists(backup)) { return new Catalog(1, []); }
        catch (DirectoryNotFoundException) when (!Directory.Exists(directory)) { return new Catalog(1, []); }
        catch (Exception primary) when (primary is IOException or JsonException or InvalidDataException)
        {
            try { return Read(backup); }
            catch (Exception secondary) when (secondary is IOException or JsonException or InvalidDataException)
            {
                throw new InvalidDataException("The saved catalog and its previous copy could not be read.", new AggregateException(primary, secondary));
            }
        }
    }

    private static Catalog Read(string file)
    {
        using var stream = File.OpenRead(file);
        var catalog = JsonSerializer.Deserialize<Catalog>(stream);
        if (catalog is not { Version: 1, Sessions: not null } ||
            catalog.Sessions.Any(s => s is null || s.Id == Guid.Empty || string.IsNullOrWhiteSpace(s.Name) ||
                s.DesktopId == Guid.Empty || s.DesktopOrder < 0 || s.Folders is null ||
                s.Browsers?.Any(b => b is not { IsValid: true }) == true ||
                s.Browsers?.Select(b => b.Key).Distinct().Count() < s.Browsers?.Length ||
                s.Folders.Any(f => f is null || !SafeFolder.IsPath(f.Path) ||
                    f.Layout is { } rect && (rect.Width <= 0 || rect.Height <= 0))) ||
            catalog.Sessions.Select(s => s.Id).Distinct().Count() != catalog.Sessions.Length ||
            catalog.Sessions.Where(s => s.DesktopId.HasValue).GroupBy(s => s.DesktopId).Any(g => g.Count() > 1))
            throw new InvalidDataException("Invalid or unsupported Windows Sessions catalog.");
        return catalog;
    }

    public void Put(Session session)
    {
        var current = Load().Sessions;
        Write(new Catalog(1, current.Where(s => s.Id != session.Id).Append(session).ToArray()));
    }

    public void Delete(Guid id) =>
        Write(new Catalog(1, Load().Sessions.Where(s => s.Id != id).ToArray()));

    private void Write(Catalog catalog)
    {
        Directory.CreateDirectory(directory);
        var temporary = Path.Combine(directory, $".{Guid.NewGuid():N}.tmp");
        try
        {
            using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(file, catalog);
                file.Flush(flushToDisk: true);
            }

            if (!File.Exists(path))
            {
                File.Move(temporary, path);
                return;
            }

            // A recovered read must not replace the last good backup with the corrupt primary.
            bool validPrimary;
            try { Read(path); validPrimary = true; }
            catch (Exception error) when (error is IOException or JsonException or InvalidDataException) { validPrimary = false; }
            File.Replace(temporary, path, validPrimary ? backup : null);
        }
        finally
        {
            if (File.Exists(temporary))
                File.Delete(temporary);
        }
    }
}

internal static class SafeFolder
{
    // Accept ordinary drive-letter folders only. Explorer shell URLs and command-like strings
    // require a different adapter. Reject quote/comma issues before building Explorer's arguments.
    public static bool IsPath(string? path) =>
        path is { Length: >= 3 } && char.IsAsciiLetter(path[0]) && path[1] == ':' && path[2] == '\\' &&
        path.IndexOfAny(['"', ',', '\0', '\r', '\n', '/', '<', '>', '|', '?', '*']) < 0 &&
        !path.AsSpan(2).Contains(':');
}
