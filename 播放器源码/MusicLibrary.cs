using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Text;
using System.Text.RegularExpressions;

namespace LocalMusic
{
    internal enum Category { Single, Collection }
    internal enum LibraryView { All, Singles, Collections, Favorites, Artists }
    public enum PlaybackMode { Sequence, Shuffle, RepeatAll, RepeatOne }

    [DataContract]
    public sealed class TrackEdit
    {
        [DataMember] public string Title;
        [DataMember] public string Detail;
        [DataMember] public string Artist;
    }

    [DataContract]
    public class LibraryPreferences
    {
        [DataMember] public string LastTrack;
        [DataMember] public double LastPosition;
        [DataMember] public List<string> Favorites = new List<string>();
        [DataMember] public Dictionary<string, TrackEdit> Edits = new Dictionary<string, TrackEdit>(StringComparer.OrdinalIgnoreCase);

        [OnDeserialized]
        private void RestoreLibraryDefaults(StreamingContext context)
        {
            Favorites = Favorites ?? new List<string>();
            Edits = Edits == null
                ? new Dictionary<string, TrackEdit>(StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, TrackEdit>(Edits, StringComparer.OrdinalIgnoreCase);
        }
    }

    [DataContract]
    public sealed class Preferences : LibraryPreferences
    {
        [DataMember] public string DisplayName;
        [DataMember] public bool LightTheme;
        [DataMember] public double PlaybackSpeed = 1;
        [DataMember] public BackgroundPreferences Background;
        [DataMember] public double Volume = .7;
        [DataMember] public double PreviousVolume = .7;
        [DataMember] public PlaybackMode Mode;
        [DataMember] public string SelectedLibrary;
        [DataMember] public Dictionary<string, LibraryPreferences> Libraries =
            new Dictionary<string, LibraryPreferences>(StringComparer.OrdinalIgnoreCase);

        [OnDeserializing]
        private void SetDefaults(StreamingContext context)
        {
            Volume = .7;
            PreviousVolume = .7;
            PlaybackSpeed = 1;
        }

        [OnDeserialized]
        private void RestoreLibraryMap(StreamingContext context)
        {
            Libraries = Libraries == null
                ? new Dictionary<string, LibraryPreferences>(StringComparer.OrdinalIgnoreCase)
                : new Dictionary<string, LibraryPreferences>(Libraries, StringComparer.OrdinalIgnoreCase);
        }
    }

    internal sealed class PreferencesFile
    {
        private readonly string _folder;
        private readonly string _path;
        private readonly DataContractJsonSerializer _serializer = new DataContractJsonSerializer(typeof(Preferences));
        public string DataDirectory { get { return _folder; } }

        public PreferencesFile(string library)
        {
            _folder = Path.Combine(library, ".本地音乐");
            _path = Path.Combine(_folder, "设置.json");
        }

        public Preferences Load()
        {
            try
            {
                if (File.Exists(_path))
                    using (var stream = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
                        return (Preferences)_serializer.ReadObject(stream) ?? new Preferences();
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            catch (SerializationException) { }
            return new Preferences();
        }

        public void Save(Preferences data)
        {
            Directory.CreateDirectory(_folder);
            string temporary = Path.Combine(_folder, Guid.NewGuid().ToString("N") + ".tmp");
            try
            {
                using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write))
                {
                    _serializer.WriteObject(stream, data);
                    stream.Flush();
                }
                if (File.Exists(_path))
                    File.Replace(temporary, _path, null);
                else
                    File.Move(temporary, _path);
            }
            finally
            {
                if (File.Exists(temporary))
                    File.Delete(temporary);
            }
        }
    }

    internal abstract class Observable : INotifyPropertyChanged
    {
        public event PropertyChangedEventHandler PropertyChanged;

        protected void Notify(string name)
        {
            var handler = PropertyChanged;
            if (handler != null)
                handler(this, new PropertyChangedEventArgs(name));
        }
    }

    internal sealed class Track : Observable
    {
        private static readonly Regex SingleName = new Regex(@"^《(?<title>[^》]+)》(?<detail>.*)$");
        private static readonly Regex CollectionName = new Regex(@"^(?<index>[0-9]+)[.．]\s*(?<title>\S.*)$");
        private readonly MediaMetadata _metadata;
        private TrackSearch _search;
        private bool _favorite;
        private bool _current;
        private int _number;
        private double _seconds;

        public string Key { get; private set; }
        public string Path { get; private set; }
        public string Title { get; private set; }
        public string Detail { get; private set; }
        public string Artist { get; private set; }
        public string[] ArtistNames { get; private set; }
        public char Initial { get { return _search.Initial; } }
        public string Subtitle { get { return StringComparer.OrdinalIgnoreCase.Equals(Detail, Artist) ? "" : Detail; } }
        public string PlaybackDetail
        {
            get
            {
                if (IsCollection)
                    return string.IsNullOrEmpty(Detail) ? CategoryLabel : Detail;
                if (string.IsNullOrEmpty(Artist))
                    return string.IsNullOrEmpty(Detail) ? CategoryLabel : Detail;
                return string.IsNullOrEmpty(Subtitle) ? Artist : Artist + "  ·  " + Subtitle;
            }
        }
        public Category Category { get; private set; }
        public int CollectionIndex { get; private set; }
        public long Size { get; private set; }
        public DateTime Written { get; private set; }
        public bool IsCollection { get { return Category == Category.Collection; } }
        public string CategoryLabel { get { return IsCollection ? "歌手合集" : "单曲"; } }
        public string LengthLabel { get { return Seconds > 0 ? DurationText.Format(Seconds) : "—"; } }

