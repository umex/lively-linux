using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using lively.Core.Display;
using lively.Core.Library;
using lively.Core.Settings;
using lively.Models;

namespace lively.Core.Wallpapers
{
    public sealed class WallpaperService : IWallpaperService
    {
        private static readonly NLog.Logger Logger = NLog.LogManager.GetCurrentClassLogger();

        private readonly IDisplayManager displayManager;
        private readonly IWallpaperPlayerFactory playerFactory;
        private readonly IWallpaperLayoutStore layoutStore;
        private readonly ISettingsService? settings;
        // Null without CoreOptions: no thumbnails are made.
        private readonly WebThumbnails? thumbnails;
        // Serializes every mutation (set, close, restore, display and exit handling).
        private readonly SemaphoreSlim gate = new(1, 1);
        // Guarded by its own lock so that Wallpapers can be read while a mutation is running.
        private readonly List<IWallpaperPlayer> players = [];
        private readonly List<WallpaperLayoutModel> layout;
        // The display manager's CompositorGeneration when each player was created.
        private readonly ConditionalWeakTable<IWallpaperPlayer, StrongBox<long>> startGenerations = new();
        private bool isShutdown;
        private int exitsHandled;
        // Written with the gate held, read without it.
        private volatile bool isPaused;
        private volatile ImmutableSortedSet<string> autoPauseReasons = ImmutableSortedSet.Create<string>(StringComparer.Ordinal);
        private volatile int volume;

        /// <param name="settings">
        /// Source of <see cref="SettingsModel.WallpaperVolume"/>; the volume follows its changes. Without it the
        /// wallpapers start muted.
        /// </param>
        /// <param name="options">
        /// Its <see cref="CoreOptions.WallpapersDirectory"/> is where web wallpapers get thumbnails made by their
        /// player. Without it no thumbnails are made.
        /// </param>
        public WallpaperService(IDisplayManager displayManager, IWallpaperPlayerFactory playerFactory, IWallpaperLayoutStore layoutStore,
            ISettingsService? settings = null, CoreOptions? options = null)
        {
            this.displayManager = displayManager;
            this.playerFactory = playerFactory;
            this.layoutStore = layoutStore;
            this.settings = settings;
            if (options != null)
            {
                thumbnails = new WebThumbnails(options.WallpapersDirectory);
                thumbnails.Updated += (_, folder) => RaiseUpdated(folder);
            }
            layout = layoutStore.Load().ToList();
            volume = Math.Clamp(settings?.Settings.WallpaperVolume ?? 0, 0, 100);
            displayManager.DisplaysChanged += OnDisplaysChanged;
            if (settings != null)
            {
                settings.SettingsChanged += OnSettingsChanged;
            }
        }

        public IReadOnlyList<IWallpaperPlayer> Wallpapers
        {
            get { lock (players) { return players.ToList(); } }
        }

        public bool IsPaused => isPaused;

        public IReadOnlySet<string> AutoPauseReasons => autoPauseReasons;

        public int Volume => volume;

        /// <summary>For tests: the unexpected player exits whose handling (and restore, if any) is over.</summary>
        internal int ExitsHandled => Volatile.Read(ref exitsHandled);

        /// <summary>Copy of the layout as currently intended (also what the layout file holds).</summary>
        public IReadOnlyList<WallpaperLayoutModel> Layout
        {
            get { lock (players) { return layout.Select(x => new WallpaperLayoutModel(x.DisplayId, x.LivelyInfoPath)).ToList(); } }
        }

        public event EventHandler<WallpaperChangedEventArgs>? WallpaperChanged;

        public event EventHandler<WallpaperErrorEventArgs>? WallpaperError;

        public event EventHandler<bool>? PausedChanged;

        public event EventHandler<IReadOnlyList<string>>? AutoPauseChanged;

        public event EventHandler<WallpaperUpdatedEventArgs>? WallpaperUpdated;

