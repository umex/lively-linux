namespace lively.Core.Tray
{
    /// <summary>What the tray icon and its menu read and do; <see cref="TrayIcon"/> implements it.</summary>
    internal interface ITrayActions
    {
        /// <summary>The state the menu shows now.</summary>
        TrayMenuState State { get; }

        /// <summary>Keeps the XDG activation token the host sent for the next <see cref="OpenUiAsync"/>.</summary>
        void ProvideActivationToken(string token);

        /// <summary>Shows the UI's window, starting the UI when it is not running.</summary>
        Task OpenUiAsync();

        Task SetPausedAsync(bool paused);

        Task CloseAllWallpapersAsync();

        /// <summary>Stops lively-daemon, as Core1 Quit.</summary>
        void Quit();
    }
}
