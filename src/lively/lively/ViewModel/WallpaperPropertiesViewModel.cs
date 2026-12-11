using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using lively.Ipc;
using lively.Models.LivelyControls;
using Tmds.DBus.Protocol;

namespace lively
{
    /// <summary>
    /// The properties panel of the wallpaper running on one display: its LivelyProperties.json controls, read from the
    /// core and written back to it one property at a time.
    /// </summary>
    public partial class WallpaperPropertiesViewModel : ObservableObject
    {
        private static readonly NLog.Logger Logger = NLog.LogManager.GetCurrentClassLogger();

        /// <summary>Default wait after the last change of a slider, text or colour before it is written.</summary>
        public static readonly TimeSpan DefaultDebounce = TimeSpan.FromMilliseconds(300);

        private readonly ICoreClient core;
        private readonly Action<Action> post;
        private readonly TimeSpan debounce;

        // Property name -> its write waiting for the debounce or in progress. Read when the core's values are taken,
        // so that a change the user is still making is not overwritten by the echo of an earlier one.
        private readonly Dictionary<string, CancellationTokenSource> pending = new(StringComparer.Ordinal);
        private readonly List<Task> writes = [];
        private readonly object writeLock = new();

        // Set while items are built or take the core's values, so that the setters do not write them back.
        private bool loading;
        // Set while Restore default runs: it reloads after the reset, the core's signal needs no reload of its own.
        private bool restoring;
        // Incremented by every load; a load finishing after a newer one started is dropped.
        private int loadGeneration;
        // The folder folderDropdown paths are relative to.
        private string? filesFolder;

        /// <param name="core">Client of lively-daemon.</param>
        /// <param name="post">Runs core events on the UI thread.</param>
        /// <param name="debounce">How long a slider, text or colour must stay unchanged before it is written; <see cref="DefaultDebounce"/> when null.</param>
        public WallpaperPropertiesViewModel(ICoreClient core, Action<Action> post, TimeSpan? debounce = null)
        {
            this.core = core;
            this.post = post;
            this.debounce = debounce ?? DefaultDebounce;
            core.WallpaperPropertiesChanged += (_, display) => this.post(() => OnPropertiesChanged(display));
            core.WallpaperChanged += (_, e) => this.post(() => OnWallpaperChanged(e));
        }

        #region state

        private bool _isOpen;
        /// <summary>True while the panel shows the properties of <see cref="DisplayId"/>'s wallpaper.</summary>
        public bool IsOpen
        {
            get { return _isOpen; }
            private set { SetProperty(ref _isOpen, value); }
        }

        private string _title = string.Empty;
        /// <summary>Title of the wallpaper whose properties are shown.</summary>
        public string Title
        {
            get { return _title; }
            private set { SetProperty(ref _title, value); }
        }

        private string? _displayId;
        /// <summary>Display whose wallpaper is shown.</summary>
        public string? DisplayId
        {
            get { return _displayId; }
            private set { SetProperty(ref _displayId, value); }
        }

        private string? _wallpaperFolder;
        /// <summary>Folder of the wallpaper whose properties are shown (the one with LivelyInfo.json).</summary>
        public string? WallpaperFolder
        {
            get { return _wallpaperFolder; }
            private set { SetProperty(ref _wallpaperFolder, value); }
        }

        /// <summary>The controls in file order; unknown types are left out.</summary>
        public ObservableCollection<LivelyPropertyItem> Items { get; } = [];

        private string? _statusMessage;
        /// <summary>The last error, or why the panel closed by itself; null when there is nothing to say.</summary>
        public string? StatusMessage
        {
            get { return _statusMessage; }
            set { SetProperty(ref _statusMessage, value); }
        }

        #endregion //state

        #region commands

