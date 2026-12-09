using lively.Models;
using lively.Models.LivelyControls;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace lively.Core.Wallpapers
{
    /// <summary>
    /// The user's values of a wallpaper's LivelyProperties.json: one copy per wallpaper and display under
    /// <c>&lt;root&gt;/&lt;wallpaper folder name&gt;/&lt;display&gt;/LivelyProperties.json</c>, as upstream keeps
    /// them under SaveData/wpdata. The wallpaper's own file is never written.
    /// </summary>
    public sealed class LivelyPropertiesStore
    {
        public const string FileName = "LivelyProperties.json";

        // One lock for every store: the daemon may write a copy while a player is being started.
        private static readonly object FileLock = new();

        private readonly string root;

        public LivelyPropertiesStore(string root)
        {
            ArgumentException.ThrowIfNullOrEmpty(root);
            this.root = root;
        }

        /// <summary>Where the copy of this wallpaper and display is, or null when the wallpaper has no LivelyProperties.json path.</summary>
        public string? CopyPathFor(LibraryModel model, string displayId)
        {
            ArgumentNullException.ThrowIfNull(model);
            ArgumentException.ThrowIfNullOrEmpty(displayId);
            if (string.IsNullOrEmpty(model.LivelyPropertyPath) || string.IsNullOrEmpty(model.LivelyInfoFolderPath))
            {
                return null;
            }
            var folder = Path.GetFileName(Path.TrimEndingDirectorySeparator(model.LivelyInfoFolderPath));
            return Path.Combine(root, Segment(folder), Segment(displayId), FileName);
        }

        /// <summary>
        /// The copy's path, creating it from the wallpaper's file when missing, or null when the wallpaper has no
        /// LivelyProperties.json. An existing copy is brought in line with the wallpaper's file
        /// (<see cref="LivelyPropertiesDocument.MergeValues"/>: new controls added, removed ones dropped, the user's
        /// valid values kept) and rewritten only when that changes it; an unreadable copy is replaced.
        /// </summary>
        /// <exception cref="LivelyPropertyException">The wallpaper's file is not valid.</exception>
        /// <exception cref="IOException">The wallpaper's file cannot be read, or the copy cannot be written.</exception>
        /// <exception cref="UnauthorizedAccessException">No permission to read or write.</exception>
        public string? EnsureCopy(LibraryModel model, string displayId)
        {
            var copyPath = CopyPathFor(model, displayId);
            if (copyPath == null || !File.Exists(model.LivelyPropertyPath))
            {
                return null;
            }
            lock (FileLock)
            {
                var originalText = File.ReadAllText(model.LivelyPropertyPath);
                var original = LivelyPropertiesDocument.Parse(originalText);
                LivelyPropertiesDocument? copy;
                string? copyText = null;
                try
                {
                    copyText = File.ReadAllText(copyPath);
                    copy = LivelyPropertiesDocument.Parse(copyText);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or LivelyPropertyException)
                {
                    // Missing or unreadable: start again from the wallpaper's file.
                    copy = null;
                }
                if (copy == null)
                {
                    WriteText(copyPath, originalText);
                    return copyPath;
                }
                var merged = LivelyPropertiesDocument.MergeValues(original, copy, WallpaperFolder(model)).ToJson();
                // Compared as JSON values, so a copy that differs only in layout (or 75 against 75.0) is left alone.
                if (!SameJson(merged, copyText!))
                {
                    WriteText(copyPath, merged);
                }
                return copyPath;
            }
        }

        /// <summary>Copies the wallpaper's file over the copy (restore defaults). Does nothing without a LivelyProperties.json path.</summary>
        /// <exception cref="LivelyPropertyException">The wallpaper's file is not valid.</exception>
        /// <exception cref="IOException">The wallpaper's file cannot be read, or the copy cannot be written.</exception>
        public void Reset(LibraryModel model, string displayId)
        {
            var copyPath = CopyPathFor(model, displayId);
            if (copyPath == null)
            {
                return;
            }
            lock (FileLock)
            {
                var originalText = File.ReadAllText(model.LivelyPropertyPath);
                LivelyPropertiesDocument.Parse(originalText);
                WriteText(copyPath, originalText);
            }
        }

        /// <exception cref="LivelyPropertyException">Not a valid LivelyProperties.json.</exception>
        /// <exception cref="IOException">Cannot be read.</exception>
        public LivelyPropertiesDocument Read(string copyPath)
        {
            ArgumentException.ThrowIfNullOrEmpty(copyPath);
            lock (FileLock)
            {
                return LivelyPropertiesDocument.Parse(File.ReadAllText(copyPath));
            }
        }

        /// <summary>Replaces the file atomically (a temporary file renamed over it).</summary>
        public void Write(string copyPath, LivelyPropertiesDocument document)
        {
            ArgumentException.ThrowIfNullOrEmpty(copyPath);
            ArgumentNullException.ThrowIfNull(document);
            lock (FileLock)
            {
                WriteText(copyPath, document.ToJson());
            }
        }

        /// <summary>The folder the wallpaper's folderDropdown paths are relative to.</summary>
        private static string WallpaperFolder(LibraryModel model) => Path.GetDirectoryName(model.LivelyPropertyPath)!;

        private static bool SameJson(string a, string b) => SameJson(ParseToken(a), ParseToken(b));

        /// <summary>Equal JSON with properties in the same order; numbers compare by value (a slider's 75 equals 75.0).</summary>
        private static bool SameJson(JToken a, JToken b)
        {
            switch (a)
            {
                case JValue va when b is JValue vb:
                    return IsNumber(va) && IsNumber(vb) ? (double)va == (double)vb : JToken.DeepEquals(va, vb);
                case JObject oa when b is JObject ob:
                    return oa.Count == ob.Count
                        && oa.Properties().Zip(ob.Properties()).All(p => p.First.Name == p.Second.Name && SameJson(p.First.Value, p.Second.Value));
                case JArray aa when b is JArray ab:
                    return aa.Count == ab.Count && aa.Zip(ab).All(p => SameJson(p.First, p.Second));
                default:
                    return false;
            }
        }

        private static bool IsNumber(JValue value) => value.Type is JTokenType.Integer or JTokenType.Float;

        private static JToken ParseToken(string json)
        {
            using var reader = new JsonTextReader(new StringReader(json)) { DateParseHandling = DateParseHandling.None };
            return JToken.ReadFrom(reader);
        }

        private static string Segment(string name)
        {
            var safe = PathNames.SafeFileName(name);
            return safe is "" or "." or ".." ? "_" : safe;
        }

        private static void WriteText(string path, string text)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var tmp = path + ".tmp";
            try
            {
                File.WriteAllText(tmp, text);
                File.Move(tmp, path, overwrite: true);
            }
            catch
            {
                try
                {
                    File.Delete(tmp);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                }
                throw;
            }
        }
    }
}
