using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using lively.Core.Library;
using lively.Core.Power;
using lively.Helpers;
using lively.Ipc;
using lively.Models;
using lively.Services;
using Tmds.DBus.Protocol;

namespace lively
{
    public partial class LibraryViewModel : ObservableObject
    {
        private static readonly NLog.Logger Logger = NLog.LogManager.GetCurrentClassLogger();
        /// <summary>The error of a call a daemon does not know, such as an older daemon still running after an update.</summary>
        private const string UnknownMethod = "org.freedesktop.DBus.Error.UnknownMethod";

        private readonly List<string> wallpaperScanFolders;
        private readonly ICoreClient? core;
        private readonly IFileManager? fileManager;
        private readonly SettingsStore settings;
        private readonly Action<Action> post;
        // Display id -> wallpaper folder, as reported by the core.
        private readonly Dictionary<string, string> running = new(StringComparer.Ordinal);

        public LibraryViewModel() : this(LibraryScanner.DefaultScanFolders)
        {
        }

        /// <param name="wallpaperScanFolders">Parent folders whose subdirectories are wallpapers.</param>
        public LibraryViewModel(IReadOnlyList<string> wallpaperScanFolders) : this(null, wallpaperScanFolders)
        {
        }

        /// <param name="core">Client of lively-daemon, null when the core is not reachable.</param>
        /// <param name="wallpaperScanFolders">Parent folders whose subdirectories are wallpapers.</param>
        /// <param name="post">Runs core events on the UI thread; inline when null.</param>
        /// <param name="volumeDebounce">
        /// How long <see cref="WallpaperVolume"/> must stay unchanged before it is written to the core;
        /// <see cref="DefaultVolumeDebounce"/> when null.
        /// </param>
        /// <param name="fileManager">Serves Open File Location; the command reports that it is unavailable when null.</param>
        /// <param name="settings">
        /// The core's settings, shared with the settings page; a store of its own over <paramref name="core"/> when null.
        /// </param>
        public LibraryViewModel(ICoreClient? core, IReadOnlyList<string> wallpaperScanFolders, Action<Action>? post = null,
            TimeSpan? volumeDebounce = null, IFileManager? fileManager = null, SettingsStore? settings = null)
        {
            this.core = core;
            this.fileManager = fileManager;
            this.post = post ?? (a => a());
            this.settings = settings ?? new SettingsStore(core, this.post);
            this.settings.Changed += (_, s) => OnSettingsChanged(s);
            this.volumeDebounce = volumeDebounce ?? DefaultVolumeDebounce;
            this.wallpaperScanFolders = wallpaperScanFolders.ToList();
            foreach (var item in LibraryScanner.ScanFolders(this.wallpaperScanFolders))
            {
                LibraryItems.Add(item);
            }

            if (core != null)
            {
                var properties = new WallpaperPropertiesViewModel(core, this.post);
                Properties = properties;
                properties.PropertyChanged += (_, e) =>
                {
                    // The panel shows its own status only while it is open; a failed open or a close by itself would be silent.
                    if (e.PropertyName == nameof(WallpaperPropertiesViewModel.StatusMessage) && !properties.IsOpen
                        && !string.IsNullOrEmpty(properties.StatusMessage))
                    {
                        StatusMessage = properties.StatusMessage;
                    }
                };
                core.WallpaperChanged += (_, e) => this.post(() => OnWallpaperChanged(e));
                core.Error += (_, e) => this.post(() => StatusMessage = $"Error on {DescribeDisplay(e.DisplayId)}: {e.Message}");
                core.DisplaysChanged += (_, _) => this.post(() => _ = ReloadDisplaysAsync());
                core.PausedChanged += (_, paused) => this.post(() => IsPaused = paused);
                core.AutoPauseChanged += (_, reasons) => this.post(() => AutoPauseNote = DescribeAutoPause(reasons));
                core.WallpaperUpdated += (_, e) => this.post(() => OnWallpaperUpdated(e.FolderPath));
                core.WallpaperDeleted += (_, e) => this.post(() => OnWallpaperDeleted(e.FolderPath));
                core.AvailableChanged += (_, available) => this.post(() => OnCoreAvailableChanged(available));
            }
        }

        #region collections

