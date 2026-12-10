using lively.Models;

namespace lively.Core.NowPlaying
{
    /// <summary>
    /// An MPRIS track as the <see cref="NowPlayingInfo"/> sent to players. String fields are "" rather than null:
    /// upstream wallpapers concatenate them without checking.
    /// </summary>
    internal static class NowPlayingMapper
    {
        public const string MusicPlaybackType = "Music";

        /// <param name="thumbnailBase64">The cover as base64 without a "data:" prefix, or null when there is none.</param>
        public static NowPlayingInfo ToInfo(MprisTrack track, string? thumbnailBase64)
        {
            ArgumentNullException.ThrowIfNull(track);
            return new NowPlayingInfo
            {
                AlbumArtist = track.AlbumArtist ?? "",
                AlbumTitle = track.Album ?? "",
                // MPRIS has no track count.
                AlbumTrackCount = 0,
                Artist = track.Artist ?? "",
                Genres = new List<string>(track.Genres),
                PlaybackType = MusicPlaybackType,
                Subtitle = "",
                Thumbnail = thumbnailBase64,
                Title = track.Title ?? "",
                TrackNumber = track.TrackNumber,
            };
        }
    }
}
