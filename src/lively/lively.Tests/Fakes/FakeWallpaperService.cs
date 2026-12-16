using lively.Common;
using lively.Core.Wallpapers;
using lively.Models;

namespace lively.Tests.Fakes;

/// <summary>
/// An <see cref="IWallpaperService"/> with no players behind it: tests set the running wallpapers, the paused state and
/// the automatic pause reasons and raise the events; the calls the tray makes are counted.
/// </summary>
internal sealed class FakeWallpaperService : IWallpaperService
{
    private readonly object gate = new();
    private readonly List<IWallpaperPlayer> wallpapers = [];
    private volatile bool paused;
    private IReadOnlySet<string> autoPauseReasons = new SortedSet<string>(StringComparer.Ordinal);
    private int closeAllCalls;
    private readonly List<bool> setPausedCalls = [];

    public IReadOnlyList<IWallpaperPlayer> Wallpapers
    {
        get
        {
            lock (gate)
            {
                return wallpapers.ToList();
            }
        }
    }

    public bool IsPaused => paused;

    public IReadOnlySet<string> AutoPauseReasons
    {
        get
        {
            lock (gate)
            {
                return autoPauseReasons;
            }
        }
    }

    public int Volume => 0;

    public int CloseAllCalls => Volatile.Read(ref closeAllCalls);

    public bool[] SetPausedCalls
    {
        get
        {
            lock (gate)
            {
                return setPausedCalls.ToArray();
            }
        }
    }

    public event EventHandler<WallpaperChangedEventArgs>? WallpaperChanged;

    public event EventHandler<WallpaperErrorEventArgs>? WallpaperError { add { } remove { } }

    public event EventHandler<bool>? PausedChanged;

    public event EventHandler<IReadOnlyList<string>>? AutoPauseChanged;

    public event EventHandler<WallpaperUpdatedEventArgs>? WallpaperUpdated { add { } remove { } }

    /// <summary>Starts a fake wallpaper on <paramref name="displayId"/> and raises WallpaperChanged, as a SetWallpaper does.</summary>
    public void Run(string displayId, string folder = "/library/rain")
    {
        var model = new LibraryModel(new LivelyInfoModel { Title = "Rain", Type = WallpaperType.video, FileName = "rain.mp4" }, folder);
        var display = new DisplayMonitor { Id = displayId };
        lock (gate)
        {
            wallpapers.Add(new FakeWallpaperPlayer(model, display));
            WallpaperChanged?.Invoke(this, new WallpaperChangedEventArgs(displayId, folder));
        }
    }

    /// <summary>Sets the paused state and raises PausedChanged on a change, with the lock held like the real service.</summary>
    public void SetPaused(bool value)
    {
        lock (gate)
        {
            if (paused == value)
            {
                return;
            }
            paused = value;
            PausedChanged?.Invoke(this, value);
        }
    }

    /// <summary>Sets the automatic pause reasons and raises AutoPauseChanged on a change, with the lock held.</summary>
    public Task SetAutoPauseReasonsAsync(IEnumerable<string> reasons)
    {
        var next = new SortedSet<string>(reasons, StringComparer.Ordinal);
        lock (gate)
        {
            if (next.SetEquals(autoPauseReasons))
            {
                return Task.CompletedTask;
            }
            autoPauseReasons = next;
            AutoPauseChanged?.Invoke(this, next.ToArray());
        }
        return Task.CompletedTask;
    }

    public Task SetPausedAsync(bool value)
    {
        lock (gate)
        {
            setPausedCalls.Add(value);
        }
        SetPaused(value);
        return Task.CompletedTask;
    }

    public Task CloseAllWallpapersAsync()
    {
        Interlocked.Increment(ref closeAllCalls);
        List<string> closed;
        lock (gate)
        {
            closed = wallpapers.Select(p => p.Screen.Id).ToList();
            wallpapers.Clear();
            foreach (var id in closed)
            {
                WallpaperChanged?.Invoke(this, new WallpaperChangedEventArgs(id, null));
            }
        }
        return Task.CompletedTask;
    }

    public Task SetWallpaperAsync(LibraryModel model, DisplayMonitor display, CancellationToken ct = default) => throw new NotSupportedException();

    public Task CloseWallpaperAsync(string displayId) => throw new NotSupportedException();

    public Task CloseFolderAsync(string folderPath) => throw new NotSupportedException();

    public Task RestoreWallpaperAsync(CancellationToken ct = default) => Task.CompletedTask;

    public Task SetVolumeAsync(int volume) => Task.CompletedTask;

    public Task ShutdownAsync() => Task.CompletedTask;
}