        private ObservableCollection<LibraryModel> _libraryItems = new ObservableCollection<LibraryModel>();
        public ObservableCollection<LibraryModel> LibraryItems
        {
            get { return _libraryItems; }
            set { SetProperty(ref _libraryItems, value); }
        }

        private LibraryModel? _selectedItem;
        public LibraryModel? SelectedItem
        {
            get { return _selectedItem; }
            set
            {
                if (SetProperty(ref _selectedItem, value))
                {
                    OnPropertyChanged(nameof(HasSelection));
                    OnPropertyChanged(nameof(CanExportOrDeleteSelected));
                    NotifyCustomiseChanged();
                }
            }
        }

        /// <summary>True while a wallpaper is selected; the context menu's items need one.</summary>
        public bool HasSelection => SelectedItem != null;

        /// <summary>True while a wallpaper is selected and the core is reachable: Export and Delete need both.</summary>
        public bool CanExportOrDeleteSelected => HasSelection && IsCoreAvailable;

        public ObservableCollection<DisplayMonitor> Displays { get; } = new ObservableCollection<DisplayMonitor>();

        private DisplayMonitor? _selectedDisplay;
        /// <summary>Target of Set/Close; null means the primary display.</summary>
        /// <remarks>
        /// Compared by reference: displays are equal by id, but a reload brings new instances (a span with a new bounding
        /// box, a display with a new mode) that must replace the old one.
        /// </remarks>
        public DisplayMonitor? SelectedDisplay
        {
            get { return _selectedDisplay; }
            set
            {
                if (SetProperty(ref _selectedDisplay, value, ReferenceEqualityComparer.Instance))
                {
                    NotifyCustomiseChanged();
                }
            }
        }

        /// <summary>Wallpaper folder per display id, as last reported by the core.</summary>
        public IReadOnlyDictionary<string, string> RunningWallpapers => running;

        #endregion //collections

        #region status

        private string? _statusMessage;
        public string? StatusMessage
        {
            get { return _statusMessage; }
            set { SetProperty(ref _statusMessage, value); }
        }

        private bool _isCoreAvailable;
        /// <summary>True once lively-daemon answered; wallpapers can only be set then.</summary>
        public bool IsCoreAvailable
        {
            get { return _isCoreAvailable; }
            private set
            {
                if (SetProperty(ref _isCoreAvailable, value))
                {
                    OnPropertyChanged(nameof(CanExportOrDeleteSelected));
                }
            }
        }

        private bool _isPaused;
        /// <summary>True while the user has the wallpapers paused, as last reported by the core.</summary>
        public bool IsPaused
        {
            get { return _isPaused; }
            private set
            {
                if (SetProperty(ref _isPaused, value))
                {
                    OnPropertyChanged(nameof(PauseButtonText));
                }
            }
        }

        /// <summary>Label of the pause button: what pressing it does.</summary>
        public string PauseButtonText => IsPaused ? "Resume" : "Pause";

        private string? _autoPauseNote;
        /// <summary>
        /// Why the core pauses the wallpapers on its own, shown next to the pause button ("Paused while on battery");
        /// null while no automatic pause reason is active.
        /// </summary>
        public string? AutoPauseNote
        {
            get { return _autoPauseNote; }
            private set { SetProperty(ref _autoPauseNote, value); }
        }

        /// <summary>The note for the automatic pause reasons; null for none. An unknown reason is named as it is.</summary>
        public static string? DescribeAutoPause(IReadOnlyCollection<string> reasons)
        {
            if (reasons.Count == 0)
            {
                return null;
            }
            var parts = reasons.Select(r => r switch
            {
                PowerPauseRules.BatteryReason => "on battery",
                PowerPauseRules.PowerSaverReason => "in power-saver mode",
                _ => r,
            });
            return "Paused while " + string.Join(" and ", parts);
        }

        private bool _animatedPreviews = true;
        /// <summary>
        /// True when a tile plays its animated preview while the pointer is over it; false turns that off for every
        /// tile (and stops a preview that plays). Follows the AnimatedPreviews setting.
        /// </summary>
        public bool AnimatedPreviews
        {
            get { return _animatedPreviews; }
            set { SetProperty(ref _animatedPreviews, value); }
        }

        #endregion //status