        /// <summary>
        /// Reads the properties of the wallpaper on the display and shows them. Errors go to
        /// <see cref="StatusMessage"/> and leave the panel closed.
        /// </summary>
        /// <param name="displayId">Display id as the core reports it.</param>
        /// <param name="wallpaperFolder">Folder of the wallpaper running there (the one with LivelyInfo.json).</param>
        /// <param name="title">Title shown in the header.</param>
        /// <param name="propertiesFolder">
        /// Folder holding the wallpaper's LivelyProperties.json, which folderDropdown paths are relative to;
        /// <paramref name="wallpaperFolder"/> when null.
        /// </param>
        public async Task OpenAsync(string displayId, string wallpaperFolder, string title, string? propertiesFolder = null)
        {
            DisplayId = displayId;
            WallpaperFolder = wallpaperFolder;
            filesFolder = propertiesFolder ?? wallpaperFolder;
            Title = title;
            StatusMessage = null;
            var generation = ++loadGeneration;
            LivelyPropertiesDocument document;
            try
            {
                document = LivelyPropertiesDocument.Parse(await core.GetWallpaperPropertiesAsync(displayId));
            }
            catch (Exception e) when (e is DBusErrorReplyException or LivelyPropertyException)
            {
                if (generation == loadGeneration)
                {
                    Logger.Warn($"Reading the properties of \"{title}\" on {displayId} failed: {Describe(e)}");
                    Items.Clear();
                    IsOpen = false;
                    StatusMessage = $"Could not read the properties of \"{title}\": {Describe(e)}";
                }
                return;
            }
            if (generation != loadGeneration)
            {
                return;
            }
            Rebuild(document);
            IsOpen = true;
        }

        /// <summary>Hides the panel. Changes still waiting for the debounce are written.</summary>
        [RelayCommand]
        public void Close()
        {
            loadGeneration++;
            IsOpen = false;
            Items.Clear();
        }

        /// <summary>Restores the wallpaper's own values on the display and shows them.</summary>
        [RelayCommand]
        public async Task RestoreDefaultAsync()
        {
            var display = DisplayId;
            if (!IsOpen || display == null)
            {
                return;
            }
            // A change still waiting would land after the reset.
            CancelPendingWrites();
            restoring = true;
            try
            {
                await core.ResetWallpaperPropertiesAsync(display);
            }
            catch (Exception e)
            {
                Logger.Error($"Restoring the default properties on {display} failed: {Describe(e)}");
                StatusMessage = "Could not restore the default values: " + Describe(e);
                return;
            }
            finally
            {
                restoring = false;
            }
            StatusMessage = null;
            await ReloadAsync();
        }

        /// <summary>Completes when no write waits for its debounce or is in progress.</summary>
        public async Task WhenWritesDoneAsync()
        {
            while (true)
            {
                Task[] running;
                lock (writeLock)
                {
                    writes.RemoveAll(t => t.IsCompleted);
                    running = writes.ToArray();
                }
                if (running.Length == 0)
                {
                    return;
                }
                await Task.WhenAll(running);
            }
        }

        #endregion //commands

        #region writes

        /// <summary>
        /// Writes a value the user gave an item: at once, or once it stayed unchanged for the debounce time.
        /// Values taken from the core are not written back.
        /// </summary>
        /// <param name="valueJson">The value as a JSON literal; "null" presses a button.</param>
        internal void Write(LivelyPropertyItem item, string valueJson, bool debounce)
        {
            var display = DisplayId;
            if (loading || !IsOpen || display == null)
            {
                return;
            }
            var delay = new CancellationTokenSource();
            CancellationTokenSource? previous;
            lock (writeLock)
            {
                pending.TryGetValue(item.Name, out previous);
                pending[item.Name] = delay;
            }
            previous?.Cancel();
            var task = WriteAsync(display, item, valueJson, debounce ? this.debounce : TimeSpan.Zero, delay);
            lock (writeLock)
            {
                writes.Add(task);
            }
        }

        private async Task WriteAsync(string display, LivelyPropertyItem item, string valueJson, TimeSpan delay, CancellationTokenSource cts)
        {
            try
            {
                if (delay > TimeSpan.Zero)
                {
                    await Task.Delay(delay, cts.Token);
                }
                cts.Token.ThrowIfCancellationRequested();
                await core.SetWallpaperPropertyAsync(display, item.Name, valueJson);
            }
            catch (OperationCanceledException)
            {
                // A newer change of the property writes, or Restore default dropped it.
            }
            catch (Exception e)
            {
                Logger.Error($"Setting property {item.Name} on {display} failed: {Describe(e)}");
                StatusMessage = $"Could not change \"{item.Text}\": {Describe(e)}";
            }
            finally
            {
                lock (writeLock)
                {
                    if (pending.TryGetValue(item.Name, out var current) && current == cts)
                    {
                        pending.Remove(item.Name);
                    }
                }
            }
        }

