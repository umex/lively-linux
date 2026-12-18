using lively.Ipc;
using lively.Models;
using Tmds.DBus.Protocol;

namespace lively.Tests.Fakes;

/// <summary>In-memory <see cref="ICoreClient"/> that records calls; events are raised by the test.</summary>
public sealed class FakeCoreClient : ICoreClient
{
    public List<DisplayMonitor> Displays { get; set; } = [];
    public List<RunningWallpaper> Running { get; } = [];
    public List<(string Method, string Arg1, string Arg2)> Calls { get; } = [];

    /// <summary>When set, every recorded call (the ones in <see cref="Calls"/>) throws it.</summary>
    public Exception? CallError { get; set; }

    public bool Connected { get; private set; }

    /// <summary>Returned by GetPausedAsync.</summary>
    public bool Paused { get; set; }

    /// <summary>Returned by GetAutoPauseAsync.</summary>
    public List<string> AutoPause { get; set; } = [];

    public event EventHandler<CoreWallpaperChangedEventArgs>? WallpaperChanged;
    public event EventHandler? DisplaysChanged;
    public event EventHandler<CoreErrorEventArgs>? Error;
    public event EventHandler<bool>? PausedChanged;
    public event EventHandler<IReadOnlyList<string>>? AutoPauseChanged;
    public event EventHandler<CoreWallpaperUpdatedEventArgs>? WallpaperUpdated;
    public event EventHandler<CoreWallpaperDeletedEventArgs>? WallpaperDeleted;
    public event EventHandler<string>? WallpaperPropertiesChanged;
    public event EventHandler<SettingsModel>? SettingsChanged;
    public event EventHandler? Quitting;
    public event EventHandler<bool>? AvailableChanged;

    public void RaiseWallpaperChanged(string display, string? folder) => WallpaperChanged?.Invoke(this, new CoreWallpaperChangedEventArgs(display, folder));
    public void RaiseDisplaysChanged() => DisplaysChanged?.Invoke(this, EventArgs.Empty);
    public void RaiseError(string display, string message) => Error?.Invoke(this, new CoreErrorEventArgs(display, message));
    public void RaisePausedChanged(bool paused) => PausedChanged?.Invoke(this, paused);
    public void RaiseAutoPauseChanged(params string[] reasons) => AutoPauseChanged?.Invoke(this, reasons);
    public void RaiseWallpaperUpdated(string folder) => WallpaperUpdated?.Invoke(this, new CoreWallpaperUpdatedEventArgs(folder));
    public void RaiseWallpaperDeleted(string folder) => WallpaperDeleted?.Invoke(this, new CoreWallpaperDeletedEventArgs(folder));
    public void RaiseWallpaperPropertiesChanged(string display) => WallpaperPropertiesChanged?.Invoke(this, display);

    /// <summary>Raises SettingsChanged with a copy of <paramref name="settings"/>, as another client's SetSettings would.</summary>
    public void RaiseSettingsChanged(SettingsModel settings) => SettingsChanged?.Invoke(this, Copy(settings));
    public void RaiseQuitting() => Quitting?.Invoke(this, EventArgs.Empty);
    public void RaiseAvailableChanged(bool available) => AvailableChanged?.Invoke(this, available);

