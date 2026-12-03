using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Microsoft.Win32;

namespace WindowsSessions;

internal static class BrowserWire
{
    public const string ExtensionOrigin = "chrome-extension://akegonbmhekficiogpniaidgcichohog/";
    public const string PipeName = "WindowsSessions.BrowserBridge.2";
    public const int MaxBytes = 1024 * 1024 - 8192;

    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        IgnoreReadOnlyProperties = true
    };

    public static async Task<JsonObject> Read(Stream pipe, CancellationToken cancellation)
    {
        var header = new byte[4];
        await pipe.ReadExactlyAsync(header, cancellation).ConfigureAwait(false);
        int length = BinaryPrimitives.ReadInt32LittleEndian(header);
        if (length is < 1 or > MaxBytes) throw new InvalidDataException("Invalid browser message size.");
        var bytes = new byte[length];
        await pipe.ReadExactlyAsync(bytes, cancellation).ConfigureAwait(false);
        return JsonNode.Parse(bytes) as JsonObject ?? throw new InvalidDataException("Invalid browser message.");
    }

    public static async Task Write(Stream pipe, object message, CancellationToken cancellation)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(message, Json);
        if (bytes.Length > MaxBytes) throw new InvalidDataException("Browser message is too large.");
        var header = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(header, bytes.Length);
        await pipe.WriteAsync(header, cancellation).ConfigureAwait(false);
        await pipe.WriteAsync(bytes, cancellation).ConfigureAwait(false);
        await pipe.FlushAsync(cancellation).ConfigureAwait(false);
    }

    public static string RegisterHost()
    {
        var executable = Environment.ProcessPath ?? throw new InvalidOperationException("The program path is unavailable.");
        var browser = Path.Combine(Path.GetDirectoryName(executable)!, "browser");
        if (!File.Exists(Path.Combine(browser, "manifest.json")))
            throw new InvalidOperationException("Extract the browser folder alongside WindowsSessions.exe.");

        var folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Windows Sessions");
        Directory.CreateDirectory(folder);
        var manifest = Path.Combine(folder, "browser-host.json");
        var document = new
        {
            name = "com.windows_sessions.browser",
            description = "Windows Sessions browser bridge",
            path = executable,
            type = "stdio",
            allowed_origins = new[] { ExtensionOrigin }
        };
        File.WriteAllText(manifest, JsonSerializer.Serialize(document, Json));
        foreach (string vendor in new[] { @"Google\Chrome", @"Microsoft\Edge", "Opera Software" })
        {
            using var key = Registry.CurrentUser.CreateSubKey($@"Software\{vendor}\NativeMessagingHosts\{document.name}");
            key.SetValue("", manifest, RegistryValueKind.String);
        }

        return browser;
    }

    public static async Task RunHost(string[] args)
    {
        using var input = Console.OpenStandardInput();
        using var output = Console.OpenStandardOutput();
        using var pipe = new NamedPipeClientStream(".", PipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        try
        {
            var greeting = await Read(input, timeout.Token).ConfigureAwait(false);
            await pipe.ConnectAsync(timeout.Token).ConfigureAwait(false);
            string? flag = args.FirstOrDefault(x => x.StartsWith("--parent-window=", StringComparison.Ordinal));
            greeting["parent"] = flag is not null && long.TryParse(flag.AsSpan(16), out long parent) ? parent : 0;
            await Write(pipe, greeting, timeout.Token).ConfigureAwait(false);
            if (greeting["kind"]?.GetValue<string>() == "map")
                await Write(output, await Read(pipe, timeout.Token).ConfigureAwait(false), timeout.Token).ConfigureAwait(false);
            else
                await Task.WhenAny(input.CopyToAsync(pipe), pipe.CopyToAsync(output)).ConfigureAwait(false);
        }
        catch (Exception error) when (error is IOException or TimeoutException or OperationCanceledException or JsonException or InvalidOperationException)
        {
            // Native messaging treats EOF as an unavailable host and the extension retries.
        }
    }
}

internal sealed record BrowserHandle(nint Handle, uint ProcessId, uint ThreadId, string Executable, long ProcessStart);
internal sealed record BrowserCapture(BrowserHandle Window, Guid Profile, int BrowserId, BrowserContent Content, string? ProfileDirectory, WindowLayout? Layout);

internal sealed class BrowserBridge : IDisposable
{
    private readonly CancellationTokenSource shutdown = new();
    private readonly ConcurrentDictionary<Guid, BrowserClient> clients = new();
    private readonly ConcurrentDictionary<nint, Registration> windows = new();

