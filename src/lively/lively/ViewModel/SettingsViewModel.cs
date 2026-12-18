using System;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using lively.Models;
using lively.Services;
using Tmds.DBus.Protocol;

namespace lively
{
    /// <summary>
    /// The Settings page. A switch is written to the core when it is flipped, keeping the other settings; the volume is
    /// the library's (<see cref="LibraryViewModel.WallpaperVolume"/>), so this slider and the toolbar's are one value.
    /// Everything follows the core's settings, also when another client changes them.
    /// </summary>
    public partial class SettingsViewModel : ObservableObject
    {
        private static readonly NLog.Logger Logger = NLog.LogManager.GetCurrentClassLogger();

        private readonly SettingsStore settings;
        private readonly LibraryViewModel library;
        // Writes of this page not finished yet: the core's settings do not move the switches meanwhile.
        private int pendingWrites;
        // Set while the switches are taken from the core, so that they are not written back.
        private bool loading;

        /// <param name="settings">The core's settings, shared with <paramref name="library"/>.</param>
        /// <param name="library">Holds the wallpaper volume.</param>
        public SettingsViewModel(SettingsStore settings, LibraryViewModel library)
        {
            this.settings = settings;
            this.library = library;
            settings.Changed += (_, s) => OnSettingsChanged(s);
            settings.AvailableChanged += (_, _) => OnAvailableChanged();
            library.PropertyChanged += OnLibraryPropertyChanged;
            if (settings.Current is { } current)
            {
                Load(current);
            }
            UpdateStatus();
        }

        /// <summary>True while the core's settings are known and lively-daemon runs; the controls are disabled otherwise.</summary>
        public bool IsCoreAvailable => settings.IsAvailable;

        /// <summary>
        /// True when the volume slider can write: the library writes the volume only while it has the core
        /// (<see cref="LibraryViewModel.IsCoreAvailable"/>), which can lag behind the settings after a failed start.
        /// </summary>
        public bool IsVolumeAvailable => settings.IsAvailable && library.IsCoreAvailable;

        private string? _statusMessage;
        /// <summary>Why the settings cannot be changed, or why the last change failed; null when there is nothing to say.</summary>
        public string? StatusMessage
        {
            get { return _statusMessage; }
            private set { SetProperty(ref _statusMessage, value); }
        }

        /// <summary>The write of the last switch change; completed when there is none.</summary>
        public Task WriteTask { get; private set; } = Task.CompletedTask;

        private bool _startup;
        /// <summary>The Startup setting: lively-daemon writes or removes its autostart entry.</summary>
        public bool Startup
        {
            get { return _startup; }
            set { SetSetting(ref _startup, value, s => s.Startup, (s, v) => s.Startup = v); }
        }

        private bool _animatedPreviews = true;
        /// <summary>The AnimatedPreviews setting, which <see cref="LibraryViewModel.AnimatedPreviews"/> follows.</summary>
        public bool AnimatedPreviews
        {
            get { return _animatedPreviews; }
            set { SetSetting(ref _animatedPreviews, value, s => s.AnimatedPreviews, (s, v) => s.AnimatedPreviews = v); }
        }

        private bool _closeToTray = true;
        /// <summary>The CloseToTray setting: when false, closing the window also quits lively-daemon (see App).</summary>
        public bool CloseToTray
        {
            get { return _closeToTray; }
            set { SetSetting(ref _closeToTray, value, s => s.CloseToTray, (s, v) => s.CloseToTray = v); }
        }

        // Phase 6.5: ShowTrayIcon is not used for now; see REVIVAL_PLAN.md.
        // private bool _showTrayIcon = true;
        // /// <summary>The ShowTrayIcon setting, for lively-daemon's tray icon.</summary>
        // public bool ShowTrayIcon
        // {
        //     get { return _showTrayIcon; }
        //     set { SetSetting(ref _showTrayIcon, value, s => s.ShowTrayIcon, (s, v) => s.ShowTrayIcon = v); }
        // }