        #region volume

        /// <summary>Default wait after the last <see cref="WallpaperVolume"/> change before it is written.</summary>
        public static readonly TimeSpan DefaultVolumeDebounce = TimeSpan.FromMilliseconds(300);

        /// <summary>What <see cref="ToggleMuteCommand"/> restores when the volume was 0 from the start.</summary>
        public const int DefaultUnmuteVolume = 50;

        private readonly TimeSpan volumeDebounce;
        private CancellationTokenSource? volumeDelay;
        // Set while the volume is taken from the core, so that it is not written back.
        private bool loadingVolume;
        // Volume writes waiting for the debounce or running: the core's volume does not replace the user's meanwhile.
        private int volumeWrites;
        private int lastAudibleVolume = DefaultUnmuteVolume;

        private int _wallpaperVolume;
        /// <summary>
        /// The WallpaperVolume setting, 0-100; 0 mutes. Read from the core when connecting and follows its
        /// SettingsChanged signal; a change is written to the core once it stayed unchanged for the debounce time,
        /// keeping the other settings.
        /// </summary>
        public int WallpaperVolume
        {
            get { return _wallpaperVolume; }
            set
            {
                if (!SetProperty(ref _wallpaperVolume, Math.Clamp(value, 0, 100)))
                {
                    return;
                }
                if (_wallpaperVolume > 0)
                {
                    lastAudibleVolume = _wallpaperVolume;
                }
                OnPropertyChanged(nameof(IsMuted));
                OnPropertyChanged(nameof(MuteButtonText));
                if (!loadingVolume)
                {
                    ScheduleVolumeWrite(volumeDebounce);
                }
            }
        }

        /// <summary>True when <see cref="WallpaperVolume"/> is 0.</summary>
        public bool IsMuted => WallpaperVolume == 0;

        /// <summary>Label of the mute button: what pressing it does.</summary>
        public string MuteButtonText => IsMuted ? "Unmute" : "Mute";

        /// <summary>The settings write in progress or waiting for the debounce; completed when there is none.</summary>
        public Task VolumeWriteTask { get; private set; } = Task.CompletedTask;

        /// <summary>Mutes, or restores the last volume above 0 (<see cref="DefaultUnmuteVolume"/> when none). Written at once.</summary>
        [RelayCommand]
        private Task ToggleMute()
        {
            loadingVolume = true;
            try
            {
                WallpaperVolume = IsMuted ? lastAudibleVolume : 0;
            }
            finally
            {
                loadingVolume = false;
            }
            ScheduleVolumeWrite(TimeSpan.Zero);
            return VolumeWriteTask;
        }

        private void ScheduleVolumeWrite(TimeSpan delay)
        {
            if (core == null || !IsCoreAvailable)
            {
                return;
            }
            volumeDelay?.Cancel();
            volumeDelay?.Dispose();
            volumeDelay = new CancellationTokenSource();
            VolumeWriteTask = WriteVolumeAsync(delay, volumeDelay.Token);
        }

        private async Task WriteVolumeAsync(TimeSpan delay, CancellationToken ct)
        {
            volumeWrites++;
            var failed = false;
            try
            {
                if (delay > TimeSpan.Zero)
                {
                    await Task.Delay(delay, ct);
                }
                await settings.UpdateAsync(s =>
                {
                    // The value at write time: a change made while waiting for other writes is included.
                    var volume = WallpaperVolume;
                    if (ct.IsCancellationRequested || s.WallpaperVolume == volume)
                    {
                        return false; // a newer change writes, or nothing to write
                    }
                    s.WallpaperVolume = volume;
                    return true;
                });
            }
            catch (OperationCanceledException)
            {
                // a newer change writes
            }
            catch (Exception e)
            {
                failed = true;
                Logger.Error("Changing the wallpaper volume failed: " + Describe(e));
                StatusMessage = "Could not change the volume: " + Describe(e);
            }
            finally
            {
                volumeWrites--;
                // The slider goes back to what the core has, unless a newer change is on its way.
                if (failed && volumeWrites == 0 && settings.Current is { } current)
                {
                    SetVolumeFromCore(current.WallpaperVolume);
                }
            }
        }