    public BrowserBridge() => _ = Accept(shutdown.Token);

    private async Task Accept(CancellationToken cancellation)
    {
        while (!cancellation.IsCancellationRequested)
        {
            var pipe = new NamedPipeServerStream(BrowserWire.PipeName, PipeDirection.InOut,
                NamedPipeServerStream.MaxAllowedServerInstances, PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            try { await pipe.WaitForConnectionAsync(cancellation).ConfigureAwait(false); }
            catch (OperationCanceledException) { pipe.Dispose(); return; }
            _ = Connect(pipe, cancellation);
        }
    }

    private async Task Connect(NamedPipeServerStream pipe, CancellationToken cancellation)
    {
        bool retained = false;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            var message = await BrowserWire.Read(pipe, timeout.Token).ConfigureAwait(false);
            if (!Guid.TryParse(message["profile"]?.GetValue<string>(), out Guid profile) || profile == Guid.Empty)
                return;
            switch (message["kind"]?.GetValue<string>())
            {
                case "ready":
                    var client = new BrowserClient(pipe, cancellation);
                    while (!clients.TryAdd(profile, client))
                    {
                        if (clients.TryRemove(profile, out var old)) old.Dispose();
                    }
                    retained = true;
                    try { await client.Receive().ConfigureAwait(false); }
                    finally
                    {
                        clients.TryRemove(new KeyValuePair<Guid, BrowserClient>(profile, client));
                        client.Dispose();
                    }
                    break;
                case "map":
                    var handle = new IntPtr(message["parent"]?.GetValue<long>() ?? 0);
                    int id = message["window"]?.GetValue<int>() ?? -1;
                    var native = ExplorerWindows.ReadBrowser(handle);
                    var directory = message["directory"]?.GetValue<string>();
                    if (native is null || id < 0 || !BrowserState.ValidProfileDirectory(directory))
                    {
                        await BrowserWire.Write(pipe, new { error = "Could not verify this native browser window." }, timeout.Token)
                            .ConfigureAwait(false);
                        return;
                    }
                    var registration = new Registration(native, profile, id, directory);
                    windows[handle] = registration;
                    await BrowserWire.Write(pipe, new { ok = true }, timeout.Token).ConfigureAwait(false);
                    break;
            }
        }
        catch (Exception error) when (error is IOException or OperationCanceledException or JsonException or InvalidOperationException or ArgumentException)
        {
            // A malformed registration changes no live desktop state.
        }
        finally { if (!retained) pipe.Dispose(); }
    }

    public async Task<BrowserCapture> Capture(BrowserHandle handle, bool includeLayout)
    {
        if (!windows.TryGetValue(handle.Handle, out var mapped) || mapped.Window != handle)
            throw new InvalidOperationException("Link this window with the Windows Sessions browser extension.");

        var response = await Request(mapped.Profile, new { action = "capture", window = mapped.BrowserId });
        var content = response["content"]?.Deserialize<BrowserContent>(BrowserWire.Json);
        if (content is not { IsValid: true })
            throw new InvalidOperationException("One or more tabs or groups could not be preserved.");

        var layout = includeLayout ? ExplorerWindows.ReadLayout(handle.Handle) : null;
        if (includeLayout && layout is null)
            throw new InvalidOperationException("Browser window placement could not be captured.");

        return new BrowserCapture(handle, mapped.Profile, mapped.BrowserId, content, mapped.ProfileDirectory, layout);
    }

    public Task Track(BrowserCapture capture, Guid key) =>
        Request(capture.Profile, new { action = "track", window = capture.BrowserId, key });