        public async Task SetWallpaperAsync(LibraryModel model, DisplayMonitor display, CancellationToken ct = default)
        {
            ArgumentNullException.ThrowIfNull(model);
            ArgumentNullException.ThrowIfNull(display);

            await gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                ThrowIfShutdown();
                DisplayMonitor current;
                if (display.Id == DisplayMonitor.SpanId)
                {
                    current = CurrentSpan()
                        ?? throw new ArgumentException("No display is connected to span.", nameof(display));
                    // Refused here, before SetCoreAsync closes the wallpapers the span would replace.
                    if (!WallpaperPlayerFactory.CanSpan(model.LivelyInfo.Type))
                    {
                        throw new WallpaperNotSupportedException(WallpaperPlayerFactory.CannotSpanMessage(model));
                    }
                }
                else
                {
                    current = displayManager.FindById(display.Id)
                        ?? throw new ArgumentException($"Display \"{display.Id}\" is not connected.", nameof(display));
                }
                // The model was read before this call waited for the gate; a DeleteWallpaper may have run meanwhile.
                if (!File.Exists(Path.Combine(model.LivelyInfoFolderPath, LibraryScanner.LivelyInfoFileName)))
                {
                    throw new WallpaperNotFoundException(
                        $"\"{model.LivelyInfoFolderPath}\" has no {LibraryScanner.LivelyInfoFileName} any more (it was deleted).");
                }
                await SetCoreAsync(model, current, ct).ConfigureAwait(false);
            }
            finally
            {
                gate.Release();
            }
        }

        public async Task CloseWallpaperAsync(string displayId)
        {
            ArgumentNullException.ThrowIfNull(displayId);

            await gate.WaitAsync().ConfigureAwait(false);
            try
            {
                ThrowIfShutdown();
                var player = Find(displayId);
                if (player != null)
                {
                    Remove(player);
                    await CloseQuietlyAsync(player).ConfigureAwait(false);
                }
                bool layoutChanged;
                lock (players)
                {
                    layoutChanged = layout.RemoveAll(x => x.DisplayId == displayId) > 0;
                }
                if (layoutChanged)
                {
                    SaveLayout();
                }
                if (player != null)
                {
                    RaiseChanged(displayId, null);
                }
            }
            finally
            {
                gate.Release();
            }
        }

        public async Task CloseAllWallpapersAsync()
        {
            await gate.WaitAsync().ConfigureAwait(false);
            try
            {
                ThrowIfShutdown();
                var closed = RemoveAll();
                await Task.WhenAll(closed.Select(CloseQuietlyAsync)).ConfigureAwait(false);
                bool layoutChanged;
                lock (players)
                {
                    layoutChanged = layout.Count > 0;
                    layout.Clear();
                }
                if (layoutChanged)
                {
                    SaveLayout();
                }
                foreach (var player in closed)
                {
                    RaiseChanged(player.Screen.Id, null);
                }
            }
            finally
            {
                gate.Release();
            }
        }

        public async Task CloseFolderAsync(string folderPath)
        {
            ArgumentException.ThrowIfNullOrEmpty(folderPath);
            var folder = NormalizeFolder(folderPath);

            await gate.WaitAsync().ConfigureAwait(false);
            try
            {
                ThrowIfShutdown();
                List<IWallpaperPlayer> closed;
                bool layoutChanged;
                lock (players)
                {
                    closed = players.Where(p => NormalizeFolder(p.Model.LivelyInfoFolderPath) == folder).ToList();
                    players.RemoveAll(closed.Contains);
                    layoutChanged = layout.RemoveAll(x => NormalizeFolder(x.LivelyInfoPath) == folder) > 0;
                }
                if (closed.Count > 0)
                {
                    Logger.Info($"Closing {folder} on {string.Join(", ", closed.Select(p => p.Screen.Id))}.");
                }
                await Task.WhenAll(closed.Select(CloseQuietlyAsync)).ConfigureAwait(false);
                if (layoutChanged)
                {
                    SaveLayout();
                }
                foreach (var player in closed)
                {
                    RaiseChanged(player.Screen.Id, null);
                }
            }
            finally
            {
                gate.Release();
            }
        }