        /// <summary>The core's settings were read, written by a page or changed by another client.</summary>
        private void OnSettingsChanged(SettingsModel s)
        {
            AnimatedPreviews = s.AnimatedPreviews;
            if (volumeWrites == 0)
            {
                SetVolumeFromCore(s.WallpaperVolume);
            }
        }

        private void SetVolumeFromCore(int volume)
        {
            loadingVolume = true;
            try
            {
                WallpaperVolume = volume;
            }
            finally
            {
                loadingVolume = false;
            }
        }

        #endregion //volume

        #region core

        /// <summary>Subscribes to the core and loads displays and running wallpapers.</summary>
        public async Task InitializeAsync()
        {
            if (core == null)
            {
                SetCoreUnavailable("lively-daemon is not reachable (no D-Bus session bus); wallpapers cannot be set.");
                return;
            }
            try
            {
                await core.ConnectAsync();
                await ReloadDisplaysAsync();
                running.Clear();
                foreach (var w in await core.GetWallpapersAsync())
                {
                    running[w.DisplayId] = w.FolderPath;
                }
                OnPropertyChanged(nameof(RunningWallpapers));
                IsPaused = await core.GetPausedAsync();
                AutoPauseNote = DescribeAutoPause(await GetAutoPauseAsync(core));
                // Sets the volume and the animated previews through OnSettingsChanged.
                await settings.LoadAsync();
                IsCoreAvailable = true;
                NotifyCustomiseChanged();
                StatusMessage = running.Count == 0
                    ? "Ready. Right-click a wallpaper and choose Set Wallpaper."
                    : "Running: " + string.Join(", ", running.Select(x => $"\"{TitleOf(x.Value)}\" on {DescribeDisplay(x.Key)}"));
            }
            catch (Exception e)
            {
                Logger.Error("Connecting to lively-daemon failed: " + e);
                SetCoreUnavailable("lively-daemon is not reachable: " + Describe(e));
            }
        }

        /// <summary>
        /// lively-daemon exited (the page is disabled) or took its bus name again (everything is read again, as by
        /// <see cref="InitializeAsync"/>).
        /// </summary>
        private void OnCoreAvailableChanged(bool available)
        {
            if (available)
            {
                Logger.Info("lively-daemon is back; reading its state again.");
                _ = InitializeAsync();
            }
            else
            {
                Logger.Info("lively-daemon went away.");
                SetCoreUnavailable("lively-daemon stopped; wallpapers cannot be set until it runs again.");
            }
        }

        /// <summary>GetAutoPause; none from a daemon that was started before it existed.</summary>
        private static async Task<IReadOnlyList<string>> GetAutoPauseAsync(ICoreClient core)
        {
            try
            {
                return await core.GetAutoPauseAsync();
            }
            catch (DBusErrorReplyException e) when (e.ErrorName == UnknownMethod)
            {
                Logger.Warn("lively-daemon has no GetAutoPause (restart it after an update): " + e.ErrorMessage);
                return [];
            }
        }

        public void SetCoreUnavailable(string message)
        {
            IsCoreAvailable = false;
            AutoPauseNote = null;
            settings.SetUnavailable();
            StatusMessage = message;
        }

        [RelayCommand]
        private async Task SetWallpaper(LibraryModel? item)
        {
            item ??= SelectedItem;
            if (item == null)
            {
                StatusMessage = "Select a wallpaper first.";
                return;
            }
            if (core == null)
            {
                StatusMessage = "lively-daemon is not reachable; wallpapers cannot be set.";
                return;
            }
            var displayId = SelectedDisplay?.Id ?? string.Empty;
            var target = DescribeDisplay(displayId);
            StatusMessage = $"Setting \"{item.Title}\" on {target}...";
            try
            {
                await core.SetWallpaperAsync(item.LivelyInfoFolderPath, displayId);
                StatusMessage = $"\"{item.Title}\" is running on {target}.";
            }
            catch (Exception e)
            {
                Logger.Error($"SetWallpaper {item.LivelyInfoFolderPath} on {target} failed: {e.Message}");
                StatusMessage = $"Could not set \"{item.Title}\": {Describe(e)}";
            }
        }

