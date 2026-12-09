using lively.Models.LivelyControls;
using lively.Models.Message;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace lively.Core.Wallpapers
{
    public enum WallpaperPropertiesError
    {
        /// <summary>No wallpaper runs on the display, or it has no (valid) LivelyProperties.json.</summary>
        NoProperties,

        /// <summary>The property does not exist, cannot be set, or the value is not accepted.</summary>
        InvalidProperty,
    }

    public sealed class WallpaperPropertiesException : Exception
    {
        public WallpaperPropertiesException(WallpaperPropertiesError kind, string message, Exception? inner = null)
            : base(message, inner)
        {
            Kind = kind;
        }

        public WallpaperPropertiesError Kind { get; }
    }

    /// <summary>
    /// Reads and changes the LivelyProperties.json values of the wallpaper running on a display: the per display copy
    /// kept by <see cref="LivelyPropertiesStore"/>, with each change sent to that display's player only.
    /// </summary>
    /// <remarks>
    /// Calls are serialised by one lock of their own (not the wallpaper service's). <see cref="Changed"/> is raised
    /// after that lock is released.
    /// </remarks>
    public sealed class WallpaperPropertiesService
    {
        private static readonly NLog.Logger Logger = NLog.LogManager.GetCurrentClassLogger();

        private readonly IWallpaperService wallpapers;
        private readonly LivelyPropertiesStore store;
        private readonly SemaphoreSlim gate = new(1, 1);

        public WallpaperPropertiesService(IWallpaperService wallpapers, CoreOptions options)
        {
            ArgumentNullException.ThrowIfNull(wallpapers);
            ArgumentNullException.ThrowIfNull(options);
            this.wallpapers = wallpapers;
            store = new LivelyPropertiesStore(options.WallpaperDataDirectory);
        }

        /// <summary>The properties of a display changed (a value was set, a button pressed, or they were reset); the argument is the display id.</summary>
        public event EventHandler<string>? Changed;

        /// <summary>The text of the display's LivelyProperties.json copy, created from the wallpaper's file when missing.</summary>
        /// <exception cref="WallpaperPropertiesException"><see cref="WallpaperPropertiesError.NoProperties"/>.</exception>
        /// <exception cref="IOException">The copy cannot be read or written.</exception>
        public async Task<string> GetAsync(string displayId)
        {
            ArgumentNullException.ThrowIfNull(displayId);
            await gate.WaitAsync().ConfigureAwait(false);
            try
            {
                var (_, copy) = FindCopy(displayId);
                return File.ReadAllText(copy);
            }
            finally
            {
                gate.Release();
            }
        }

        /// <summary>
        /// Sets one property from a JSON literal (<c>null</c> for a button press), saves it in the display's copy
        /// (buttons are not saved) and sends it to the display's player.
        /// </summary>
        /// <exception cref="WallpaperPropertiesException">NoProperties, or InvalidProperty for invalid JSON, an unknown or read-only property, or a value it does not accept.</exception>
        /// <exception cref="IOException">The copy cannot be read or written.</exception>
        public async Task SetAsync(string displayId, string name, string valueJson)
        {
            ArgumentNullException.ThrowIfNull(displayId);
            ArgumentNullException.ThrowIfNull(name);
            var token = ParseValue(valueJson);
            await gate.WaitAsync().ConfigureAwait(false);
            try
            {
                var (player, copy) = FindCopy(displayId);
                var wallpaperFolder = WallpaperFolder(player);
                LivelyPropertiesDocument document;
                try
                {
                    document = store.Read(copy);
                }
                catch (LivelyPropertyException e)
                {
                    throw new WallpaperPropertiesException(WallpaperPropertiesError.NoProperties, e.Message, e);
                }
                var control = document.Find(name);
                if (control == null)
                {
                    throw new WallpaperPropertiesException(WallpaperPropertiesError.InvalidProperty, $"Property \"{name}\" does not exist.");
                }
                if (!control.IsSettable)
                {
                    throw new WallpaperPropertiesException(WallpaperPropertiesError.InvalidProperty, $"Property \"{name}\" cannot be set.");
                }
                JToken value;
                try
                {
                    value = control.ValidateValue(token, wallpaperFolder);
                }
                catch (LivelyPropertyException e)
                {
                    throw new WallpaperPropertiesException(WallpaperPropertiesError.InvalidProperty, e.Message, e);
                }
                if (control.StoresValue)
                {
                    document.SetValue(name, value);
                    store.Write(copy, document);
                }
                player.SendMessage(control.CreateMessage(value, wallpaperFolder));
            }
            finally
            {
                gate.Release();
            }
            RaiseChanged(displayId);
        }

        /// <summary>Replaces the display's copy with the wallpaper's file and tells the player to reload its defaults.</summary>
        /// <exception cref="WallpaperPropertiesException"><see cref="WallpaperPropertiesError.NoProperties"/>.</exception>
        /// <exception cref="IOException">The copy cannot be written.</exception>
        public async Task ResetAsync(string displayId)
        {
            ArgumentNullException.ThrowIfNull(displayId);
            await gate.WaitAsync().ConfigureAwait(false);
            try
            {
                var (player, _) = FindCopy(displayId);
                try
                {
                    store.Reset(player.Model, displayId);
                }
                catch (LivelyPropertyException e)
                {
                    throw new WallpaperPropertiesException(WallpaperPropertiesError.NoProperties, e.Message, e);
                }
                player.SendMessage(new LivelyButton { Name = LivelyPropertiesDocument.ResetButtonName, IsDefault = true });
            }
            finally
            {
                gate.Release();
            }
            RaiseChanged(displayId);
        }

        /// <summary>The running player of the display and its copy, which is created when missing.</summary>
        private (IWallpaperPlayer Player, string CopyPath) FindCopy(string displayId)
        {
            var player = wallpapers.Wallpapers.FirstOrDefault(p => p.Screen.Id == displayId)
                ?? throw new WallpaperPropertiesException(WallpaperPropertiesError.NoProperties, $"No wallpaper is running on display \"{displayId}\".");
            string? copy;
            try
            {
                copy = store.EnsureCopy(player.Model, displayId);
            }
            catch (LivelyPropertyException e)
            {
                throw new WallpaperPropertiesException(WallpaperPropertiesError.NoProperties, e.Message, e);
            }
            return copy == null
                ? throw new WallpaperPropertiesException(WallpaperPropertiesError.NoProperties, $"The wallpaper on display \"{displayId}\" has no {LivelyPropertiesStore.FileName}.")
                : (player, copy);
        }

        /// <summary>The folder the wallpaper's folderDropdown paths are relative to.</summary>
        private static string WallpaperFolder(IWallpaperPlayer player) => Path.GetDirectoryName(player.Model.LivelyPropertyPath)!;

        private static JToken ParseValue(string valueJson)
        {
            if (string.IsNullOrWhiteSpace(valueJson))
            {
                throw new WallpaperPropertiesException(WallpaperPropertiesError.InvalidProperty, "The value is empty; it must be a JSON literal.");
            }
            try
            {
                // Dates stay strings, as in LivelyPropertiesDocument.
                using var reader = new JsonTextReader(new StringReader(valueJson)) { DateParseHandling = DateParseHandling.None };
                var token = JToken.ReadFrom(reader);
                if (reader.Read())
                {
                    throw new JsonReaderException("Additional content after the value.");
                }
                return token;
            }
            catch (JsonException e)
            {
                throw new WallpaperPropertiesException(WallpaperPropertiesError.InvalidProperty, "The value is not valid JSON: " + e.Message, e);
            }
        }

        private void RaiseChanged(string displayId)
        {
            try
            {
                Changed?.Invoke(this, displayId);
            }
            catch (Exception e)
            {
                Logger.Error("WallpaperPropertiesService.Changed handler failed: " + e);
            }
        }
    }
}
