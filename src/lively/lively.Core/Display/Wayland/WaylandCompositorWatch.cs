using System.Runtime.InteropServices;
using System.Text;

namespace lively.Core.Display.Wayland
{
    /// <summary>Notices that the display server went away, however quickly a new one took its place.</summary>
    internal interface ICompositorWatch : IDisposable
    {
        /// <summary>Checks the watch's connection, and connects again when the compositor closed it.</summary>
        /// <returns>The number of connections made so far: it grows each time the compositor went away and came back.</returns>
        /// <exception cref="WaylandUnavailableException">No compositor can be reached now.</exception>
        long Check();
    }

    /// <summary>
    /// A Wayland connection that is kept open and only checked, never used: a compositor that exits closes it. A plain
    /// connect cannot tell, as KWin's wrapper keeps the socket through a KWin restart, so connecting during or after one
    /// works as before. Not thread-safe: the display manager calls it with its lock held.
    /// </summary>
    internal sealed unsafe partial class WaylandCompositorWatch : ICompositorWatch
    {
        private static readonly NLog.Logger Logger = NLog.LogManager.GetCurrentClassLogger();

        private const short PollIn = 0x001;

        private readonly byte[]? name;
        private nint display;
        private long connections;
        private bool disposed;

        /// <summary>Watches $WAYLAND_DISPLAY.</summary>
        public WaylandCompositorWatch() : this(null)
        {
        }

        /// <param name="name">A Wayland display name or socket path; null for $WAYLAND_DISPLAY.</param>
        internal WaylandCompositorWatch(string? name)
        {
            this.name = name == null ? null : Encoding.UTF8.GetBytes(name + "\0");
        }

        public long Check()
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (display != 0 && !IsConnected(display))
            {
                Logger.Warn("The Wayland compositor closed the connection: it exited or restarted.");
                WaylandNative.wl_display_disconnect(display);
                display = 0;
            }
            if (display == 0)
            {
                display = Connect();
                connections++;
                if (connections > 1)
                {
                    Logger.Info("Connected to the Wayland compositor again.");
                }
            }
            return connections;
        }

        public void Dispose()
        {
            if (disposed)
            {
                return;
            }
            disposed = true;
            if (display != 0)
            {
                WaylandNative.wl_display_disconnect(display);
                display = 0;
            }
        }

        private nint Connect()
        {
            nint connected;
            try
            {
                fixed (byte* p = name)
                {
                    connected = WaylandNative.wl_display_connect(p);
                }
            }
            catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException)
            {
                throw new WaylandUnavailableException("libwayland-client is not available: " + e.Message, e);
            }
            if (connected == 0)
            {
                throw new WaylandUnavailableException("Cannot connect to the Wayland display (" +
                    (name == null ? "WAYLAND_DISPLAY=" + Environment.GetEnvironmentVariable("WAYLAND_DISPLAY") : Encoding.UTF8.GetString(name, 0, name.Length - 1)) + ").");
            }
            return connected;
        }

        /// <summary>Reads what is there without blocking; false once the connection is closed or broken.</summary>
        private static bool IsConnected(nint display)
        {
            // Events from an earlier read are dispatched first: a read can only be prepared on an empty queue.
            while (WaylandNative.wl_display_prepare_read(display) != 0)
            {
                if (WaylandNative.wl_display_dispatch_pending(display) < 0)
                {
                    return false;
                }
            }
            var fd = new PollFd { Fd = WaylandNative.wl_display_get_fd(display), Events = PollIn };
            if (poll(&fd, 1, 0) > 0)
            {
                // Readable or hung up: a closed connection reads as end of file, an error (EPIPE).
                if (WaylandNative.wl_display_read_events(display) < 0)
                {
                    return false;
                }
            }
            else
            {
                WaylandNative.wl_display_cancel_read(display);
            }
            return WaylandNative.wl_display_dispatch_pending(display) >= 0 && WaylandNative.wl_display_get_error(display) == 0;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct PollFd
        {
            public int Fd;
            public short Events;
            public short Revents;
        }

        [LibraryImport("libc", SetLastError = true)]
        private static partial int poll(PollFd* fds, nuint nfds, int timeout);
    }
}