        [RelayCommand]
        private async Task CloseWallpaper()
        {
            if (core == null)
            {
                StatusMessage = "lively-daemon is not reachable.";
                return;
            }
            var displayId = SelectedDisplay?.Id ?? string.Empty;
            try
            {
                await core.CloseWallpaperAsync(displayId);
                StatusMessage = $"Wallpaper closed on {DescribeDisplay(displayId)}.";
            }
            catch (Exception e)
            {
                StatusMessage = "Could not close the wallpaper: " + Describe(e);
            }
        }

        [RelayCommand]
        private async Task CloseAllWallpapers()
        {
            if (core == null)
            {
                StatusMessage = "lively-daemon is not reachable.";
                return;
            }
            try
            {
                await core.CloseAllWallpapersAsync();
                StatusMessage = "All wallpapers closed.";
            }
            catch (Exception e)
            {
                StatusMessage = "Could not close the wallpapers: " + Describe(e);
            }
        }

        [RelayCommand]
        private async Task TogglePause()
        {
            if (core == null)
            {
                StatusMessage = "lively-daemon is not reachable.";
                return;
            }
            var pause = !IsPaused;
            try
            {
                // IsPaused follows the PausedChanged signal.
                await core.SetPausedAsync(pause);
                StatusMessage = pause ? "Wallpapers paused." : "Wallpapers resumed.";
            }
            catch (Exception e)
            {
                StatusMessage = (pause ? "Could not pause the wallpapers: " : "Could not resume the wallpapers: ") + Describe(e);
            }
        }

        /// <summary>
        /// Imports the targets one after another through the core, adds each new wallpaper to the library and
        /// selects it. Folders and .html/.htm files are imported as web pages, .zip files as Lively wallpaper packages,
        /// http(s) addresses are added as URL wallpapers, anything else is imported as a video (the core reports what is
        /// wrong with it). A failed target is reported and the next one is tried.
        /// </summary>
        public async Task ImportFilesAsync(IReadOnlyList<string> paths)
        {
            if (paths.Count == 0)
            {
                return;
            }
            if (core == null)
            {
                StatusMessage = "lively-daemon is not reachable.";
                return;
            }
            var imported = 0;
            string? lastError = null;
            foreach (var path in paths)
            {
                var isAddress = FileUris.IsWebAddress(path);
                // Addresses are not shown or logged: they may hold a password, which the core refuses.
                var name = isAddress ? "the web address" : Path.GetFileName(Path.TrimEndingDirectorySeparator(path));
                StatusMessage = $"Importing {name}…";
                try
                {
                    var folder = isAddress ? await core.AddUrlAsync(path)
                        : IsWebPage(path) ? await core.ImportWebAsync(path)
                        : IsPackage(path) ? await core.ImportPackageAsync(path)
                        : await core.ImportVideoAsync(path);
                    AddImported(folder);
                    imported++;
                }
                catch (Exception e)
                {
                    Logger.Error($"Import of {(isAddress ? "a web address" : path)} failed: {Describe(e)}");
                    lastError = $"Could not import {name}: {Describe(e)}";
                }
            }
            if (lastError == null)
            {
                StatusMessage = $"Imported {imported} wallpaper(s).";
            }
            else
            {
                StatusMessage = imported == 0 ? lastError : $"Imported {imported} of {paths.Count} wallpaper(s). {lastError}";
            }
        }

        private string _urlText = string.Empty;
        /// <summary>Web address typed for <see cref="AddUrlCommand"/>; cleared once it was added.</summary>
        public string UrlText
        {
            get { return _urlText; }
            set { SetProperty(ref _urlText, value ?? string.Empty); }
        }

        /// <summary>Raised after <see cref="AddUrlCommand"/> added a wallpaper; the view closes its input then.</summary>
        public event EventHandler? UrlAdded;

        /// <summary>Adds <see cref="UrlText"/> as a URL wallpaper, selects it and clears the text. Errors go to the status line.</summary>
        [RelayCommand]
        private async Task AddUrl()
        {
            if (core == null)
            {
                StatusMessage = "lively-daemon is not reachable.";
                return;
            }
            var url = UrlText.Trim();
            if (url.Length == 0)
            {
                StatusMessage = "Enter a web address starting with http:// or https://.";
                return;
            }
            StatusMessage = "Adding the web address…";
            try
            {
                var item = AddImported(await core.AddUrlAsync(url));
                UrlText = string.Empty;
                StatusMessage = $"Added \"{item.Title}\".";
                UrlAdded?.Invoke(this, EventArgs.Empty);
            }
            catch (Exception e)
            {
                // The core's message names the address without a password; the raw text is not logged.
                Logger.Error("AddUrl failed: " + Describe(e));
                StatusMessage = "Could not add the web address: " + Describe(e);
            }
        }

