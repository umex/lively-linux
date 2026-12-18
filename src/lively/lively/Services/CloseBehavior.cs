using Avalonia.Controls;
using lively.Models;

namespace lively.Services
{
    /// <summary>What closing the main window does with lively-daemon (the Close to system tray setting).</summary>
    public static class CloseBehavior
    {
        /// <summary>
        /// True when this close of the main window should also quit lively-daemon: the user closed the window
        /// (<see cref="WindowCloseReason.WindowClosing"/>, from the title bar, Alt+F4 or the task bar), the core's
        /// settings are known and <see cref="SettingsModel.CloseToTray"/> is false.
        /// </summary>
        /// <remarks>
        /// Every other close leaves the daemon running: <see cref="WindowCloseReason.ApplicationShutdown"/> (the UI
        /// shutting down, also because the daemon sent Quitting), <see cref="WindowCloseReason.OSShutdown"/> (logout),
        /// and any close while lively-daemon is not reachable or its settings were not read.
        /// </remarks>
        /// <param name="reason">The close reason of the window's Closing event.</param>
        /// <param name="settingsAvailable">True while the core's settings are known and lively-daemon runs.</param>
        /// <param name="settings">The core's settings as last read; null when never read.</param>
        public static bool QuitsDaemon(WindowCloseReason reason, bool settingsAvailable, SettingsModel? settings) =>
            reason == WindowCloseReason.WindowClosing && settingsAvailable && settings is { CloseToTray: false };
    }
}
