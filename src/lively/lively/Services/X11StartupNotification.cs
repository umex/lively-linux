using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
using Avalonia.Controls;
using Tmds.DBus.Protocol;

namespace lively.Services
{
    /// <summary>
    /// Hands an activation token (XDG activation or startup notification) to the window manager for the UI's X11
    /// window, so that the window may take the focus when the token's owner (the tray, a launcher, a second
    /// <c>lively</c>) asked for it. Avalonia 12 runs on X11 (XWayland under a Wayland session) and does not do this.
    /// </summary>
    /// <remarks>
    /// <para>
    /// It follows the X11 startup-notification specification: the token is set as the window's <c>_NET_STARTUP_ID</c>
    /// and a <c>remove: ID=…</c> message is broadcast on the root window (<c>_NET_STARTUP_INFO_BEGIN</c> and
    /// <c>_NET_STARTUP_INFO</c> client messages of 20 bytes). A window manager that knows the id lets the window come
    /// to the front; one that does not ignores it, and the window is activated as before. Whether KWin accepts an XDG
    /// activation token this way for an XWayland window has not been checked on a desktop.
    /// </para>
    /// <para>
    /// Everything is best effort: no X11 window, no display, no libX11 or any other failure only means the token is not
    /// passed on. X errors go to the error handler Avalonia installs, which logs them.
    /// </para>
    /// </remarks>
    public static class X11StartupNotification
    {
        private static readonly NLog.Logger Logger = NLog.LogManager.GetCurrentClassLogger();

        private const int ClientMessage = 33;
        private const long PropertyChangeMask = 1L << 22;
        private const int PropModeReplace = 0;
        /// <summary>sizeof(XEvent) on 64-bit Xlib.</summary>
        private const int XEventSize = 192;
        private const int ChunkSize = 20;

        /// <summary>
        /// The token of an org.freedesktop.Application call: <c>activation-token</c>, else <c>desktop-startup-id</c>;
        /// null when there is none.
        /// </summary>
        public static string? TokenFrom(IReadOnlyDictionary<string, VariantValue> platformData)
        {
            foreach (var key in new[] { "activation-token", "desktop-startup-id" })
            {
                if (platformData.TryGetValue(key, out var value) && value.Type == VariantValueType.String
                    && value.GetString() is { Length: > 0 } token)
                {
                    return token;
                }
            }
            return null;
        }

        /// <summary>
        /// The token this process was started with (<c>XDG_ACTIVATION_TOKEN</c>, else <c>DESKTOP_STARTUP_ID</c>), taken
        /// out of the environment so that processes started later do not reuse it.
        /// </summary>
        public static string? TakeTokenFromEnvironment()
        {
            var token = Environment.GetEnvironmentVariable("XDG_ACTIVATION_TOKEN");
            if (string.IsNullOrEmpty(token))
            {
                token = Environment.GetEnvironmentVariable("DESKTOP_STARTUP_ID");
            }
            Environment.SetEnvironmentVariable("XDG_ACTIVATION_TOKEN", null);
            Environment.SetEnvironmentVariable("DESKTOP_STARTUP_ID", null);
            return string.IsNullOrEmpty(token) ? null : token;
        }

        /// <summary>Sets <c>_NET_STARTUP_ID</c> on the window; before it is shown, the window manager reads it when it maps it.</summary>
        public static void SetStartupId(Window window, string token) => Run(window, token, complete: false);

        /// <summary>Sets <c>_NET_STARTUP_ID</c> and ends the startup sequence of <paramref name="token"/>; call before <see cref="Window.Activate"/>.</summary>
        public static void Complete(Window window, string token) => Run(window, token, complete: true);

        /// <summary>The startup-notification message that ends the sequence of <paramref name="id"/>.</summary>
        public static string RemoveMessage(string id)
        {
            var escaped = new StringBuilder();
            foreach (var c in id)
            {
                if (c is '"' or '\\')
                {
                    escaped.Append('\\');
                }
                escaped.Append(c);
            }
            return $"remove: ID=\"{escaped}\"";
        }