        /// <summary>Adds the new wallpaper folder to the library and selects it.</summary>
        private LibraryModel AddImported(string folder)
        {
            var item = AddWallpaper(folder)
                ?? throw new InvalidOperationException($"the imported folder {folder} is not readable.");
            SelectedItem = item;
            return item;
        }

        /// <summary>
        /// Imports what was dropped on the library (<see cref="FileUris.DropTargets"/>) like <see cref="ImportFilesAsync"/>;
        /// says what can be dropped when nothing usable was.
        /// </summary>
        public Task ImportDroppedAsync(IReadOnlyList<string> targets)
        {
            if (targets.Count == 0)
            {
                StatusMessage = "Nothing to import: drop videos, web pages, page folders, Lively .zip packages or a web address.";
                return Task.CompletedTask;
            }
            return ImportFilesAsync(targets);
        }

        private static bool IsPackage(string path) =>
            Path.GetExtension(path).Equals(".zip", StringComparison.OrdinalIgnoreCase) && !Directory.Exists(path);

        private static bool IsWebPage(string path)
        {
            var extension = Path.GetExtension(path);
            return Directory.Exists(path)
                || extension.Equals(".html", StringComparison.OrdinalIgnoreCase)
                || extension.Equals(".htm", StringComparison.OrdinalIgnoreCase);
        }

        private async Task ReloadDisplaysAsync()
        {
            if (core == null)
            {
                return;
            }
            IReadOnlyList<DisplayMonitor> displays;
            try
            {
                displays = await core.GetDisplaysAsync();
            }
            catch (Exception e)
            {
                Logger.Error("GetDisplays failed: " + e.Message);
                StatusMessage = "Could not read the displays: " + Describe(e);
                return;
            }
            var previous = SelectedDisplay?.Id;
            Displays.Clear();
            foreach (var d in displays)
            {
                Displays.Add(d);
            }
            if (displays.Count > 0)
            {
                // Built here from the real displays; the core does not list the span in GetDisplays.
                Displays.Add(SpanDisplay.From(displays));
            }
            SelectedDisplay = Displays.FirstOrDefault(x => x.Id == previous)
                ?? Displays.FirstOrDefault(x => x.IsPrimary)
                ?? Displays.FirstOrDefault();
        }

        /// <summary>
        /// A display id as the status texts name it: "the primary display" for the empty id, "all displays (span)" for
        /// <see cref="DisplayMonitor.SpanId"/>, else the id itself.
        /// </summary>
        internal static string DescribeDisplay(string? id) =>
            string.IsNullOrEmpty(id) ? "the primary display"
            : id == DisplayMonitor.SpanId ? "all displays (span)"
            : id;

        private void OnWallpaperChanged(CoreWallpaperChangedEventArgs e)
        {
            // Also reports changes made by others (restore at daemon start, busctl, another client).
            if (e.FolderPath == null)
            {
                running.Remove(e.DisplayId);
                StatusMessage = $"Wallpaper closed on {DescribeDisplay(e.DisplayId)}.";
            }
            else
            {
                running[e.DisplayId] = e.FolderPath;
                StatusMessage = $"\"{TitleOf(e.FolderPath)}\" is running on {DescribeDisplay(e.DisplayId)}.";
            }
            OnPropertyChanged(nameof(RunningWallpapers));
            NotifyCustomiseChanged();
        }