        public async Task RestoreWallpaperAsync(CancellationToken ct = default)
        {
            await gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                ThrowIfShutdown();
                await RestoreCoreAsync(ct).ConfigureAwait(false);
            }
            finally
            {
                gate.Release();
            }
        }

        public async Task SetPausedAsync(bool paused)
        {
            await gate.WaitAsync().ConfigureAwait(false);
            try
            {
                ThrowIfShutdown();
                if (isPaused == paused)
                {
                    return;
                }
                var wasSuspended = IsSuspended;
                isPaused = paused;
                Logger.Info(paused ? "Pausing the wallpapers." : "Resuming the wallpapers.");
                ApplySuspendedLocked(wasSuspended);
                RaisePausedChanged(paused);
            }
            finally
            {
                gate.Release();
            }
        }

        public async Task SetAutoPauseReasonsAsync(IEnumerable<string> reasons)
        {
            ArgumentNullException.ThrowIfNull(reasons);
            var next = ImmutableSortedSet.CreateRange(StringComparer.Ordinal, reasons);

            await gate.WaitAsync().ConfigureAwait(false);
            try
            {
                ThrowIfShutdown();
                if (next.SetEquals(autoPauseReasons))
                {
                    return;
                }
                var wasSuspended = IsSuspended;
                autoPauseReasons = next;
                Logger.Debug(next.Count == 0 ? "No automatic pause reason." : "Automatic pause reasons: " + string.Join(", ", next) + ".");
                ApplySuspendedLocked(wasSuspended);
                RaiseAutoPauseChanged(next.ToArray());
            }
            finally
            {
                gate.Release();
            }
        }

        public Task SetVolumeAsync(int volume) => SetVolumeAsync(() => volume);

        /// <param name="read">Gives the volume once the gate is held.</param>
        private async Task SetVolumeAsync(Func<int> read)
        {
            await gate.WaitAsync().ConfigureAwait(false);
            try
            {
                ThrowIfShutdown();
                var value = Math.Clamp(read(), 0, 100);
                if (this.volume == value)
                {
                    return;
                }
                this.volume = value;
                Logger.Info($"Wallpaper volume {value}.");
                ForEachPlayer(p => p.SetVolume(value));
            }
            finally
            {
                gate.Release();
            }
        }

        public async Task ShutdownAsync()
        {
            await gate.WaitAsync().ConfigureAwait(false);
            try
            {
                if (isShutdown)
                {
                    return;
                }
                isShutdown = true;
                displayManager.DisplaysChanged -= OnDisplaysChanged;
                if (settings != null)
                {
                    settings.SettingsChanged -= OnSettingsChanged;
                }
                var closed = RemoveAll();
                Logger.Info($"Shutting down, closing {closed.Count} wallpaper(s).");
                await Task.WhenAll(closed.Select(CloseQuietlyAsync)).ConfigureAwait(false);
            }
            finally
            {
                gate.Release();
            }
        }

        #region core (called with the gate held)

        /// <summary>
        /// Starts <paramref name="model"/> on <paramref name="display"/>, replacing the wallpaper running there. The
        /// layout holds either one span entry or per-display entries: a span wallpaper replaces every per-display one and
        /// a per-display wallpaper replaces the span one, and those replaced wallpapers are forgotten.
        /// </summary>
        private async Task SetCoreAsync(LibraryModel model, DisplayMonitor display, CancellationToken ct)
        {
            var folder = model.LivelyInfoFolderPath;
            var isSpan = display.Id == DisplayMonitor.SpanId;
            var previous = Find(display.Id);
            // The wallpapers of the other kind (span or per-display), which this one replaces and forgets.
            List<IWallpaperPlayer> evicted;
            bool layoutChanged;
            lock (players)
            {
                evicted = players.Where(p => p != previous && (p.Screen.Id == DisplayMonitor.SpanId) != isSpan).ToList();
                players.RemoveAll(p => p == previous || evicted.Contains(p));
                // Forgotten now rather than once the new player has loaded: should it fail, the replaced wallpapers
                // are closed anyway, and a layout that still named them would bring them back on the next restore
                // next to the failed one, a mix of span and per-display wallpapers.
                layoutChanged = layout.RemoveAll(x => (x.DisplayId == DisplayMonitor.SpanId) != isSpan) > 0;
            }
            List<IWallpaperPlayer> closing = previous == null ? evicted : [.. evicted, previous];
            await Task.WhenAll(closing.Select(CloseQuietlyAsync)).ConfigureAwait(false);
            if (layoutChanged)
            {
                SaveLayout();
            }
            foreach (var closed in evicted)
            {
                RaiseChanged(closed.Screen.Id, null);
            }

            IWallpaperPlayer? player = null;
            var paused = IsSuspended;
            // Read before the player connects: should the compositor go away from here on, the value grows.
            var generation = displayManager.CompositorGeneration;
            try
            {
                player = playerFactory.Create(model, display, new PlaybackState(volume, paused));
                startGenerations.AddOrUpdate(player, new StrongBox<long>(generation));
                await player.ShowAsync(ct).ConfigureAwait(false);
            }
            catch (Exception e)
            {
                player?.Dispose();
                Logger.Error($"Failed to set {folder} on {display.Id}: {e.Message}");
                if (previous != null)
                {
                    RaiseChanged(display.Id, null);
                }
                if (e is not OperationCanceledException)
                {
                    RaiseError(display.Id, e);
                }
                throw;
            }

            if (paused)
            {
                // A player can only be suspended once it has loaded.
                player.Pause();
            }
            player.Exited += OnPlayerExited;
            lock (players)
            {
                players.Add(player);
            }

            lock (players)
            {
                var entry = layout.FirstOrDefault(x => x.DisplayId == display.Id);
                layoutChanged = entry == null || entry.LivelyInfoPath != folder;
                if (entry == null)
                {
                    layout.Add(new WallpaperLayoutModel(display.Id, folder));
                }
                else
                {
                    entry.LivelyInfoPath = folder;
                }
            }
            if (layoutChanged)
            {
                SaveLayout();
            }

            Logger.Info($"Wallpaper {folder} running on {display.Id}.");
            RaiseChanged(display.Id, folder);
            if (!paused)
            {
                // While paused the player shows a frozen still, possibly from before the page was drawn.
                thumbnails?.Request(player);
            }

            if (player.IsExited)
            {
                // Exited between the load and the subscription.
                OnPlayerExited(player, EventArgs.Empty);
            }
        }

        private async Task RestoreCoreAsync(CancellationToken ct)
        {
            List<WallpaperLayoutModel> entries;
            lock (players)
            {
                entries = layout.Select(x => new WallpaperLayoutModel(x.DisplayId, x.LivelyInfoPath)).ToList();
            }

            foreach (var entry in entries)
            {
                ct.ThrowIfCancellationRequested();
                var display = entry.DisplayId == DisplayMonitor.SpanId ? CurrentSpan() : displayManager.FindById(entry.DisplayId);
                if (display == null)
                {
                    Logger.Debug(entry.DisplayId == DisplayMonitor.SpanId
                        ? $"Restore: no display is connected to span, keeping {entry.LivelyInfoPath} for later."
                        : $"Restore: display {entry.DisplayId} is not connected, keeping {entry.LivelyInfoPath} for later.");
                    continue;
                }
                if (Find(entry.DisplayId) != null)
                {
                    continue;
                }
                var model = LibraryScanner.ScanFolder(entry.LivelyInfoPath);
                if (model == null)
                {
                    Logger.Warn($"Restore: {entry.LivelyInfoPath} is not a readable wallpaper, skipping {entry.DisplayId}.");
                    continue;
                }
                try
                {
                    await SetCoreAsync(model, display, ct).ConfigureAwait(false);
                }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    // Already logged and reported through WallpaperError; the layout entry stays.
                }
            }
        }

        #endregion

        #region background events

        private void OnPlayerExited(object? sender, EventArgs e)
        {
            if (sender is IWallpaperPlayer player)
            {
                _ = Task.Run(() => HandlePlayerExitAsync(player));
            }
        }

        /// <summary>
        /// A player that exited on its own is removed and reported; its layout entry stays. When the compositor went away
        /// since the player started, the wallpapers are restored: the player died with the compositor. Otherwise (a crash
        /// of its own) it stays stopped.
        /// </summary>
        /// <remarks>
        /// The wallpapers are also restored when the display manager notices that the compositor is back (DisplaysChanged),
        /// but that can come before this player's exit is handled, while it is still listed: hence the check here.
        /// <para>
        /// A player that outlives a new generation keeps the one it started under: one that reconnected to the new
        /// compositor, or one that connected to it before the display manager noticed the restart. Should it later crash
        /// on its own, it is started again once (with a second WallpaperError); its replacement has the current generation,
        /// so that is bounded to one restart. Moving survivors to the new generation would need to know they survived:
        /// when DisplaysChanged is handled, a player that died with the compositor can still be listed and running, and
        /// any wait for it to exit is a guess, so a miss would leave a wallpaper stopped, which is worse.
        /// </para>
        /// </remarks>
        private async Task HandlePlayerExitAsync(IWallpaperPlayer player)
        {
            var unexpected = false;
            await gate.WaitAsync().ConfigureAwait(false);
            try
            {
                // Players closed on purpose are removed before closing, so they are not found here.
                if (!Remove(player))
                {
                    return;
                }
                unexpected = true;
                player.Exited -= OnPlayerExited;
                thumbnails?.Forget(player);
                player.Dispose();
                var id = player.Screen.Id;
                Logger.Error($"Wallpaper player on {id} exited unexpectedly ({player.Model.LivelyInfoFolderPath}).");
                RaiseChanged(id, null);
                RaiseError(id, new WallpaperPlayerException($"Wallpaper player on {id} exited unexpectedly."));
            }
            catch (Exception ex)
            {
                Logger.Error("Handling player exit failed: " + ex);
            }
            finally
            {
                gate.Release();
            }

            try
            {
                if (unexpected)
                {
                    await RestoreAfterCompositorLossAsync(player).ConfigureAwait(false);
                }
            }
            catch (Exception ex)
            {
                Logger.Error("Restoring after a player exit failed: " + ex);
            }
            finally
            {
                if (unexpected)
                {
                    Interlocked.Increment(ref exitsHandled);
                }
            }
        }

        private async Task RestoreAfterCompositorLossAsync(IWallpaperPlayer player)
        {
            if (!startGenerations.TryGetValue(player, out var started))
            {
                return;
            }
            // Without the gate: the enumeration may wait for a compositor that is starting. A compositor that is gone
            // now is noticed here, and the display manager restores the wallpapers once it is back.
            displayManager.Refresh();
            if (displayManager.CompositorGeneration == started.Value)
            {
                return;
            }
            await gate.WaitAsync().ConfigureAwait(false);
            try
            {
                if (isShutdown)
                {
                    return;
                }
                Logger.Info($"The wallpaper on {player.Screen.Id} ended with the compositor it started under; restoring the wallpapers.");
                await RestoreCoreAsync(CancellationToken.None).ConfigureAwait(false);
            }
            finally
            {
                gate.Release();
            }
        }

        private void OnDisplaysChanged(object? sender, EventArgs e)
        {
            _ = Task.Run(HandleDisplaysChangedAsync);
        }

        private void OnSettingsChanged(object? sender, SettingsModel e)
        {
            // The event is synchronous; the volume is applied once the gate is free. Every change is queued, as the
            // applied volume may be older than a change that is still waiting (50, 30, 50 must end at 50).
            _ = ApplySettingsVolumeAsync();
        }

        private async Task ApplySettingsVolumeAsync()
        {
            try
            {
                // The settings' value when the gate is held: the last change wins, whatever order the waits end in.
                await SetVolumeAsync(() => settings!.Settings.WallpaperVolume).ConfigureAwait(false);
            }
            catch (ObjectDisposedException)
            {
                // Shut down meanwhile.
            }
            catch (Exception ex)
            {
                Logger.Error("Applying the wallpaper volume from the settings failed: " + ex);
            }
        }

        private async Task HandleDisplaysChangedAsync()
        {
            await gate.WaitAsync().ConfigureAwait(false);
            try
            {
                if (isShutdown)
                {
                    return;
                }
                // The span wallpaper covers the displays as they were when it started, so any change to them
                // restarts it (closed here, started again by the restore below with the new geometry).
                var span = Find(DisplayMonitor.SpanId);
                if (span != null)
                {
                    var current = CurrentSpan();
                    if (current == null || !span.Screen.IsIdenticalTo(current))
                    {
                        Remove(span);
                        Logger.Info(current == null
                            ? "Displays changed; no display is left, closing the span wallpaper (layout kept)."
                            : "Displays changed; restarting the span wallpaper.");
                        await CloseQuietlyAsync(span).ConfigureAwait(false);
                        RaiseChanged(DisplayMonitor.SpanId, null);
                    }
                }

                var present = displayManager.Displays.Select(x => x.Id).ToHashSet(StringComparer.Ordinal);
                List<IWallpaperPlayer> vanished;
                lock (players)
                {
                    // The span player is no display of its own: it was handled above.
                    vanished = players.Where(p => p.Screen.Id != DisplayMonitor.SpanId && !present.Contains(p.Screen.Id)).ToList();
                    players.RemoveAll(vanished.Contains);
                }
                if (vanished.Count > 0)
                {
                    Logger.Info("Displays removed: " + string.Join(", ", vanished.Select(p => p.Screen.Id)) + "; closing their wallpapers (layout kept).");
                    await Task.WhenAll(vanished.Select(CloseQuietlyAsync)).ConfigureAwait(false);
                    foreach (var player in vanished)
                    {
                        RaiseChanged(player.Screen.Id, null);
                    }
                }
                await RestoreCoreAsync(CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Logger.Error("Handling display change failed: " + ex);
            }
            finally
            {
                gate.Release();
            }
        }

        #endregion

        #region helpers

        /// <summary>True while the players are to be suspended: the user's pause or any automatic reason.</summary>
        private bool IsSuspended => isPaused || autoPauseReasons.Count > 0;

        /// <summary>
        /// With the gate held, after the user's pause or the automatic reasons changed: suspends or resumes every
        /// player when <see cref="IsSuspended"/> differs from <paramref name="wasSuspended"/>.
        /// </summary>
        private void ApplySuspendedLocked(bool wasSuspended)
        {
            var suspended = IsSuspended;
            if (suspended == wasSuspended)
            {
                return;
            }
            ForEachPlayer(p =>
            {
                if (suspended)
                {
                    p.Pause();
                }
                else
                {
                    p.Play();
                    // Players that loaded while paused have not been asked for a thumbnail yet.
                    thumbnails?.Request(p);
                }
            });
        }

        private void ThrowIfShutdown()
        {
            ObjectDisposedException.ThrowIf(isShutdown, this);
        }

        /// <summary>The span of the connected displays, null when none is connected.</summary>
        private SpanDisplay? CurrentSpan()
        {
            var displays = displayManager.Displays;
            return displays.Count == 0 ? null : SpanDisplay.From(displays);
        }

        /// <summary>The folder as an absolute path without a trailing separator, the form folders are compared in.</summary>
        private static string NormalizeFolder(string folder)
        {
            try
            {
                return Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
            }
            catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
            {
                return folder;
            }
        }

        private IWallpaperPlayer? Find(string displayId)
        {
            lock (players)
            {
                return players.FirstOrDefault(p => p.Screen.Id == displayId);
            }
        }

        private bool Remove(IWallpaperPlayer player)
        {
            lock (players)
            {
                return players.Remove(player);
            }
        }

        private void ForEachPlayer(Action<IWallpaperPlayer> action)
        {
            foreach (var player in Wallpapers)
            {
                try
                {
                    action(player);
                }
                catch (Exception e)
                {
                    Logger.Error($"Sending to the wallpaper on {player.Screen.Id} failed: {e.Message}");
                }
            }
        }

        private List<IWallpaperPlayer> RemoveAll()
        {
            lock (players)
            {
                var all = players.ToList();
                players.Clear();
                return all;
            }
        }

        private async Task CloseQuietlyAsync(IWallpaperPlayer player)
        {
            player.Exited -= OnPlayerExited;
            thumbnails?.Forget(player);
            try
            {
                await player.CloseAsync().ConfigureAwait(false);
            }
            catch (Exception e)
            {
                Logger.Error($"Closing the wallpaper on {player.Screen.Id} failed: {e.Message}");
            }
            finally
            {
                player.Dispose();
            }
        }

        private void SaveLayout()
        {
            List<WallpaperLayoutModel> copy;
            lock (players)
            {
                copy = layout.Select(x => new WallpaperLayoutModel(x.DisplayId, x.LivelyInfoPath)).ToList();
            }
            try
            {
                layoutStore.Save(copy);
            }
            catch (Exception e)
            {
                Logger.Error("Failed to save the wallpaper layout: " + e.Message);
            }
        }

        private void RaiseChanged(string displayId, string? folder)
        {
            try
            {
                WallpaperChanged?.Invoke(this, new WallpaperChangedEventArgs(displayId, folder));
            }
            catch (Exception e)
            {
                Logger.Error("WallpaperChanged handler failed: " + e);
            }
        }

        private void RaiseUpdated(string folder)
        {
            try
            {
                WallpaperUpdated?.Invoke(this, new WallpaperUpdatedEventArgs(folder));
            }
            catch (Exception e)
            {
                Logger.Error("WallpaperUpdated handler failed: " + e);
            }
        }

        private void RaisePausedChanged(bool paused)
        {
            try
            {
                PausedChanged?.Invoke(this, paused);
            }
            catch (Exception e)
            {
                Logger.Error("PausedChanged handler failed: " + e);
            }
        }

        private void RaiseAutoPauseChanged(IReadOnlyList<string> reasons)
        {
            try
            {
                AutoPauseChanged?.Invoke(this, reasons);
            }
            catch (Exception e)
            {
                Logger.Error("AutoPauseChanged handler failed: " + e);
            }
        }

        private void RaiseError(string displayId, Exception error)
        {
            try
            {
                WallpaperError?.Invoke(this, new WallpaperErrorEventArgs(displayId, error));
            }
            catch (Exception e)
            {
                Logger.Error("WallpaperError handler failed: " + e);
            }
        }

        #endregion
    }
}
