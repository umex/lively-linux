using lively.Common;
using Tmds.DBus.Protocol;
using Notifications = lively.Core.Tray.DBus.Notifications;

namespace lively.Core.Tray
{
    /// <summary>Desktop notifications (org.freedesktop.Notifications) from lively-daemon.</summary>
    internal sealed class DesktopNotifier
    {
        private static readonly NLog.Logger Logger = NLog.LogManager.GetCurrentClassLogger();

        public const string NotificationsBusName = "org.freedesktop.Notifications";
        public const string NotificationsObjectPath = "/org/freedesktop/Notifications";
        public const string AppName = "Lively Wallpaper";
        private static readonly TimeSpan CallTimeout = TimeSpan.FromSeconds(5);

        private readonly string busName;

        /// <param name="busName">The notification server; another name for tests.</param>
        public DesktopNotifier(string busName = NotificationsBusName)
        {
            this.busName = busName;
        }

        /// <summary>Shows a notification with Lively's name and icon. Never throws: without a server it is only logged.</summary>
        public async Task NotifyAsync(DBusConnection connection, string summary, string body)
        {
            try
            {
                var hints = new Dictionary<string, VariantValue>
                {
                    ["desktop-entry"] = Constants.DBus.UiBusName,
                };
                await new Notifications(connection, busName, NotificationsObjectPath)
                    .NotifyAsync(AppName, 0, Constants.DBus.UiBusName, summary, body, [], hints, -1)
                    .WaitAsync(CallTimeout).ConfigureAwait(false);
            }
            catch (Exception e)
            {
                Logger.Warn($"Cannot show the notification \"{summary}\": {e.Message}");
            }
        }
    }
}
