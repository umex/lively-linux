using Tmds.DBus.Protocol;

namespace lively.Core.NowPlaying
{
    /// <summary>
    /// The parts of an MPRIS <c>Metadata</c> property the core uses
    /// (https://www.freedesktop.org/wiki/Specifications/mpris-spec/metadata/). Players do not all follow the spec,
    /// so reading is tolerant: a missing key, an empty string or a value of an unexpected type leaves the field
    /// null (0, empty) and never throws.
    /// </summary>
    internal sealed class MprisTrack
    {
        public string? Title { get; init; }
        /// <summary><c>xesam:artist</c>, the artists joined with ", ".</summary>
        public string? Artist { get; init; }
        public string? Album { get; init; }
        /// <summary><c>xesam:albumArtist</c>, the artists joined with ", ".</summary>
        public string? AlbumArtist { get; init; }
        /// <summary>0 when missing or not an integer.</summary>
        public int TrackNumber { get; init; }
        public List<string> Genres { get; init; } = new();
        public string? ArtUrl { get; init; }
        public string? TrackId { get; init; }

        public static MprisTrack FromMetadata(Dictionary<string, VariantValue> metadata)
        {
            ArgumentNullException.ThrowIfNull(metadata);
            return new MprisTrack
            {
                Title = GetString(metadata, "xesam:title"),
                Artist = Join(GetStrings(metadata, "xesam:artist")),
                Album = GetString(metadata, "xesam:album"),
                AlbumArtist = Join(GetStrings(metadata, "xesam:albumArtist")),
                TrackNumber = GetInt(metadata, "xesam:trackNumber"),
                Genres = GetStrings(metadata, "xesam:genre"),
                ArtUrl = GetString(metadata, "mpris:artUrl"),
                TrackId = GetString(metadata, "mpris:trackid"),
            };
        }

        private static bool TryGet(Dictionary<string, VariantValue> metadata, string key, out VariantValue value)
        {
            if (!metadata.TryGetValue(key, out value))
            {
                return false;
            }
            // A value wrapped in an extra variant ("v" inside the "a{sv}") is read as the value itself.
            while (value.Type == VariantValueType.Variant)
            {
                value = value.GetVariantValue();
            }
            return true;
        }

        /// <summary>A string or object path ("s" or "o"); null when missing, empty or of another type.</summary>
        private static string? GetString(Dictionary<string, VariantValue> metadata, string key)
        {
            try
            {
                return TryGet(metadata, key, out var value) ? AsString(value) : null;
            }
            catch (Exception)
            {
                return null;
            }
        }

        private static string? AsString(VariantValue value)
        {
            var text = value.Type switch
            {
                VariantValueType.String => value.GetString(),
                VariantValueType.ObjectPath => value.GetObjectPathAsString(),
                _ => null,
            };
            return string.IsNullOrEmpty(text) ? null : text;
        }

        /// <summary>
        /// An array of strings ("as", or "av" of strings), or a single string ("s", as some players send);
        /// empty strings are skipped. Empty when missing or of another type.
        /// </summary>
        private static List<string> GetStrings(Dictionary<string, VariantValue> metadata, string key)
        {
            var result = new List<string>();
            try
            {
                if (!TryGet(metadata, key, out var value))
                {
                    return result;
                }
                if (value.Type == VariantValueType.String)
                {
                    AddIfNotEmpty(result, value.GetString());
                }
                else if (value.Type == VariantValueType.Array && value.ItemType == VariantValueType.String)
                {
                    foreach (var item in value.GetArray<string>())
                    {
                        AddIfNotEmpty(result, item);
                    }
                }
                else if (value.Type == VariantValueType.Array && value.ItemType == VariantValueType.Variant)
                {
                    for (var i = 0; i < value.Count; i++)
                    {
                        var item = value.GetItem(i);
                        while (item.Type == VariantValueType.Variant)
                        {
                            item = item.GetVariantValue();
                        }
                        if (item.Type == VariantValueType.String)
                        {
                            AddIfNotEmpty(result, item.GetString());
                        }
                    }
                }
            }
            catch (Exception)
            {
                result.Clear();
            }
            return result;
        }

        private static void AddIfNotEmpty(List<string> list, string? text)
        {
            if (!string.IsNullOrEmpty(text))
            {
                list.Add(text);
            }
        }

        private static string? Join(List<string> parts) => parts.Count == 0 ? null : string.Join(", ", parts);

        /// <summary>Any integer kind that fits a non-negative int; 0 otherwise.</summary>
        private static int GetInt(Dictionary<string, VariantValue> metadata, string key)
        {
            try
            {
                if (!TryGet(metadata, key, out var value))
                {
                    return 0;
                }
                long number = value.Type switch
                {
                    VariantValueType.Byte => value.GetByte(),
                    VariantValueType.Int16 => value.GetInt16(),
                    VariantValueType.UInt16 => value.GetUInt16(),
                    VariantValueType.Int32 => value.GetInt32(),
                    VariantValueType.UInt32 => value.GetUInt32(),
                    VariantValueType.Int64 => value.GetInt64(),
                    VariantValueType.UInt64 => value.GetUInt64() > int.MaxValue ? -1 : (long)value.GetUInt64(),
                    _ => 0,
                };
                return number is >= 0 and <= int.MaxValue ? (int)number : 0;
            }
            catch (Exception)
            {
                return 0;
            }
        }
    }
}