    public async Task<BrowserHandle> Restore(BrowserState state, VirtualDesktops desktop, Guid target)
    {
        if (!clients.ContainsKey(state.Profile))
        {
            if (!File.Exists(state.Executable)) throw new FileNotFoundException("Browser installation was not found.");
            var start = new ProcessStartInfo(state.Executable) { UseShellExecute = false };
            start.ArgumentList.Add("--no-startup-window");
            if (!string.IsNullOrEmpty(state.ProfileDirectory))
                start.ArgumentList.Add("--profile-directory=" + state.ProfileDirectory);
            using var process = Process.Start(start);
            var timer = Stopwatch.StartNew();
            while (!clients.ContainsKey(state.Profile) && timer.Elapsed < TimeSpan.FromSeconds(9))
                await Task.Delay(180);
        }

        if (desktop.Current != target) throw new InvalidOperationException("The target desktop is no longer active.");
        string marker = Guid.NewGuid().ToString("N");
        var before = ExplorerWindows.TopWindows();
        var reply = await Request(state.Profile, new { action = "prepare", key = state.Key, marker });
        int id = reply["window"]!.GetValue<int>();
        bool existing = reply["existing"]?.GetValue<bool>() == true;
        if (existing)
        {
            var known = windows.Values.Where(entry => entry.Profile == state.Profile && entry.BrowserId == id &&
                ExplorerWindows.ReadBrowser(entry.Window.Handle) == entry.Window && desktop.ForWindow(entry.Window.Handle) == target).ToArray();
            if (known.Length == 1)
            {
                var existingWindow = await Capture(known[0].Window, includeLayout: false);
                if (!state.Content.Matches(existingWindow.Content))
                    throw new InvalidOperationException("The linked browser window has changed since the save. Its current tabs were kept.");
                return known[0].Window;
            }
            throw new InvalidOperationException("The previously restored browser window is still open. Link it again on this desktop to continue.");
        }

        BrowserHandle? match = null;
        var watch = Stopwatch.StartNew();
        while (desktop.Current == target && watch.Elapsed < TimeSpan.FromSeconds(6))
        {
            var matches = ExplorerWindows.TopWindows().Where(handle => !before.Contains(handle) &&
                ExplorerWindows.Label(handle, "").StartsWith("Windows Sessions " + marker, StringComparison.Ordinal))
                .Select(ExplorerWindows.ReadBrowser).OfType<BrowserHandle>()
                .Where(window => string.Equals(window.Executable, state.Executable, StringComparison.OrdinalIgnoreCase) &&
                    desktop.ForWindow(window.Handle) == target).ToArray();
            if (matches.Length == 1) { match = matches[0]; break; }
            if (matches.Length > 1) break;
            await Task.Delay(100);
        }

        if (match is null || desktop.Current != target || desktop.ForWindow(match.Handle) != target)
        {
            await Request(state.Profile, new { action = "cancel", window = id, marker });
            throw new InvalidOperationException("A new browser window on the target desktop could not be verified.");
        }

        windows[match.Handle] = new Registration(match, state.Profile, id, state.ProfileDirectory);
        await Request(state.Profile, new { action = "populate", window = id, key = state.Key, marker, state.Content });
        return match;
    }

    private async Task<JsonObject> Request(Guid profile, object command)
    {
        if (!clients.TryGetValue(profile, out var client))
            throw new InvalidOperationException("Open the linked browser profile to reconnect its extension.");
        JsonObject reply;
        try { reply = await client.Request(command); }
        catch (Exception error) when (error is IOException or OperationCanceledException or JsonException or ObjectDisposedException or ChannelClosedException)
        {
            clients.TryRemove(new KeyValuePair<Guid, BrowserClient>(profile, client));
            client.Dispose();
            throw new InvalidOperationException("The browser extension disconnected. Open its profile and try again.", error);
        }
        if (reply["error"]?.GetValue<string>() is { } message) throw new InvalidOperationException(message);
        return reply;
    }

    public void Dispose()
    {
        shutdown.Cancel();
        foreach (var client in clients.Values) client.Dispose();
        shutdown.Dispose();
    }

    private sealed record Registration(BrowserHandle Window, Guid Profile, int BrowserId, string? ProfileDirectory);

    private sealed class BrowserClient(NamedPipeServerStream pipe, CancellationToken shutdown) : IDisposable
    {
        private readonly Channel<JsonObject> replies = Channel.CreateBounded<JsonObject>(1);

        public async Task Receive()
        {
            try
            {
                while (!shutdown.IsCancellationRequested)
                {
                    var reply = await BrowserWire.Read(pipe, shutdown).ConfigureAwait(false);
                    if (!replies.Writer.TryWrite(reply))
                        throw new InvalidDataException("Unexpected browser reply.");
                }
            }
            finally { replies.Writer.TryComplete(); }
        }

        public async Task<JsonObject> Request(object command)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(shutdown);
            timeout.CancelAfter(TimeSpan.FromSeconds(45));
            await BrowserWire.Write(pipe, command, timeout.Token).ConfigureAwait(false);
            return await replies.Reader.ReadAsync(timeout.Token).ConfigureAwait(false);
        }

        public void Dispose() => pipe.Dispose();
    }
}
