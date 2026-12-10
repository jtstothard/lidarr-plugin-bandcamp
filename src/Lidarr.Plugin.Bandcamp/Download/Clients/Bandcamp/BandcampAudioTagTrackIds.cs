using System;
using System.Reflection;

namespace NzbDrone.Core.Download.Clients.Bandcamp
{
    /// <summary>
    /// Writes MusicBrainz recording and release-track IDs onto Lidarr's <c>AudioTag</c>
    /// across both property generations, chosen from the loaded type:
    /// <list type="bullet">
    /// <item>Lidarr 3.x and earlier: <c>MusicBrainzTrackId</c> = recording, <c>MusicBrainzReleaseTrackId</c> = release track.</item>
    /// <item>Lidarr 4.x: <c>MusicBrainzTrackId</c> = release track, <c>MusicBrainzRecordingId</c> = recording.</item>
    /// </list>
    /// Neither generation-specific property is a compile-time reference: a direct call to the
    /// removed member makes the whole retag method fail to JIT on Lidarr 4.
    /// </summary>
    internal static class BandcampAudioTagTrackIds
    {
        internal const string TrackIdProperty = "MusicBrainzTrackId";
        internal const string LegacyReleaseTrackIdProperty = "MusicBrainzReleaseTrackId";
        internal const string RecordingIdProperty = "MusicBrainzRecordingId";

        /// <summary>
        /// Sets the IDs that have values and leaves the rest as they were. Returns false, writing
        /// nothing, when the tag type matches neither generation.
        /// </summary>
        public static bool TryApply(object tag, string? recordingId, string? releaseTrackId)
        {
            ArgumentNullException.ThrowIfNull(tag);

            var type = tag.GetType();
            var trackId = StringProperty(type, TrackIdProperty);
            var recording = StringProperty(type, RecordingIdProperty);
            var legacyReleaseTrack = StringProperty(type, LegacyReleaseTrackIdProperty);

            if (trackId == null || (recording == null) == (legacyReleaseTrack == null))
            {
                return false;
            }

            if (recording != null)
            {
                SetIfPresent(tag, recording, recordingId);
                SetIfPresent(tag, trackId, releaseTrackId);
            }
            else
            {
                SetIfPresent(tag, trackId, recordingId);
                SetIfPresent(tag, legacyReleaseTrack!, releaseTrackId);
            }

            return true;
        }

        private static void SetIfPresent(object tag, PropertyInfo property, string? value)
        {
            if (value != null)
            {
                property.SetValue(tag, value);
            }
        }

        private static PropertyInfo? StringProperty(Type type, string name)
        {
            var property = type.GetProperty(name, BindingFlags.Public | BindingFlags.Instance);
            return property != null && property.PropertyType == typeof(string) && property.CanRead && property.CanWrite
                ? property
                : null;
        }
    }
}