        public double Seconds
        {
            get { return _seconds; }
            set { if (_seconds != value) { _seconds = value; Notify("LengthLabel"); } }
        }

        public bool IsFavorite
        {
            get { return _favorite; }
            set { if (_favorite != value) { _favorite = value; Notify("IsFavorite"); } }
        }

        public bool IsCurrent
        {
            get { return _current; }
            set { if (_current != value) { _current = value; Notify("IsCurrent"); } }
        }

        public int Number
        {
            get { return _number; }
            set { if (_number != value) { _number = value; Notify("Number"); } }
        }

        public Track(FileInfo file, MediaMetadata metadata, TrackEdit edit)
        {
            Key = file.Name;
            Path = file.FullName;
            Size = file.Length;
            Written = file.LastWriteTimeUtc;
            _metadata = metadata;
            _seconds = metadata.Seconds;
            ApplyEdit(edit);
        }

        public void ApplyEdit(TrackEdit edit)
        {
            string stem = System.IO.Path.GetFileNameWithoutExtension(Key);
            Title = stem.Trim();
            Detail = "";
            CollectionIndex = int.MaxValue;
            Category = Category.Single;
            Match single = SingleName.Match(stem);
            Match collection = CollectionName.Match(stem);
            if (single.Success)
            {
                Title = single.Groups["title"].Value.Trim();
                Detail = Regex.Replace(single.Groups["detail"].Value, @"[\s_-]*音频$", "").Trim(' ', '_', '-');
            }
            else if (collection.Success)
            {
                Title = collection.Groups["title"].Value.Trim();
                Category = Category.Collection;
                int index;
                if (int.TryParse(collection.Groups["index"].Value, out index))
                    CollectionIndex = index;
            }
            if (edit != null)
            {
                Title = string.IsNullOrWhiteSpace(edit.Title) ? Title : edit.Title.Trim();
                if (edit.Detail != null)
                    Detail = edit.Detail.Trim();
            }
            ArtistNames = IsCollection ? new string[0] :
                Regex.Split(edit != null && edit.Artist != null ? edit.Artist : _metadata.Artist ?? "", @"[、;；]|\s+/\s+")
                    .Select(name => name.Trim()).Where(name => name.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            Artist = IsCollection ? Title : string.Join(" / ", ArtistNames);
            _search = new TrackSearch(Title, Artist, Detail, stem, _metadata.Title);
            Notify("Title");
            Notify("Detail");
            Notify("Artist");
            Notify("Subtitle");
            Notify("CategoryLabel");
            Notify("IsCollection");
        }

        public bool Matches(string term) { return _search.Matches(term); }
    }

    internal sealed class ArtistGroup
    {
        private readonly TrackSearch _search;
        public string Name { get; private set; }
        public int SongCount { get; private set; }
        public string CountLabel { get { return SongCount + " 首"; } }
        public char Initial { get { return _search.Initial; } }

        public ArtistGroup(string name, int songCount)
        {
            Name = name;
            SongCount = songCount;
            _search = new TrackSearch(name);
        }

        public bool Matches(string term) { return _search.Matches(term); }
    }

    internal static class DurationText
    {
        public static string Format(double seconds)
        {
            var time = TimeSpan.FromSeconds(Math.Max(0, Math.Floor(seconds)));
            if (time.TotalHours >= 1)
                return ((int)time.TotalHours).ToString(CultureInfo.InvariantCulture) + time.ToString(@"\:mm\:ss");
            return time.ToString(@"m\:ss");
        }
    }

    internal sealed class MediaMetadata
    {
        public double Seconds;
        public string Title;
        public string Artist;
    }

    internal sealed class ShellMediaMetadata : IDisposable
    {
        private readonly object _shell;
        private readonly object _folder;

        public ShellMediaMetadata(string folder)
        {
            try
            {
                var shellType = Type.GetTypeFromProgID("Shell.Application");
                if (shellType != null)
                {
                    _shell = Activator.CreateInstance(shellType);
                    _folder = ((dynamic)_shell).NameSpace(folder);
                }
            }
            catch (COMException) { }
            catch (Microsoft.CSharp.RuntimeBinder.RuntimeBinderException) { }
        }