    public Task ConnectAsync(CancellationToken ct = default)
    {
        Connected = true;
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<DisplayMonitor>> GetDisplaysAsync() => Task.FromResult<IReadOnlyList<DisplayMonitor>>(Displays.ToList());

    /// <summary>When set, GetWallpapersAsync throws it.</summary>
    public Exception? GetWallpapersError { get; set; }

    public Task<IReadOnlyList<RunningWallpaper>> GetWallpapersAsync() =>
        GetWallpapersError != null
            ? Task.FromException<IReadOnlyList<RunningWallpaper>>(GetWallpapersError)
            : Task.FromResult<IReadOnlyList<RunningWallpaper>>(Running.ToList());

    public Task SetWallpaperAsync(string folder, string displayId) => Record("SetWallpaper", folder, displayId);

    public Task CloseWallpaperAsync(string displayId) => Record("CloseWallpaper", displayId);

    public Task CloseAllWallpapersAsync() => Record("CloseAllWallpapers");

    /// <summary>The core's settings: GetSettingsAsync returns a copy, SetSettingsAsync replaces them.</summary>
    public SettingsModel Settings { get; set; } = new();

    /// <summary>Number of GetSettingsAsync calls.</summary>
    public int GetSettingsCalls { get; private set; }

    /// <summary>
    /// When set, the next GetSettingsAsync reads the settings at once but replies only once it completes, like a reply
    /// still on its way; it is used once.
    /// </summary>
    public TaskCompletionSource? NextGetSettingsGate { get; set; }

    public Task<SettingsModel> GetSettingsAsync()
    {
        GetSettingsCalls++;
        var settings = Copy(Settings);
        if (NextGetSettingsGate is { } gate)
        {
            NextGetSettingsGate = null;
            return gate.Task.ContinueWith(_ => settings, TaskContinuationOptions.ExecuteSynchronously);
        }
        return Task.FromResult(settings);
    }

    /// <summary>
    /// When true, SetSettingsAsync raises SettingsChanged with the new settings before it completes, as the daemon
    /// sends the signal before its reply.
    /// </summary>
    public bool SignalSetSettings { get; set; }

    /// <summary>When set, SetSettingsAsync waits for it before it replaces <see cref="Settings"/>.</summary>
    public TaskCompletionSource? SetSettingsGate { get; set; }

    /// <summary>Recorded as ("SetSettings", WallpaperVolume, "").</summary>
    public async Task SetSettingsAsync(SettingsModel settings)
    {
        // Recorded (and CallError taken) at once; a failure is reported once the gate opens.
        var call = Record("SetSettings", settings.WallpaperVolume.ToString(System.Globalization.CultureInfo.InvariantCulture));
        if (SetSettingsGate is { } gate)
        {
            await gate.Task;
        }
        await call;
        Settings = Copy(settings);
        if (SignalSetSettings)
        {
            RaiseSettingsChanged(Settings);
        }
    }

    private static SettingsModel Copy(SettingsModel settings) =>
        Newtonsoft.Json.JsonConvert.DeserializeObject<SettingsModel>(Newtonsoft.Json.JsonConvert.SerializeObject(settings))!;

    public Task SetPausedAsync(bool paused) => Record("SetPaused", paused.ToString());

    public Task<bool> GetPausedAsync() => Task.FromResult(Paused);

    /// <summary>When set, GetAutoPauseAsync throws it.</summary>
    public Exception? GetAutoPauseError { get; set; }

    public Task<IReadOnlyList<string>> GetAutoPauseAsync() =>
        GetAutoPauseError != null
            ? Task.FromException<IReadOnlyList<string>>(GetAutoPauseError)
            : Task.FromResult<IReadOnlyList<string>>(AutoPause.ToList());

    /// <summary>Returned by ImportVideoAsync, ImportWebAsync, AddUrlAsync and ImportPackageAsync.</summary>
    public string ImportResultFolder { get; set; } = "";

    public async Task<string> ImportVideoAsync(string path)
    {
        await Record("ImportVideo", path);
        return ImportResultFolder;
    }

    public async Task<string> ImportWebAsync(string path)
    {
        await Record("ImportWeb", path);
        return ImportResultFolder;
    }

    public async Task<string> AddUrlAsync(string url)
    {
        await Record("AddUrl", url);
        return ImportResultFolder;
    }

    /// <summary>Returns <see cref="ImportResultFolder"/>.</summary>
    public async Task<string> ImportPackageAsync(string path)
    {
        await Record("ImportPackage", path);
        return ImportResultFolder;
    }

    public Task ExportWallpaperAsync(string folder, string path) => Record("ExportWallpaper", folder, path);

    public Task DeleteWallpaperAsync(string folder) => Record("DeleteWallpaper", folder);

    /// <summary>
    /// LivelyProperties.json text per display id, returned by GetWallpaperPropertiesAsync; a display without an
    /// entry fails with <see cref="CoreErrors.NoProperties"/> like the core.
    /// </summary>
    public Dictionary<string, string> Properties { get; } = [];

    /// <summary>Recorded as ("GetWallpaperProperties", display, "").</summary>
    public async Task<string> GetWallpaperPropertiesAsync(string displayId)
    {
        await Record("GetWallpaperProperties", displayId);
        return Properties.TryGetValue(displayId, out var json)
            ? json
            : throw new DBusErrorReplyException(CoreErrors.NoProperties, $"No wallpaper with properties on display \"{displayId}\".");
    }

    /// <summary>Recorded as ("SetWallpaperProperty", display, "name=valueJson").</summary>
    public Task SetWallpaperPropertyAsync(string displayId, string name, string valueJson) =>
        Record("SetWallpaperProperty", displayId, $"{name}={valueJson}");

    /// <summary>Recorded as ("ResetWallpaperProperties", display, "").</summary>
    public Task ResetWallpaperPropertiesAsync(string displayId) => Record("ResetWallpaperProperties", displayId);

    public Task QuitAsync() => Record("Quit");

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private Task Record(string method, string arg1 = "", string arg2 = "")
    {
        Calls.Add((method, arg1, arg2));
        return CallError != null ? Task.FromException(CallError) : Task.CompletedTask;
    }
}