        private bool IsPending(string name)
        {
            lock (writeLock)
            {
                return pending.ContainsKey(name);
            }
        }

        private void CancelPendingWrites()
        {
            List<CancellationTokenSource> waiting;
            lock (writeLock)
            {
                waiting = pending.Values.ToList();
                pending.Clear();
            }
            foreach (var cts in waiting)
            {
                cts.Cancel();
            }
        }

        #endregion //writes

        #region core

        private void OnPropertiesChanged(string display)
        {
            // While restoring, the reload after the reset shows the new values.
            if (!IsOpen || restoring || display != DisplayId)
            {
                return;
            }
            _ = ReloadAsync();
        }

        private void OnWallpaperChanged(CoreWallpaperChangedEventArgs e)
        {
            if (!IsOpen || e.DisplayId != DisplayId)
            {
                return;
            }
            if (e.FolderPath != null && SameFolder(e.FolderPath, WallpaperFolder))
            {
                // The same wallpaper was set again: it may have started with other values.
                _ = ReloadAsync();
                return;
            }
            // Changes still waiting belong to the old wallpaper.
            CancelPendingWrites();
            Close();
            StatusMessage = e.FolderPath == null
                ? $"The wallpaper on {LibraryViewModel.DescribeDisplay(e.DisplayId)} was closed."
                : $"The wallpaper on {LibraryViewModel.DescribeDisplay(e.DisplayId)} was replaced; customise the new one to change its properties.";
        }

        /// <summary>Takes the core's values into the items in place; items with a pending write keep theirs.</summary>
        private async Task ReloadAsync()
        {
            var display = DisplayId;
            if (display == null)
            {
                return;
            }
            var generation = ++loadGeneration;
            LivelyPropertiesDocument document;
            try
            {
                document = LivelyPropertiesDocument.Parse(await core.GetWallpaperPropertiesAsync(display));
            }
            catch (Exception e)
            {
                if (generation == loadGeneration && IsOpen)
                {
                    Logger.Warn($"Reloading the properties on {display} failed: {Describe(e)}");
                    StatusMessage = "Could not read the properties: " + Describe(e);
                }
                return;
            }
            if (generation != loadGeneration || !IsOpen || display != DisplayId)
            {
                return;
            }
            var controls = Supported(document).ToList();
            if (controls.Count != Items.Count
                || controls.Where((c, i) => c.Name != Items[i].Name || !Items[i].Accepts(c)).Any())
            {
                // Other controls than shown (the wallpaper's file changed): start over.
                Rebuild(document);
                return;
            }
            loading = true;
            try
            {
                for (var i = 0; i < controls.Count; i++)
                {
                    if (!IsPending(Items[i].Name))
                    {
                        Items[i].Update(controls[i], filesFolder!);
                    }
                }
            }
            finally
            {
                loading = false;
            }
        }

        private void Rebuild(LivelyPropertiesDocument document)
        {
            loading = true;
            try
            {
                Items.Clear();
                foreach (var control in document.Controls)
                {
                    if (LivelyPropertyItem.Create(this, control, filesFolder!) is { } item)
                    {
                        Items.Add(item);
                    }
                }
            }
            finally
            {
                loading = false;
            }
        }

        private static IEnumerable<LivelyControl> Supported(LivelyPropertiesDocument document) =>
            document.Controls.Where(c => c is not UnknownControl);

        private static bool SameFolder(string a, string? b) =>
            b != null && string.Equals(Path.TrimEndingDirectorySeparator(a), Path.TrimEndingDirectorySeparator(b), StringComparison.Ordinal);

        private static string Describe(Exception e) => e is DBusErrorReplyException dbus ? dbus.ErrorMessage : e.Message;

        #endregion //core
    }
}
