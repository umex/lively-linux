using System;
using System.Collections.Generic;
using Newtonsoft.Json;

namespace lively.Models
{
    /// <summary>
    /// The track that is playing now, as sent to players in <see cref="Message.LivelySystemNowPlaying"/>.
    /// Mirrors upstream Lively's NowPlayingModel: same property names and order, so the JSON matches.
    /// </summary>
    [Serializable]
    public class NowPlayingInfo
    {
        public string AlbumArtist { get; set; }
        public string AlbumTitle { get; set; }
        public int AlbumTrackCount { get; set; }
        public string Artist { get; set; }
        /// <summary>
        /// Empty, never null, by default. Replaced (not appended to) when read from JSON.
        /// </summary>
        [JsonProperty(ObjectCreationHandling = ObjectCreationHandling.Replace)]
        public List<string> Genres { get; set; }
        /// <summary>"Music" for MPRIS tracks.</summary>
        public string PlaybackType { get; set; }
        /// <summary>Always "" (upstream read it from the Windows media session, MPRIS has no equivalent).</summary>
        public string Subtitle { get; set; }
        /// <summary>Cover image as base64 without a "data:" prefix, or null when there is none.</summary>
        public string Thumbnail { get; set; }
        public string Title { get; set; }
        public int TrackNumber { get; set; }

        public NowPlayingInfo()
        {
            Genres = new List<string>();
        }
    }
}
