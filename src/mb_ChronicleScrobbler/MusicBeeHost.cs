using System;
using System.Runtime.InteropServices;
using Chronicle.MusicBee;

namespace MusicBeePlugin
{
    /// <summary>
    /// The few MusicBee API calls this plugin uses, read straight from the host's function table. MusicBee hands the plugin a
    /// pointer to a struct: an Int16 interface version, an Int16 API revision, then one function pointer per API call in a fixed
    /// order (read from the shipped API, see docs/plans). Only the slots used are taken, so the rest of the table does not matter.
    /// </summary>
    internal sealed class MusicBeeHost
    {
        public const int MinInterfaceVersion = 30, MinApiRevision = 35;
        public const int TagAlbum = 30, TagAlbumArtist = 31, TagArtist = 32, TagTrackTitle = 65;
        private const int StatePlaying = 3, StateLoading = 1, StatePaused = 6;

        private delegate void TraceFn(string text);
        private delegate string StringFn();
        private delegate int IntFn();
        private delegate bool BoolFn();
        private delegate string TagFn(int field);

        // MusicBee's function table: two Int16s, then one entry per API call in a fixed order (the order of the shipped API).
        // The calls this plugin does not use are kept as raw pointers so the layout lines up.
        [StructLayout(LayoutKind.Sequential)]
        private struct Table
        {
            public short InterfaceVersion, ApiRevision;
            public IntPtr MB_ReleaseString;                       // 2
            public TraceFn MB_Trace;                              // 3
            public StringFn Setting_GetPersistentStoragePath;     // 4
            public IntPtr S5, S6, S7, S8, S9, S10, S11, S12, S13, S14, S15; // 5..15
            public IntFn Player_GetPosition;                      // 16
            public IntPtr S17;
            public IntFn Player_GetPlayState;                     // 18
            public IntPtr S19, S20, S21, S22, S23, S24, S25, S26, S27, S28, S29, S30, S31, S32, S33, S34, S35, S36, S37; // 19..37
            public BoolFn Player_GetScrobbleEnabled;              // 38
            public IntPtr S39;
            public StringFn NowPlaying_GetFileUrl;                // 40
            public IntFn NowPlaying_GetDuration;                  // 41
            public IntPtr S42;
            public TagFn NowPlaying_GetFileTag;                   // 43
        }

        private readonly TraceFn _trace;
        private readonly StringFn _storagePath;
        private readonly IntFn _position, _playState, _duration;
        private readonly BoolFn _scrobbleEnabled;
        private readonly StringFn _fileUrl;
        private readonly TagFn _fileTag;

        public short InterfaceVersion { get; }
        public short ApiRevision { get; }

        private MusicBeeHost(IntPtr table)
        {
            var t = (Table)Marshal.PtrToStructure(table, typeof(Table))!;
            InterfaceVersion = t.InterfaceVersion; ApiRevision = t.ApiRevision;
            _trace = t.MB_Trace; _storagePath = t.Setting_GetPersistentStoragePath; _position = t.Player_GetPosition;
            _playState = t.Player_GetPlayState; _scrobbleEnabled = t.Player_GetScrobbleEnabled;
            _fileUrl = t.NowPlaying_GetFileUrl; _duration = t.NowPlaying_GetDuration; _fileTag = t.NowPlaying_GetFileTag;
        }

        /// <summary>Null when this MusicBee is older than the API the layout was read from.</summary>
        public static MusicBeeHost? Create(IntPtr table, out string problem)
        {
            problem = "";
            var version = Marshal.ReadInt16(table, 0);
            var revision = Marshal.ReadInt16(table, 2);
            if (version < MinInterfaceVersion || (version == MinInterfaceVersion && revision < MinApiRevision))
            {
                problem = "This MusicBee is older than the plugin supports (interface " + version + "." + revision + ").";
                return null;
            }
            return new MusicBeeHost(table);
        }

        public void Trace(string text) { try { _trace("Chronicle scrobbler: " + text); } catch (Exception) { } }
        public string StoragePath() => _storagePath() ?? "";

        public Observation Observe()
        {
            var raw = _playState();
            return new Observation
            {
                State = raw == StatePlaying ? PlayerState.Playing : raw == StateLoading ? PlayerState.Loading
                      : raw == StatePaused ? PlayerState.Paused : PlayerState.Stopped,
                FileUrl = _fileUrl() ?? "",
                PositionMs = _position(),
                DurationMs = _duration(),
                ScrobbleEnabled = _scrobbleEnabled(),
                ReadTrack = ReadTrack,
            };
        }

        private TrackInfo? ReadTrack()
        {
            var artist = _fileTag(TagArtist);
            if (string.IsNullOrWhiteSpace(artist)) artist = _fileTag(TagAlbumArtist);
            return new TrackInfo { Artist = artist ?? "", Album = _fileTag(TagAlbum) ?? "", Title = _fileTag(TagTrackTitle) ?? "" };
        }
    }
}