        private bool _pauseOnBattery;
        /// <summary>The PauseOnBattery setting: lively-daemon pauses the wallpapers while on battery.</summary>
        public bool PauseOnBattery
        {
            get { return _pauseOnBattery; }
            set { SetSetting(ref _pauseOnBattery, value, s => s.PauseOnBattery, (s, v) => s.PauseOnBattery = v); }
        }

        private bool _pauseInPowerSaver;
        /// <summary>The PauseInPowerSaver setting: lively-daemon pauses the wallpapers in power-saver mode.</summary>
        public bool PauseInPowerSaver
        {
            get { return _pauseInPowerSaver; }
            set { SetSetting(ref _pauseInPowerSaver, value, s => s.PauseInPowerSaver, (s, v) => s.PauseInPowerSaver = v); }
        }

        /// <summary>The library's <see cref="LibraryViewModel.WallpaperVolume"/>, 0-100: written after its debounce.</summary>
        public int WallpaperVolume
        {
            get { return library.WallpaperVolume; }
            set { library.WallpaperVolume = value; }
        }

        private void SetSetting(ref bool field, bool value, Func<SettingsModel, bool> read, Action<SettingsModel, bool> write,
            [CallerMemberName] string? name = null)
        {
            if (!SetProperty(ref field, value, name) || loading)
            {
                return;
            }
            WriteTask = WriteAsync(name!, s =>
            {
                if (read(s) == value)
                {
                    return false;
                }
                write(s, value);
                return true;
            });
        }

        private async Task WriteAsync(string name, Func<SettingsModel, bool> change)
        {
            pendingWrites++;
            try
            {
                await settings.UpdateAsync(change);
                UpdateStatus();
            }
            catch (Exception e)
            {
                Logger.Error($"Changing the setting {name} failed: {Describe(e)}");
                StatusMessage = "Could not change the setting: " + Describe(e);
            }
            finally
            {
                pendingWrites--;
                // What the core has now: this write, a newer change of another client, or the old value after a failure.
                if (pendingWrites == 0 && settings.Current is { } current)
                {
                    Load(current);
                }
            }
        }

        private void OnSettingsChanged(SettingsModel s)
        {
            if (pendingWrites == 0)
            {
                Load(s);
            }
        }

        private void Load(SettingsModel s)
        {
            loading = true;
            try
            {
                Startup = s.Startup;
                AnimatedPreviews = s.AnimatedPreviews;
                CloseToTray = s.CloseToTray;
                // Phase 6.5: ShowTrayIcon is not used for now; see REVIVAL_PLAN.md.
                // ShowTrayIcon = s.ShowTrayIcon;
                PauseOnBattery = s.PauseOnBattery;
                PauseInPowerSaver = s.PauseInPowerSaver;
            }
            finally
            {
                loading = false;
            }
        }

        private void OnAvailableChanged()
        {
            OnPropertyChanged(nameof(IsCoreAvailable));
            OnPropertyChanged(nameof(IsVolumeAvailable));
            UpdateStatus();
        }

        private void UpdateStatus()
        {
            StatusMessage = settings.IsAvailable ? null
                : settings.IsConnecting ? "Reading the settings from lively-daemon…"
                : "lively-daemon is not reachable; the settings cannot be changed until it runs again.";
        }

        private void OnLibraryPropertyChanged(object? sender, PropertyChangedEventArgs e)
        {
            if (e.PropertyName == nameof(LibraryViewModel.WallpaperVolume))
            {
                OnPropertyChanged(nameof(WallpaperVolume));
            }
            else if (e.PropertyName == nameof(LibraryViewModel.IsCoreAvailable))
            {
                OnPropertyChanged(nameof(IsVolumeAvailable));
            }
        }

        private static string Describe(Exception e) => e is DBusErrorReplyException dbus ? dbus.ErrorMessage : e.Message;
    }
}