        /// <summary>The message as UTF-8 with its terminating NUL, in 20-byte pieces, the last one padded with zeros.</summary>
        public static List<byte[]> Chunks(string message)
        {
            var bytes = Encoding.UTF8.GetBytes(message + "\0");
            var chunks = new List<byte[]>();
            for (var i = 0; i < bytes.Length; i += ChunkSize)
            {
                var chunk = new byte[ChunkSize];
                Array.Copy(bytes, i, chunk, 0, Math.Min(ChunkSize, bytes.Length - i));
                chunks.Add(chunk);
            }
            return chunks;
        }

        private static void Run(Window window, string token, bool complete)
        {
            try
            {
                var handle = window.TryGetPlatformHandle();
                if (handle == null || handle.HandleDescriptor != "XID" || !Environment.Is64BitProcess || !BitConverter.IsLittleEndian)
                {
                    return;
                }
                var display = XOpenDisplay(IntPtr.Zero);
                if (display == IntPtr.Zero)
                {
                    return;
                }
                try
                {
                    var xid = (nuint)(nint)handle.Handle;
                    var value = Encoding.UTF8.GetBytes(token);
                    XChangeProperty(display, xid, XInternAtom(display, "_NET_STARTUP_ID", false), XInternAtom(display, "UTF8_STRING", false),
                        8, PropModeReplace, value, value.Length);
                    if (complete)
                    {
                        Broadcast(display, RemoveMessage(token));
                    }
                    XFlush(display);
                }
                finally
                {
                    XCloseDisplay(display);
                }
                Logger.Debug(complete ? "Passed the activation token to the window manager." : "Set the window's startup id.");
            }
            catch (Exception e)
            {
                Logger.Debug("Cannot pass the activation token to the window manager: " + e.Message);
            }
        }

        private static void Broadcast(IntPtr display, string message)
        {
            var root = XDefaultRootWindow(display);
            // The messages' window must be one of the sender's: a 1x1 window that is never mapped.
            var sender = XCreateSimpleWindow(display, root, -100, -100, 1, 1, 0, 0, 0);
            try
            {
                var begin = XInternAtom(display, "_NET_STARTUP_INFO_BEGIN", false);
                var more = XInternAtom(display, "_NET_STARTUP_INFO", false);
                var first = true;
                foreach (var chunk in Chunks(message))
                {
                    // XClientMessageEvent on 64-bit: type, serial, send_event, display, window, message_type, format, data.
                    var ev = new byte[XEventSize];
                    BinaryPrimitives.WriteInt32LittleEndian(ev.AsSpan(0), ClientMessage);
                    BinaryPrimitives.WriteUInt64LittleEndian(ev.AsSpan(32), sender);
                    BinaryPrimitives.WriteUInt64LittleEndian(ev.AsSpan(40), first ? begin : more);
                    BinaryPrimitives.WriteInt32LittleEndian(ev.AsSpan(48), 8);
                    chunk.CopyTo(ev, 56);
                    XSendEvent(display, root, 0, (nint)PropertyChangeMask, ev);
                    first = false;
                }
                XFlush(display);
            }
            finally
            {
                XDestroyWindow(display, sender);
            }
        }

        private const string LibX11 = "libX11.so.6";

        [DllImport(LibX11)]
        private static extern IntPtr XOpenDisplay(IntPtr name);

        [DllImport(LibX11)]
        private static extern int XCloseDisplay(IntPtr display);

        [DllImport(LibX11)]
        private static extern int XFlush(IntPtr display);

        [DllImport(LibX11)]
        private static extern nuint XDefaultRootWindow(IntPtr display);

        [DllImport(LibX11)]
        private static extern nuint XInternAtom(IntPtr display, [MarshalAs(UnmanagedType.LPStr)] string name, [MarshalAs(UnmanagedType.Bool)] bool onlyIfExists);

        [DllImport(LibX11)]
        private static extern int XChangeProperty(IntPtr display, nuint window, nuint property, nuint type, int format, int mode, byte[] data, int elements);

        [DllImport(LibX11)]
        private static extern nuint XCreateSimpleWindow(IntPtr display, nuint parent, int x, int y, uint width, uint height, uint borderWidth, nuint border, nuint background);

        [DllImport(LibX11)]
        private static extern int XDestroyWindow(IntPtr display, nuint window);

        [DllImport(LibX11)]
        private static extern int XSendEvent(IntPtr display, nuint window, int propagate, nint eventMask, byte[] ev);
    }
}