        /// <summary>Re-reads a wallpaper folder whose LivelyInfo.json changed and replaces its tile in place.</summary>
        private void OnWallpaperUpdated(string folder)
        {
            var key = Path.TrimEndingDirectorySeparator(folder);
            var index = -1;
            for (var i = 0; i < LibraryItems.Count; i++)
            {
                if (Path.TrimEndingDirectorySeparator(LibraryItems[i].LivelyInfoFolderPath) == key)
                {
                    index = i;
                    break;
                }
            }
            if (index < 0)
            {
                return;
            }
            var item = LibraryScanner.ScanFolder(folder);
            if (item == null)
            {
                Logger.Warn($"Updated wallpaper {folder} is no longer readable; keeping its tile.");
                return;
            }
            var wasSelected = ReferenceEquals(SelectedItem, LibraryItems[index]);
            // A new item (with a new ImagePath) makes the tile load the new picture.
            LibraryItems[index] = item;
            if (wasSelected)
            {
                SelectedItem = item;
            }
            NotifyCustomiseChanged();
        }

        /// <summary>Removes the tile of a deleted wallpaper folder (and its selection).</summary>
        private void OnWallpaperDeleted(string folder)
        {
            var item = LibraryItems.FirstOrDefault(x => SameFolder(x.LivelyInfoFolderPath, folder));
            if (item == null)
            {
                return;
            }
            if (ReferenceEquals(SelectedItem, item))
            {
                SelectedItem = null;
            }
            LibraryItems.Remove(item);
            NotifyCustomiseChanged();
        }

        #region library actions

        /// <summary>Default file name of an exported wallpaper: its folder's name with .zip.</summary>
        public static string ExportFileName(LibraryModel item) =>
            Path.GetFileName(Path.TrimEndingDirectorySeparator(item.LivelyInfoFolderPath)) + ".zip";

        /// <summary>Writes the wallpaper as a Lively .zip package to <paramref name="path"/> through the core. Errors go to the status line.</summary>
        public async Task ExportWallpaperAsync(LibraryModel item, string path)
        {
            if (core == null)
            {
                StatusMessage = "lively-daemon is not reachable.";
                return;
            }
            StatusMessage = $"Exporting \"{item.Title}\"…";
            try
            {
                await core.ExportWallpaperAsync(item.LivelyInfoFolderPath, path);
                StatusMessage = $"Exported \"{item.Title}\" to {path}.";
            }
            catch (Exception e)
            {
                Logger.Error($"Export of {item.LivelyInfoFolderPath} to {path} failed: {Describe(e)}");
                StatusMessage = $"Could not export \"{item.Title}\": {Describe(e)}";
            }
        }

        /// <summary>
        /// Deletes the wallpaper (the selected one when null) through the core, which closes it where it runs; the tile
        /// goes when the core reports it deleted. Errors go to the status line.
        /// </summary>
        [RelayCommand]
        private async Task DeleteWallpaper(LibraryModel? item)
        {
            item ??= SelectedItem;
            if (item == null)
            {
                StatusMessage = "Select a wallpaper first.";
                return;
            }
            if (core == null)
            {
                StatusMessage = "lively-daemon is not reachable.";
                return;
            }
            try
            {
                await core.DeleteWallpaperAsync(item.LivelyInfoFolderPath);
                StatusMessage = $"Deleted \"{item.Title}\".";
            }
            catch (Exception e)
            {
                Logger.Error($"Delete of {item.LivelyInfoFolderPath} failed: {Describe(e)}");
                StatusMessage = $"Could not delete \"{item.Title}\": {Describe(e)}";
            }
        }

        /// <summary>
        /// Shows the wallpaper (the selected one when null) in the file manager: its folder, or its file when the
        /// LivelyInfo.json names the file by an absolute path.
        /// </summary>
        [RelayCommand]
        private async Task OpenFileLocation(LibraryModel? item)
        {
            item ??= SelectedItem;
            if (item == null)
            {
                StatusMessage = "Select a wallpaper first.";
                return;
            }
            if (fileManager == null)
            {
                StatusMessage = "No file manager is available.";
                return;
            }
            var path = item.LivelyInfo.IsAbsolutePath && item.FilePath != null && File.Exists(item.FilePath)
                ? item.FilePath
                : item.LivelyInfoFolderPath;
            try
            {
                await fileManager.ShowItemAsync(path);
            }
            catch (Exception e)
            {
                Logger.Error($"Showing {path} failed: {e}");
                StatusMessage = "Could not open the file manager: " + e.Message;
            }
        }

        #endregion //library actions

        #region properties