        public MediaMetadata Read(string name)
        {
            var metadata = new MediaMetadata();
            if (_folder == null)
                return metadata;
            object item = null;
            try
            {
                item = ((dynamic)_folder).ParseName(name);
                object ticks = ReadProperty(item, "System.Media.Duration");
                if (ticks != null)
                    metadata.Seconds = Convert.ToDouble(ticks, CultureInfo.InvariantCulture) / TimeSpan.TicksPerSecond;
                metadata.Title = TextValue(ReadProperty(item, "System.Title"));
                metadata.Artist = TextValue(ReadProperty(item, "System.Music.Artist"));
                if (string.IsNullOrWhiteSpace(metadata.Artist))
                    metadata.Artist = TextValue(ReadProperty(item, "System.Music.AlbumArtist"));
            }
            catch (COMException) { }
            catch (Microsoft.CSharp.RuntimeBinder.RuntimeBinderException) { }
            catch (FormatException) { }
            catch (InvalidCastException) { }
            finally { Release(item); }
            return metadata;
        }

        private static object ReadProperty(object item, string name)
        {
            try { return item == null ? null : ((dynamic)item).ExtendedProperty(name); }
            catch (COMException) { return null; }
            catch (Microsoft.CSharp.RuntimeBinder.RuntimeBinderException) { return null; }
        }

        private static string TextValue(object value)
        {
            var values = value as Array;
            return values == null ? value as string :
                string.Join(" / ", values.OfType<string>().Where(text => !string.IsNullOrWhiteSpace(text)));
        }

        private static void Release(object value)
        {
            if (value != null && Marshal.IsComObject(value))
                Marshal.ReleaseComObject(value);
        }

        public void Dispose()
        {
            Release(_folder);
            Release(_shell);
        }
    }

    internal sealed class LyricLine : Observable
    {
        private bool _isActive;

        public double Seconds { get; set; }
        public string Text { get; set; }
        public bool IsActive
        {
            get { return _isActive; }
            set { if (_isActive != value) { _isActive = value; Notify("IsActive"); } }
        }
    }

    internal sealed class LyricsContent
    {
        public readonly List<LyricLine> Lines;
        public readonly bool Timed;
        public readonly string Label;

        public LyricsContent(List<LyricLine> lines, bool timed, string label)
        {
            Lines = lines;
            Timed = timed;
            Label = label;
        }
    }

    internal static class LocalLyrics
    {
        public const string FolderName = "歌词";
        private static readonly Regex Timestamp = new Regex(@"\[(?<minutes>\d{1,5}):(?<seconds>\d{1,2})(?:[.:](?<fraction>\d{1,3}))?\]");
        private static readonly Regex Offset = new Regex(@"^\s*\[offset:(?<offset>[+-]?\d+)\]", RegexOptions.IgnoreCase | RegexOptions.Multiline);

        public static LyricsContent Read(string audioPath)
        {
            string folder = Path.GetDirectoryName(audioPath);
            string stem = Path.GetFileNameWithoutExtension(audioPath);
            string normalized = Regex.Replace(stem, @"\s+》", "》").TrimEnd();
            foreach (string location in new[] { Path.Combine(folder, FolderName), folder })
            {
                foreach (string name in new[] { stem, normalized }.Distinct(StringComparer.OrdinalIgnoreCase))
                {
                    string file = Path.Combine(location, name + ".lrc");
                    if (!File.Exists(file))
                        continue;
                    List<LyricLine> lines = Parse(ReadText(file));
                    if (lines.Count > 0)
                        return new LyricsContent(lines, true, "本地歌词");
                }
            }
            if (string.Equals(Path.GetExtension(audioPath), ".mp3", StringComparison.OrdinalIgnoreCase))
                return Mp3Lyrics.Read(audioPath);
            return null;
        }

        private static string ReadText(string file)
        {
            try
            {
                return File.ReadAllText(file, new UTF8Encoding(false, true));
            }
            catch (DecoderFallbackException)
            {
                return File.ReadAllText(file, Encoding.GetEncoding(54936));
            }
        }

        internal static List<LyricLine> Parse(string content)
        {
            var result = new List<LyricLine>();
            Match offsetTag = Offset.Match(content);
            int offset;
            int.TryParse(offsetTag.Groups["offset"].Value, out offset);
            using (var reader = new StringReader(content))
            {
                string line;
                while ((line = reader.ReadLine()) != null)
                {
                    MatchCollection stamps = Timestamp.Matches(line);
                    if (stamps.Count == 0)
                        continue;
                    string words = Timestamp.Replace(line, "").Trim();
                    foreach (Match stamp in stamps)
                    {
                        int minutes = int.Parse(stamp.Groups["minutes"].Value, CultureInfo.InvariantCulture);
                        int seconds = int.Parse(stamp.Groups["seconds"].Value, CultureInfo.InvariantCulture);
                        string decimals = stamp.Groups["fraction"].Value;
                        int milliseconds = int.Parse(decimals.PadRight(3, '0'), CultureInfo.InvariantCulture);
                        double time = minutes * 60 + seconds + (milliseconds + (double)offset) / 1000;
                        result.Add(new LyricLine { Seconds = Math.Max(0, time), Text = words });
                    }
                }
            }
            return result.OrderBy(line => line.Seconds).GroupBy(line => line.Seconds)
                .Select(group => new LyricLine { Seconds = group.Key, Text = string.Join(Environment.NewLine, group.Select(line => line.Text).Distinct()) })
                .ToList();
        }
    }
}
