using System;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
using Tmds.DBus.Protocol;

namespace lively.Services
{
    /// <summary>Shows files and folders in the desktop's file manager.</summary>
    public interface IFileManager
    {
        /// <summary>Opens the folder that contains <paramref name="path"/> with <paramref name="path"/> selected.</summary>
        /// <param name="path">Absolute path of a file or folder.</param>
        /// <exception cref="Exception">No file manager could be started.</exception>
        Task ShowItemAsync(string path);
    }

    /// <summary>
    /// <see cref="IFileManager"/> through org.freedesktop.FileManager1.ShowItems on the session bus (Dolphin, Nautilus and
    /// others implement it), falling back to xdg-open: on a folder that folder, on a file the folder it is in.
    /// </summary>
    internal sealed class FreedesktopFileManager : IFileManager
    {
        private static readonly NLog.Logger Logger = NLog.LogManager.GetCurrentClassLogger();

        private const string BusName = "org.freedesktop.FileManager1";
        private const string ObjectPath = "/org/freedesktop/FileManager1";

        private readonly DBusConnection? connection;

        /// <param name="connection">Session bus connection; null uses xdg-open only.</param>
        public FreedesktopFileManager(DBusConnection? connection)
        {
            this.connection = connection;
        }

        public async Task ShowItemAsync(string path)
        {
            ArgumentException.ThrowIfNullOrEmpty(path);
            if (connection != null)
            {
                try
                {
                    await connection.CallMethodAsync(CreateShowItems(connection, new Uri(path).AbsoluteUri));
                    return;
                }
                catch (Exception e) when (e is DBusExceptionBase or ObjectDisposedException)
                {
                    Logger.Warn($"{BusName}.ShowItems failed, using xdg-open: {e.Message}");
                }
            }
            var folder = Directory.Exists(path) ? path : Path.GetDirectoryName(path) ?? path;
            var psi = new ProcessStartInfo("xdg-open") { UseShellExecute = false };
            psi.ArgumentList.Add(folder);
            using var process = Process.Start(psi)
                ?? throw new InvalidOperationException("xdg-open could not be started.");
        }

        private static MessageBuffer CreateShowItems(DBusConnection connection, string uri)
        {
            var writer = connection.GetMessageWriter();
            writer.WriteMethodCallHeader(destination: BusName, path: ObjectPath, @interface: BusName, signature: "ass", member: "ShowItems");
            writer.WriteArray(new[] { uri });
            // No startup notification id.
            writer.WriteString(string.Empty);
            return writer.CreateMessage();
        }
    }
}