        /// <summary>The properties panel; null without a core.</summary>
        public WallpaperPropertiesViewModel? Properties { get; }

        /// <summary>Display Set/Close and Customise act on: the selected one, else the primary (the first when none is primary).</summary>
        private string? EffectiveDisplayId =>
            SelectedDisplay?.Id ?? (Displays.FirstOrDefault(x => x.IsPrimary) ?? Displays.FirstOrDefault())?.Id;

        /// <summary>Opens the properties of a tile that runs on the selected (or primary) display.</summary>
        [RelayCommand(CanExecute = nameof(CanCustomiseSelected))]
        private Task CustomiseSelected(LibraryModel? item)
        {
            item ??= SelectedItem;
            var display = EffectiveDisplayId;
            if (Properties == null || item == null || display == null || !CanCustomise(item, display))
            {
                return Task.CompletedTask;
            }
            return OpenProperties(display, item);
        }

        private bool CanCustomiseSelected(LibraryModel? item)
        {
            item ??= SelectedItem;
            var display = EffectiveDisplayId;
            return Properties != null && item != null && display != null && CanCustomise(item, display);
        }

        /// <summary>Opens the properties of the wallpaper running on the selected (or primary) display.</summary>
        [RelayCommand(CanExecute = nameof(CanCustomiseRunning))]
        private Task CustomiseRunning()
        {
            var display = EffectiveDisplayId;
            var item = display == null ? null : RunningItem(display);
            if (Properties == null || display == null || item == null || !HasProperties(item))
            {
                return Task.CompletedTask;
            }
            return OpenProperties(display, item);
        }

        private bool CanCustomiseRunning()
        {
            var display = EffectiveDisplayId;
            return Properties != null && display != null && RunningItem(display) is { } item && HasProperties(item);
        }

        private Task OpenProperties(string display, LibraryModel item) =>
            Properties!.OpenAsync(display, item.LivelyInfoFolderPath, item.Title,
                Path.GetDirectoryName(item.LivelyPropertyPath) ?? item.LivelyInfoFolderPath);

        /// <summary>The item runs on the display and has a LivelyProperties.json.</summary>
        private bool CanCustomise(LibraryModel item, string display) =>
            running.TryGetValue(display, out var folder) && SameFolder(folder, item.LivelyInfoFolderPath) && HasProperties(item);

        /// <summary>The library tile of the wallpaper running on the display, null when none runs or it is not in the library.</summary>
        private LibraryModel? RunningItem(string display) =>
            running.TryGetValue(display, out var folder)
                ? LibraryItems.FirstOrDefault(x => SameFolder(x.LivelyInfoFolderPath, folder))
                : null;

        // LivelyPropertyPath is set for every local wallpaper; only some have the file.
        private static bool HasProperties(LibraryModel item) =>
            item.LivelyPropertyPath != null && File.Exists(item.LivelyPropertyPath);

        private static bool SameFolder(string a, string b) =>
            string.Equals(Path.TrimEndingDirectorySeparator(a), Path.TrimEndingDirectorySeparator(b), StringComparison.Ordinal);

        private void NotifyCustomiseChanged()
        {
            CustomiseSelectedCommand.NotifyCanExecuteChanged();
            CustomiseRunningCommand.NotifyCanExecuteChanged();
        }

        #endregion //properties

        private string TitleOf(string folder) =>
            LibraryItems.FirstOrDefault(x => x.LivelyInfoFolderPath == folder)?.Title ?? folder;

        private static string Describe(Exception e) => e is DBusErrorReplyException dbus ? dbus.ErrorMessage : e.Message;

        #endregion //core

        #region helpers

        /// <returns>The added item, null when the folder is not a readable wallpaper.</returns>
        public LibraryModel? AddWallpaper(string folderPath)
        {
            var libItem = LibraryScanner.ScanFolder(folderPath);
            if (libItem != null)
            {
                LibraryItems.Insert(LibraryScanner.FindInsertIndex(LibraryItems, libItem.Title), libItem);
            }
            return libItem;
        }

        public void SortLibraryItem(LibraryModel item)
        {
            LibraryItems.Remove(item);
            LibraryItems.Insert(LibraryScanner.FindInsertIndex(LibraryItems, item.Title), item);
        }

        #endregion //helpers
    }
}
