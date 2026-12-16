using lively.Common;
using lively.Core.Power;
using lively.Core.Tray.DBus;
using Tmds.DBus.Protocol;

namespace lively.Core.Tray
{
    /// <summary>
    /// Serves org.kde.StatusNotifierItem: a themed icon (<see cref="IconName"/>, also looked up in
    /// <see cref="IconThemePath"/>), a tooltip that says whether the wallpapers play and why they are paused, and the menu at
    /// <see cref="MenuPath"/>. A left click (Activate) opens the UI; the other clicks and the wheel do nothing, and the
    /// host shows the menu itself.
    /// </summary>
    internal sealed class StatusNotifierItemHandler : DBusHandler, IStatusNotifierItemHandler, IStatusNotifierItemProperties
    {
        private static readonly NLog.Logger Logger = NLog.LogManager.GetCurrentClassLogger();

        public const string ItemId = Constants.DBus.UiBusName;
        public const string ItemTitle = "Lively Wallpaper";

        private readonly ITrayActions actions;
        private readonly ObjectPath menuPath;

        /// <param name="iconThemePath">An icon theme base directory (with <c>hicolor/&lt;size&gt;/apps</c>) that holds
        /// the icon, for builds that are not installed.</param>
        /// <remarks>
        /// Calls run one at a time in the order they came: Plasma sends ProvideXdgActivationToken and Activate back to
        /// back, and Activate must find the token.
        /// </remarks>
        public StatusNotifierItemHandler(DBusConnection connection, string path, string menuPath, string iconThemePath, ITrayActions actions)
            : base(connection, path, handlesChildPaths: false, synchronizationContext: new SerialSynchronizationContext())
        {
            this.actions = actions;
            this.menuPath = new ObjectPath(menuPath);
            IconThemePath = iconThemePath;
        }

        public string Category => "ApplicationStatus";

        public string Id => ItemId;

        public string Title => ItemTitle;

        public string Status => "Active";

        public int WindowId => 0;

        public string IconThemePath { get; }

        public ObjectPath Menu => menuPath;

        public bool ItemIsMenu => false;

        /// <summary>The name the icon is installed under (<c>--install-user</c>) and shipped as in the build.</summary>
        public string IconName => Constants.DBus.UiBusName;

        public (int, int, byte[])[] IconPixmap => [];

        public string OverlayIconName => string.Empty;

        public (int, int, byte[])[] OverlayIconPixmap => [];

        public string AttentionIconName => string.Empty;

        public (int, int, byte[])[] AttentionIconPixmap => [];

        public string AttentionMovieName => string.Empty;

        public (string, (int, int, byte[])[], string, string) ToolTip => (string.Empty, [], ItemTitle, ToolTipText(actions.State));

        /// <summary>The tooltip's description for a state; the user's pause comes first.</summary>
        public static string ToolTipText(TrayMenuState state)
        {
            if (state.Paused)
            {
                return "Wallpapers paused";
            }
            if (state.AutoPaused != null)
            {
                return "Paused: " + state.AutoPaused;
            }
            return state.HasWallpapers ? "Wallpapers playing" : "No wallpaper set";
        }

        /// <summary>
        /// <see cref="TrayMenuState.AutoPaused"/> for the automatic pause reasons, in their order: "on battery",
        /// "power saver", an unknown reason as it is; null for none.
        /// </summary>
        public static string? AutoPauseText(IEnumerable<string> reasons)
        {
            var parts = reasons.Select(r => r switch
            {
                PowerPauseRules.BatteryReason => "on battery",
                PowerPauseRules.PowerSaverReason => "power saver",
                _ => r,
            }).ToList();
            return parts.Count == 0 ? null : string.Join(", ", parts);
        }

        /// <summary>Tells the host to read the tooltip again.</summary>
        public void EmitToolTipChanged() => Connection.EmitNewToolTip(Path);

        public ValueTask ProvideXdgActivationTokenAsync(string token)
        {
            actions.ProvideActivationToken(token);
            return ValueTask.CompletedTask;
        }

        public ValueTask ActivateAsync(int x, int y)
        {
            Logger.Info("Tray icon clicked: Open Lively.");
            // Not awaited: the host gets its reply at once. The token is taken before the first await.
            _ = OpenAsync();
            return ValueTask.CompletedTask;
        }

        public ValueTask SecondaryActivateAsync(int x, int y) => ValueTask.CompletedTask;

        public ValueTask ContextMenuAsync(int x, int y) => ValueTask.CompletedTask;

        public ValueTask ScrollAsync(int delta, string orientation) => ValueTask.CompletedTask;

        ValueTask IStatusNotifierItemHandler.HandleGetPropertyAsync(IStatusNotifierItemHandler.GetPropertyContext context) => context.Handle(this);

        ValueTask IStatusNotifierItemHandler.HandleGetAllPropertiesAsync(IStatusNotifierItemHandler.GetAllPropertiesContext context) => context.Handle(this);

        private async Task OpenAsync()
        {
            try
            {
                await actions.OpenUiAsync().ConfigureAwait(false);
            }
            catch (Exception e)
            {
                Logger.Error("Opening Lively from the tray failed: " + e);
            }
        }
    }
}
