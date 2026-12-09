using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace LocalMusic
{
    internal static class Program
    {
        [STAThread]
        private static void Main()
        {
            string directory = AppDomain.CurrentDomain.BaseDirectory;
            string lockName;
            using (var hash = SHA256.Create())
                lockName = "Local\\LocalMusic-" + Convert.ToBase64String(hash.ComputeHash(Encoding.UTF8.GetBytes(directory.ToUpperInvariant()))).Replace('/', '_');
            bool ownsMutex;
            using (var instance = new Mutex(true, lockName, out ownsMutex))
            {
                if (!ownsMutex)
                {
                    MessageBox.Show("这个音乐文件夹的播放器已经打开。", "本地音乐", MessageBoxButton.OK, MessageBoxImage.Information);
                    return;
                }
                try
                {
                    var app = new Application { ShutdownMode = ShutdownMode.OnMainWindowClose };
                    app.Run(new PlayerWindow(directory).View);
                }
                catch (Exception error)
                {
                    MessageBox.Show("播放器启动失败。\n" + error.GetBaseException().Message, "本地音乐", MessageBoxButton.OK, MessageBoxImage.Error);
                }
            }
        }
    }

    internal sealed class PlayerWindow
    {
        private sealed class HistoryEntry
        {
            public string Key;
            public string Anchor;
            public PlaybackScope Scope;
        }

        private struct PlaybackScope
        {
            public readonly LibraryView View;
            public readonly string Artist;
            public readonly char Letter;

            public PlaybackScope(LibraryView view, string artist, char letter)
            {
                View = view;
                Artist = artist;
                Letter = letter;
            }
        }

        private sealed class QueueRow
        {
            public string Key { get; set; }
            public string Title { get; set; }
            public string Kind { get; set; }
            public bool Manual { get; set; }
            public Visibility RemoveVisibility { get { return Manual ? Visibility.Visible : Visibility.Collapsed; } }
        }

        private enum SideView { Closed, Lyrics, Queue }
        private const string PhoneLibrary = @"D:\9.手机歌曲";
        private static readonly string[] LibraryNavButtons = { "AllNav", "SinglesNav", "CollectionsNav", "FavoritesNav", "ArtistsNav" };
        private static readonly string[] JumpButtons = { "Back30", "Back15", "Forward15", "Forward30" };
        private static readonly HashSet<string> MediaExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".mp3", ".wav", ".flac", ".m4a", ".aac", ".wma", ".mp4", ".m4v", ".mov",
            ".wmv", ".avi", ".mkv", ".webm", ".mpg", ".mpeg", ".3gp"
        };

        private readonly string _programDirectory;
        private string _directory;
        private LibraryPreferences _library;
        private readonly PreferencesFile _settingsFile;
        private readonly Preferences _preferences;
        private readonly ResourceDictionary _theme = new ResourceDictionary();
        private readonly HashSet<string> _favorites;
        private readonly Dictionary<string, Track> _tracks = new Dictionary<string, Track>(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _failed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private readonly List<string> _manualQueue = new List<string>();
        private readonly Stack<HistoryEntry> _history = new Stack<HistoryEntry>();
        private readonly Dictionary<string, double> _shuffleRank = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _cyclePlayed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private readonly Random _random = new Random();
        private readonly DispatcherTimer _playTimer;
        private readonly DispatcherTimer _scanTimer;
        private readonly DispatcherTimer _saveTimer;
        private readonly DispatcherTimer _statusTimer;
        private readonly DispatcherTimer _spectrumTimer;

        private readonly ListBox _trackList;
        private readonly ListBox _artistList;
        private readonly Dictionary<char, Button> _alphabetButtons = new Dictionary<char, Button>();
        private readonly TextBox _search;
        private readonly ListBox _lyricsList;
        private readonly ListBox _queueList;
        private readonly Slider _seek;
        private readonly Slider _volume;
        private readonly Slider _speed;
        private readonly Popup _speedPopup;
        private readonly VinylVisualizer _vinyl = new VinylVisualizer();
        private readonly PlaybackSpectrum _spectrum = new PlaybackSpectrum();
        private readonly Image _videoImage;
        private BitmapSource _backgroundSource;
        private FileSystemWatcher _watcher;
        private List<Track> _ordered = new List<Track>();
        private LibraryView _view;
        private PlaybackScope _playbackScope;
        private string _selectedArtist;
        private char _initial;
        private PlaybackMode _mode;
        private SideView _side;
        private bool _showPlayback;
        private PlaybackFullscreen _fullscreen;
        private Track _current;
        private MediaPlayer _player;
        private string _anchor;
        private DateTime _openingSince;
        private DateTime _lastSaved;
        private bool _opened;
        private bool _playing;
        private bool _closing;
        private bool _ended;
        private string _playbackError;
        private bool _dragging;
        private bool _updatingSeek;
        private double _pendingPosition;
        private LyricsContent _lyricContent;
        private List<LyricLine> _lyrics = new List<LyricLine>();
        private int _lyricIndex = -1;

        public Window View { get; private set; }

        public PlayerWindow(string directory)
        {
            _programDirectory = NormalizeDirectory(directory);
            _settingsFile = new PreferencesFile(_programDirectory);
            _preferences = _settingsFile.Load();
            if (_preferences.Background != null)
                _backgroundSource = BackgroundPicture.OpenCache(_settingsFile.DataDirectory, _preferences.Background.CacheName);
            string selected = NormalizeDirectory(_preferences.SelectedLibrary);
            bool usingFallback = selected != null && !CanReadDirectory(selected);
            _directory = selected == null || usingFallback ? _programDirectory : selected;
            _library = GetLibraryPreferences(_directory);
            _favorites = new HashSet<string>(_library.Favorites, StringComparer.OrdinalIgnoreCase);
            _mode = Enum.IsDefined(typeof(PlaybackMode), _preferences.Mode) ? _preferences.Mode : PlaybackMode.Sequence;

            var assembly = Assembly.GetExecutingAssembly();
            using (Stream xaml = assembly.GetManifestResourceStream("LocalMusic.MainWindow.xaml"))
                View = (Window)XamlReader.Load(xaml);
            View.Resources.MergedDictionaries.Add(_theme);
            ApplyTheme();
            UpdateBackdrop();
            using (Stream icon = assembly.GetManifestResourceStream("LocalMusic.App.ico"))
            {
                var image = new IconBitmapDecoder(icon, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
                View.Icon = image.Frames.OrderBy(frame => frame.PixelWidth).Last();
            }

            _trackList = Find<ListBox>("TrackList");
            _artistList = Find<ListBox>("ArtistList");
            _search = Find<TextBox>("SearchBox");
            _lyricsList = Find<ListBox>("LyricsList");
            _queueList = Find<ListBox>("QueueList");
            _videoImage = Find<Image>("VideoImage");
            _seek = Find<Slider>("SeekSlider");
            _volume = Find<Slider>("VolumeSlider");
            _volume.Value = BoundVolume(_preferences.Volume, .7);
            _preferences.PreviousVolume = BoundVolume(_preferences.PreviousVolume, .7);
            _speed = Find<Slider>("SpeedSlider");
            _speedPopup = Find<Popup>("SpeedPopup");
            _speedPopup.Resources.MergedDictionaries.Add(_theme);
            _preferences.PlaybackSpeed = BackgroundPicture.Limit(_preferences.PlaybackSpeed, .5, 3, 1);
            _speed.Value = _preferences.PlaybackSpeed;

            _playTimer = Timer(120, OnPlaybackTick);
            _scanTimer = Timer(550, () => { _scanTimer.Stop(); ScanLibrary(); });
            _saveTimer = Timer(450, () => { _saveTimer.Stop(); Save(); });
            _statusTimer = Timer(5200, () =>
            {
                _statusTimer.Stop();
                Find<TextBlock>("Status").Visibility = Visibility.Collapsed;
                Find<TextBlock>("StageStatus").Visibility = Visibility.Collapsed;
            });
            _spectrumTimer = Timer(32, OnSpectrumTick);
            Find<Border>("VinylSurface").Child = _vinyl;

            WindowGeometry.UseMonitorWorkArea(View);
            WireControls();
            UpdatePlayerName();
            UpdateFolderLabel();
            UpdateModeButton();
            UpdateVolumeButton();
            UpdateSpeedButton();
            UpdateTransport();
            UpdatePlaybackPanel();
            View.Loaded += delegate
            {
                BeginWatching();
                ScanLibrary();
                RestoreLastTrack();
                if (usingFallback)
                    ShowStatus("上次使用的文件夹无法访问，已打开程序所在的曲库");
                _playTimer.Start();
            };
            View.Closing += delegate
            {
                _closing = true;
                if (_fullscreen != null)
                    _fullscreen.Close();
                _playTimer.Stop();
                _scanTimer.Stop();
                _saveTimer.Stop();
                _statusTimer.Stop();
                _spectrumTimer.Stop();
                _spectrum.Reset();
                StopWatching();
                Save();
                ClosePlayer();
            };
        }

        private T Find<T>(string name) where T : class { return (T)View.FindName(name); }
        private object Icon(string name) { return View.FindResource(name); }

        private DispatcherTimer Timer(int milliseconds, Action tick)
        {
            var timer = new DispatcherTimer(DispatcherPriority.Background, View.Dispatcher);
            timer.Interval = TimeSpan.FromMilliseconds(milliseconds);
            timer.Tick += delegate { tick(); };
            return timer;
        }

        private void OnClick(string name, Action action) { Find<Button>(name).Click += delegate { action(); }; }

        private void SetIcon(string name, string icon) { Find<ContentControl>(name).Content = Icon(icon); }

        private void ApplyTheme()
        {
            PlayerTheme.Apply(_theme, _preferences.LightTheme, _backgroundSource != null);
            _vinyl.SetTheme(_theme);
            Find<RadioButton>(_preferences.LightTheme ? "LightTheme" : "DarkTheme").IsChecked = true;
        }

        private void ChooseTheme(bool light)
        {
            if (_preferences.LightTheme == light)
                return;
            _preferences.LightTheme = light;
            ApplyTheme();
            ScheduleSave();
        }

        private void WireControls()
        {
            OnClick("MinimizeButton", () => View.WindowState = WindowState.Minimized);
            OnClick("MaximizeButton", () => View.WindowState = View.WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized);
            OnClick("CloseButton", View.Close);
            OnClick("RenamePlayer", RenamePlayer);
            Find<RadioButton>("LightTheme").Click += delegate { ChooseTheme(true); };
            Find<RadioButton>("DarkTheme").Click += delegate { ChooseTheme(false); };
            OnClick("BackgroundButton", ChooseBackground);
            View.StateChanged += delegate { SetIcon("MaximizeGlyph", View.WindowState == WindowState.Maximized ? "RestoreIcon" : "MaximizeIcon"); };
            foreach (string name in LibraryNavButtons)
            {
                Button nav = Find<Button>(name);
                nav.Click += delegate
                {
                    _view = (LibraryView)Enum.Parse(typeof(LibraryView), nav.Tag.ToString());
                    _initial = '\0';
                    _selectedArtist = null;
                    if (_view == LibraryView.Artists)
                        _search.Clear();
                    ShowPlaybackView(false);
                    UpdateLibraryView();
                    UpdateQueue();
                };
            }

            _search.TextChanged += delegate { UpdateLibraryView(); };
            CreateAlphabet();
            OnClick("BackToArtists", () => OpenArtist(null));
            _artistList.AddHandler(Button.ClickEvent, new RoutedEventHandler((sender, args) =>
            {
                var button = args.OriginalSource as Button;
                var artist = button == null ? null : button.DataContext as ArtistGroup;
                if (artist != null && Equals(button.Tag, "open-artist"))
                {
                    OpenArtist(artist.Name);
                    args.Handled = true;
                }
            }));
            OnClick("ClearSearch", () => { _search.Clear(); _search.Focus(); });
            OnClick("RefreshLibrary", ScanLibrary);
            OnClick("FolderButton", ShowFolderMenu);
            OnClick("PlayAll", PlayCurrentView);
            OnClick("NowPlayingNav", () => ShowPlaybackView(true));
            OnClick("BackToLibrary", () => ShowPlaybackView(false));
            OnClick("FullscreenButton", ToggleFullscreen);
            Find<Border>("PlaybackStage").PreviewMouseLeftButtonDown += (sender, args) =>
            {
                if (args.ClickCount == 2 && _opened)
                {
                    args.Handled = true;
                    ToggleFullscreen();
                }
            };
            OnClick("MainPlay", TogglePlayback);
            OnClick("PreviousButton", () => { PreviousTrack(); if (_current != null) ShowPlaybackView(true); });
            OnClick("NextButton", () => { PlayNext(false); if (_current != null) ShowPlaybackView(true); });
            OnClick("Back30", () => JumpBy(-30));
            OnClick("Back15", () => JumpBy(-15));
            OnClick("Forward15", () => JumpBy(15));
            OnClick("Forward30", () => JumpBy(30));
            OnClick("ModeButton", ShowPlaybackModes);
            OnClick("FavoriteCurrent", () => { if (_current != null) ToggleFavorite(_current); });
            OnClick("LyricsButton", () => SetSide(_side == SideView.Lyrics ? SideView.Closed : SideView.Lyrics));
            OnClick("QueueButton", () => SetSide(_side == SideView.Queue ? SideView.Closed : SideView.Queue));
            OnClick("ClosePane", () => SetSide(SideView.Closed));
            OnClick("MuteButton", ToggleMute);
            OnClick("SpeedButton", () => { _speedPopup.IsOpen = !_speedPopup.IsOpen; });
            OnClick("ResetSpeed", () => { _speed.Value = 1; _speedPopup.IsOpen = false; });
            _speed.ValueChanged += (sender, args) => SetPlaybackSpeed(args.NewValue);
            _speedPopup.Child.PreviewKeyDown += (sender, args) =>
            {
                if (args.Key == Key.Escape)
                {
                    _speedPopup.IsOpen = false;
                    args.Handled = true;
                }
            };

            _trackList.MouseDoubleClick += (sender, args) =>
            {
                if (FindParent<Button>(args.OriginalSource as DependencyObject) != null)
                    return;
                var row = FindParent<ListBoxItem>(args.OriginalSource as DependencyObject);
                if (row != null)
                    SelectTrack((Track)row.DataContext);
            };
            _trackList.PreviewMouseRightButtonUp += (sender, args) =>
            {
                var row = FindParent<ListBoxItem>(args.OriginalSource as DependencyObject);
                if (row == null)
                    return;
                args.Handled = true;
                ShowTrackMenu((Track)row.DataContext, row, PlacementMode.MousePoint);
            };
            _trackList.AddHandler(Button.ClickEvent, new RoutedEventHandler(OnRowButton));
            _trackList.SizeChanged += (sender, args) =>
            {
                bool compact = args.NewSize.Width < 470;
                _trackList.Tag = compact;
                Find<ColumnDefinition>("ArtistColumn").Width = new GridLength(compact ? 105 : 154);
                Find<ColumnDefinition>("CategoryColumn").Width = new GridLength(compact ? 0 : 100);
                Find<TextBlock>("CategoryHeading").Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
            };

            _queueList.MouseDoubleClick += (sender, args) =>
            {
                if (FindParent<Button>(args.OriginalSource as DependencyObject) != null)
                    return;
                var row = FindParent<ListBoxItem>(args.OriginalSource as DependencyObject);
                var entry = row == null ? null : row.DataContext as QueueRow;
                Track track;
                if (entry != null && _tracks.TryGetValue(entry.Key, out track))
                {
                    _manualQueue.RemoveAll(key => Same(key, entry.Key));
                    if (_current == null)
                        _playbackScope = BrowserScope;
                    OpenTrack(track, true, 0, true, !entry.Manual || IsFollowing(track));
                    ShowPlaybackView(true);
                }
            };
            _queueList.AddHandler(Button.ClickEvent, new RoutedEventHandler((sender, args) =>
            {
                var button = args.OriginalSource as Button;
                var entry = button == null ? null : button.DataContext as QueueRow;
                if (entry != null && Equals(button.Tag, "remove"))
                {
                    _manualQueue.RemoveAll(key => Same(key, entry.Key));
                    UpdateQueue();
                    args.Handled = true;
                }
            }));
            _lyricsList.MouseDoubleClick += (sender, args) =>
            {
                var row = FindParent<ListBoxItem>(args.OriginalSource as DependencyObject);
                var lyric = row == null ? null : row.DataContext as LyricLine;
                if (lyric != null && _lyricContent != null && _lyricContent.Timed)
                    SeekTo(lyric.Seconds);
            };

            _volume.ValueChanged += (sender, args) =>
            {
                _preferences.Volume = args.NewValue;
                if (args.NewValue > 0)
                    _preferences.PreviousVolume = args.NewValue;
                if (_player != null)
                    _player.Volume = args.NewValue;
                UpdateVolumeButton();
                ScheduleSave();
            };
            _seek.AddHandler(Thumb.DragStartedEvent, new DragStartedEventHandler((sender, args) => { _dragging = true; }));
            _seek.AddHandler(Thumb.DragCompletedEvent, new DragCompletedEventHandler((sender, args) =>
            {
                _dragging = false;
                SeekTo(_seek.Value);
            }));
            _seek.ValueChanged += (sender, args) =>
            {
                if (_updatingSeek)
                    return;
                if (_dragging)
                    Find<TextBlock>("Elapsed").Text = DurationText.Format(args.NewValue);
                else
                    SeekTo(args.NewValue);
            };

            View.PreviewKeyDown += OnKeyDown;
        }

        private static T FindParent<T>(DependencyObject node) where T : DependencyObject
        {
            while (node != null)
            {
                var desired = node as T;
                if (desired != null) return desired;
                var content = node as FrameworkContentElement;
                node = content == null ? VisualTreeHelper.GetParent(node) : content.Parent;
            }
            return null;
        }

        private void OnKeyDown(object sender, KeyEventArgs args)
        {
            if (args.Key == Key.Escape && _speedPopup.IsOpen)
            {
                _speedPopup.IsOpen = false;
                args.Handled = true;
            }
            else if (args.Key == Key.F11 && _opened)
            {
                ShowPlaybackView(true);
                ToggleFullscreen();
                args.Handled = true;
            }
            else if (args.Key == Key.F && Keyboard.Modifiers == ModifierKeys.Control)
            {
                ShowPlaybackView(false);
                _search.Focus();
                _search.SelectAll();
                args.Handled = true;
            }
            else if (args.Key == Key.Escape && _side != SideView.Closed)
            {
                SetSide(SideView.Closed);
                args.Handled = true;
            }
            else if (args.Key == Key.Enter && (_search.IsKeyboardFocusWithin ||
                (_trackList.IsKeyboardFocusWithin && FindParent<Button>(Keyboard.FocusedElement as DependencyObject) == null)))
            {
                if (InArtistDirectory)
                {
                    var artist = _artistList.Items.Cast<ArtistGroup>().FirstOrDefault();
                    if (artist != null)
                        OpenArtist(artist.Name);
                    args.Handled = true;
                    return;
                }
                var track = _trackList.SelectedItem as Track;
                if (track == null && _trackList.Items.Count > 0)
                    track = (Track)_trackList.Items[0];
                if (track != null)
                    SelectTrack(track);
                args.Handled = true;
            }
            else if (args.Key == Key.Space && !(Keyboard.FocusedElement is TextBox) &&
                !(Keyboard.FocusedElement is Button) && !(Keyboard.FocusedElement is Slider))
            {
                TogglePlayback();
                args.Handled = true;
            }
        }

        private static bool Same(string left, string right)
        {
            return StringComparer.OrdinalIgnoreCase.Equals(left, right);
        }

        private void BeginWatching()
        {
            if (Same(_directory, _programDirectory))
            {
                try { Directory.CreateDirectory(Path.Combine(_directory, LocalLyrics.FolderName)); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
            try
            {
                _watcher = new FileSystemWatcher(_directory)
                {
                    IncludeSubdirectories = true,
                    NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.Size | NotifyFilters.LastWrite
                };
                _watcher.Created += OnDirectoryChange;
                _watcher.Changed += OnDirectoryChange;
                _watcher.Deleted += OnDirectoryChange;
                _watcher.Renamed += OnDirectoryRename;
                _watcher.Error += (sender, args) => ScheduleWatcherScan(sender);
                _watcher.EnableRaisingEvents = true;
            }
            catch (IOException) { ShowStatus("自动刷新暂不可用，可以手动重新扫描文件夹"); }
            catch (UnauthorizedAccessException) { ShowStatus("自动刷新暂不可用，可以手动重新扫描文件夹"); }
            catch (ArgumentException) { StopWatching(); ShowStatus("这个文件夹暂时无法监视"); }
        }

        private void StopWatching()
        {
            if (_watcher == null)
                return;
            FileSystemWatcher watcher = _watcher;
            _watcher = null;
            watcher.Dispose();
        }

        private static string NormalizeDirectory(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
                return null;
            try
            {
                string value = path.Trim().Trim('"');
                if (!Path.IsPathRooted(value))
                    return null;
                string full = Path.GetFullPath(value);
                return full.Length == Path.GetPathRoot(full).Length ? full : full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            }
            catch (ArgumentException) { return null; }
            catch (IOException) { return null; }
            catch (NotSupportedException) { return null; }
        }

        private static bool CanReadDirectory(string path)
        {
            if (!Directory.Exists(path))
                return false;
            try
            {
                using (var files = Directory.EnumerateFileSystemEntries(path).GetEnumerator())
                    files.MoveNext();
                return true;
            }
            catch (IOException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
        }

        private LibraryPreferences GetLibraryPreferences(string directory)
        {
            if (Same(directory, _programDirectory))
                return _preferences;
            LibraryPreferences library;
            if (!_preferences.Libraries.TryGetValue(directory, out library) || library == null)
            {
                library = new LibraryPreferences();
                _preferences.Libraries[directory] = library;
            }
            return library;
        }

        private void RestoreLastTrack()
        {
            Track last;
            if (_library.LastTrack != null && _tracks.TryGetValue(_library.LastTrack, out last))
                OpenTrack(last, false, _library.LastPosition, false, true);
        }

        private void UpdateFolderLabel()
        {
            Find<TextBlock>("FolderName").Text = new DirectoryInfo(_directory).Name;
            Find<Button>("FolderButton").ToolTip = "切换媒体文件夹\n" + _directory;
        }

        private void ShowFolderMenu()
        {
            var menu = NewMenu(Find<Button>("FolderButton"), PlacementMode.Top);
            var paths = new List<string> { _programDirectory };
            if (Directory.Exists(PhoneLibrary))
                paths.Add(PhoneLibrary);
            paths.AddRange(_preferences.Libraries.Keys.OrderBy(path => path, StringComparer.CurrentCultureIgnoreCase));
            foreach (string path in paths.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                string folder = path;
                var item = AddMenu(menu, new DirectoryInfo(folder).Name, () => SwitchDirectory(folder));
                item.ToolTip = folder;
                item.IsCheckable = true;
                item.IsChecked = Same(_directory, folder);
            }
            menu.Items.Add(new Separator());
            AddMenu(menu, "选择文件夹…", BrowseForLibrary);
            AddMenu(menu, "输入文件夹路径…", EnterLibraryPath);
            menu.IsOpen = true;
        }

        private void BrowseForLibrary()
        {
            using (var chooser = new System.Windows.Forms.FolderBrowserDialog
            {
                Description = "选择媒体文件夹",
                SelectedPath = _directory,
                ShowNewFolderButton = false
            })
            {
                if (chooser.ShowDialog(new DialogOwner(new WindowInteropHelper(View).Handle)) == System.Windows.Forms.DialogResult.OK)
                    SwitchDirectory(chooser.SelectedPath);
            }
        }

        private void EnterLibraryPath()
        {
            Window dialog = Editor("切换媒体文件夹");
            var form = new StackPanel { Margin = new Thickness(20) };
            var path = new TextBox { Text = _directory };
            AddField(form, "文件夹路径", path);
            if (ShowEditor(dialog, form, path))
                SwitchDirectory(path.Text);
        }

        private sealed class DialogOwner : System.Windows.Forms.IWin32Window
        {
            public IntPtr Handle { get; private set; }
            public DialogOwner(IntPtr handle) { Handle = handle; }
        }

        private void SwitchDirectory(string path)
        {
            string folder = NormalizeDirectory(path);
            if (folder == null || !CanReadDirectory(folder))
            {
                ShowStatus("无法读取该文件夹，请检查路径或驱动器连接");
                return;
            }
            if (Same(folder, _directory))
            {
                _preferences.SelectedLibrary = folder;
                ScheduleSave();
                ScanLibrary();
                return;
            }
            _saveTimer.Stop();
            Save();
            _scanTimer.Stop();
            StopWatching();
            _spectrumTimer.Stop();
            ClosePlayer();
            _spectrum.Reset();
            _vinyl.Reset();
            _current = null;
            _playing = _opened = _ended = false;
            _playbackError = null;
            _pendingPosition = 0;
            _anchor = null;
            _history.Clear();
            _manualQueue.Clear();
            _tracks.Clear();
            _failed.Clear();
            ResetShuffle(false);
            _ordered.Clear();

            _directory = folder;
            _preferences.SelectedLibrary = folder;
            _library = GetLibraryPreferences(folder);
            _favorites.Clear();
            _favorites.UnionWith(_library.Favorites);
            _view = LibraryView.All;
            _playbackScope = default(PlaybackScope);
            _selectedArtist = null;
            _initial = '\0';
            _search.Clear();
            ShowPlaybackView(false);
            Find<TextBlock>("Status").Visibility = Visibility.Collapsed;
            Find<TextBlock>("StageStatus").Visibility = Visibility.Collapsed;
            UpdatePlaybackPanel();
            SetPositionDisplay(0);
            UpdateTransport();
            UpdateFolderLabel();
            LoadLyrics();
            BeginWatching();
            ScanLibrary();
            RestoreLastTrack();
            ScheduleSave();
        }

        private static bool HasExtension(string name, string extension) { return Same(Path.GetExtension(name), extension); }
        private static bool IsMediaFile(string name) { return MediaExtensions.Contains(Path.GetExtension(name)); }
        private static bool IsTopLevel(string name) { return string.IsNullOrEmpty(Path.GetDirectoryName(name)); }
        private static bool Relevant(string name)
        {
            if (IsTopLevel(name))
                return IsMediaFile(name) || HasExtension(name, ".lrc") || Same(name, LocalLyrics.FolderName);
            return Same(Path.GetDirectoryName(name), LocalLyrics.FolderName) && HasExtension(name, ".lrc");
        }

        private void OnDirectoryChange(object sender, FileSystemEventArgs args)
        {
            if (Relevant(args.Name))
                ScheduleWatcherScan(sender);
        }

        private void ScheduleWatcherScan(object sender)
        {
            View.Dispatcher.BeginInvoke(new Action(() =>
            {
                if (ReferenceEquals(sender, _watcher))
                    ScheduleScan();
            }));
        }

        private void OnDirectoryRename(object sender, RenamedEventArgs args)
        {
            if (!Relevant(args.OldName) && !Relevant(args.Name))
                return;
            View.Dispatcher.BeginInvoke(new Action(() =>
            {
                if (_closing || !ReferenceEquals(sender, _watcher))
                    return;
                if (IsTopLevel(args.OldName) && IsTopLevel(args.Name) && IsMediaFile(args.OldName) && IsMediaFile(args.Name))
                {
                    TrackEdit edit;
                    if (_library.Edits.TryGetValue(args.OldName, out edit))
                    {
                        _library.Edits.Remove(args.OldName);
                        _library.Edits[args.Name] = edit;
                    }
                    if (_favorites.Remove(args.OldName))
                        _favorites.Add(args.Name);
                    for (int index = 0; index < _manualQueue.Count; index++)
                        if (Same(_manualQueue[index], args.OldName))
                            _manualQueue[index] = args.Name;
                    ScheduleSave();
                }
                ScheduleScan();
            }));
        }

        private void ScheduleScan()
        {
            if (_closing)
                return;
            _scanTimer.Stop();
            _scanTimer.Start();
        }

        private void ScanLibrary()
        {
            var found = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            bool pending = false;
            try
            {
                using (var metadata = new ShellMediaMetadata(_directory))
                {
                    foreach (string path in Directory.EnumerateFiles(_directory).Where(IsMediaFile))
                    {
                        var file = new FileInfo(path);
                        found.Add(file.Name);
                        try
                        {
                            Track existing;
                            _tracks.TryGetValue(file.Name, out existing);
                            if (existing != null && existing.Key == file.Name &&
                                existing.Size == file.Length && existing.Written == file.LastWriteTimeUtc)
                                continue;
                            if (file.Length == 0)
                                continue;
                            using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete)) { }
                            TrackEdit edit;
                            _library.Edits.TryGetValue(file.Name, out edit);
                            var track = new Track(file, metadata.Read(file.Name), edit) { IsFavorite = _favorites.Contains(file.Name) };
                            _tracks[file.Name] = track;
                            _failed.Remove(file.Name);
                        }
                        catch (IOException) { pending = true; }
                        catch (UnauthorizedAccessException) { }
                    }
                }
            }
            catch (IOException) { ShowStatus("暂时无法读取音乐文件夹"); return; }
            catch (UnauthorizedAccessException) { ShowStatus("没有读取音乐文件夹的权限"); return; }

            foreach (string key in _tracks.Keys.Where(key => !found.Contains(key)).ToList())
            {
                _tracks.Remove(key);
                _failed.Remove(key);
                _shuffleRank.Remove(key);
                _cyclePlayed.Remove(key);
            }
            _manualQueue.RemoveAll(key => !found.Contains(key));
            OrderTracks();
            UpdateLibraryView();
            if (_current != null)
            {
                Track replacement;
                if (_tracks.TryGetValue(_current.Key, out replacement) && replacement != _current)
                    OpenTrack(replacement, _playing, Position(), false, false);
                else
                    LoadLyrics();
            }
            if (pending)
                ScheduleScan();
            UpdateQueue();
        }

        private void OrderTracks()
        {
            _ordered = _tracks.Values.OrderBy(track => track.IsCollection ? 1 : 0)
                .ThenBy(track => track.CollectionIndex)
                .ThenBy(track => track.Title, StringComparer.CurrentCultureIgnoreCase)
                .ThenBy(track => track.Key, StringComparer.OrdinalIgnoreCase).ToList();
        }

        private PlaybackScope BrowserScope { get { return new PlaybackScope(_view, _selectedArtist, _initial); } }
        private bool InArtistDirectory { get { return _view == LibraryView.Artists && _selectedArtist == null; } }

        private void OpenArtist(string artist)
        {
            _selectedArtist = artist;
            _initial = '\0';
            _search.Clear();
            UpdateLibraryView();
            UpdateQueue();
        }

        private IEnumerable<Track> TracksIn(LibraryView view, string artist)
        {
            switch (view)
            {
                case LibraryView.Singles: return _ordered.Where(track => track.Category == Category.Single);
                case LibraryView.Collections: return _ordered.Where(track => track.IsCollection);
                case LibraryView.Favorites: return _ordered.Where(track => track.IsFavorite);
                case LibraryView.Artists:
                    return artist == null ? Enumerable.Empty<Track>() :
                        _ordered.Where(track => track.ArtistNames.Contains(artist, StringComparer.OrdinalIgnoreCase));
                default: return _ordered;
            }
        }

        private IEnumerable<Track> TracksIn(PlaybackScope scope)
        {
            var tracks = TracksIn(scope.View, scope.Artist);
            return scope.Letter == '\0' ? tracks : tracks.Where(track => track.Initial == scope.Letter);
        }

        private IEnumerable<ArtistGroup> ArtistDirectory()
        {
            return _ordered.SelectMany(track => track.ArtistNames)
                .GroupBy(name => name, StringComparer.OrdinalIgnoreCase)
                .Select(group => new ArtistGroup(group.Key, group.Count()))
                .OrderBy(group => group.Initial == '#' ? '[' : group.Initial)
                .ThenBy(group => group.Name, StringComparer.CurrentCultureIgnoreCase);
        }

        private string[] SearchTerms()
        {
            return _search.Text.Split((char[])null, StringSplitOptions.RemoveEmptyEntries);
        }

        private List<Track> VisibleTracks()
        {
            string[] terms = SearchTerms();
            return TracksIn(BrowserScope).Where(track => terms.All(track.Matches)).ToList();
        }

        private void CreateAlphabet()
        {
            var panel = Find<WrapPanel>("AlphabetPanel");
            foreach (char letter in "\0ABCDEFGHIJKLMNOPQRSTUVWXYZ#")
            {
                char choice = letter;
                var button = new Button
                {
                    Style = (Style)View.FindResource("FlatButton"),
                    Content = choice == '\0' ? "全部" : choice.ToString(),
                    Width = choice == '\0' ? 44 : 24, Height = 29, FontSize = 12,
                    Padding = new Thickness(0), Margin = new Thickness(1, 1, 1, 1),
                    ToolTip = choice == '\0' ? "显示全部首字母" : choice == '#' ? "数字和其他首字符" : "首字母 " + choice
                };
                AutomationProperties.SetName(button, button.ToolTip.ToString());
                button.Click += delegate { _initial = choice; UpdateLibraryView(); UpdateQueue(); };
                _alphabetButtons.Add(choice, button);
                panel.Children.Add(button);
            }
        }

        private void UpdateAlphabet(IEnumerable<char> initials)
        {
            var available = new HashSet<char>(initials);
            foreach (var entry in _alphabetButtons)
            {
                entry.Value.Visibility = entry.Key == '\0' || entry.Key == _initial || available.Contains(entry.Key)
                    ? Visibility.Visible : Visibility.Collapsed;
                SetNavSelected(entry.Value, entry.Key == _initial);
            }
        }

        private void UpdateLibraryView()
        {
            var titles = new[] { "全部音乐", "单曲", "歌手合集", "收藏", "歌手" };
            UpdateNavSelection();
            bool artists = InArtistDirectory;
            bool searching = _search.Text.Length > 0;
            List<ArtistGroup> directory = artists ? ArtistDirectory().ToList() : new List<ArtistGroup>();
            string[] terms = SearchTerms();
            List<ArtistGroup> visibleArtists = directory.Where(group =>
                (_initial == '\0' || group.Initial == _initial) && terms.All(group.Matches)).ToList();
            List<Track> visible = artists ? new List<Track>() : VisibleTracks();
            for (int index = 0; index < visible.Count; index++)
                visible[index].Number = index + 1;
            var selectedTrack = _trackList.SelectedItem as Track;
            _trackList.ItemsSource = visible;
            if (selectedTrack != null)
                _trackList.SelectedItem = visible.FirstOrDefault(track => Same(track.Key, selectedTrack.Key));

            _artistList.ItemsSource = visibleArtists;
            _artistList.Visibility = artists ? Visibility.Visible : Visibility.Collapsed;
            _trackList.Visibility = artists ? Visibility.Collapsed : Visibility.Visible;
            Find<Border>("ArtistHeader").Visibility = _artistList.Visibility;
            Find<Border>("TrackHeader").Visibility = _trackList.Visibility;
            Find<Button>("BackToArtists").Visibility = _selectedArtist != null ? Visibility.Visible : Visibility.Collapsed;
            Find<TextBlock>("PageHeading").Text = _selectedArtist ?? titles[(int)_view];
            Find<TextBlock>("PageCount").Text = artists ? visibleArtists.Count + " 位歌手" :
                visible.Count + (searching || _initial != '\0' ? " 个筛选结果" : " 个播放条目");
            Find<TextBlock>("LibraryTotal").Text = _ordered.Count(track => track.Category == Category.Single) + " 首单曲  ·  " +
                _ordered.Count(track => track.IsCollection) + " 个合集";
            Find<TextBlock>("SearchHint").Visibility = searching ? Visibility.Collapsed : Visibility.Visible;
            Find<TextBlock>("SearchHint").Text = artists ? "歌手名或拼音首字母" : "歌名、歌手或拼音首字母";
            Find<Button>("ClearSearch").Visibility = searching ? Visibility.Visible : Visibility.Collapsed;
            Find<Button>("PlayAll").Visibility = artists ? Visibility.Collapsed : Visibility.Visible;
            Find<Button>("PlayAll").IsEnabled = visible.Count > 0;
            bool empty = artists ? visibleArtists.Count == 0 : visible.Count == 0;
            Find<StackPanel>("EmptyState").Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
            Find<TextBlock>("EmptyText").Text = artists
                ? (searching || _initial != '\0' ? "没有找到匹配的歌手" : "在单曲列表填写歌手后，即可在这里选歌")
                : searching || _initial != '\0' ? "没有找到匹配的歌曲" :
                _view == LibraryView.Favorites ? "收藏的歌曲会显示在这里" :
                _view == LibraryView.All ? "把本地音频或视频放进这个文件夹" : "这个分类里暂时没有歌曲";
            UpdateAlphabet(artists ? directory.Select(group => group.Initial) :
                TracksIn(_view, _selectedArtist).Select(track => track.Initial));
            UpdateTransport();
        }

        private void UpdateNavSelection()
        {
            for (int index = 0; index < LibraryNavButtons.Length; index++)
                SetNavSelected(Find<Button>(LibraryNavButtons[index]), !_showPlayback && index == (int)_view);
            SetNavSelected(Find<Button>("NowPlayingNav"), _showPlayback);
        }

        private static void SetNavSelected(Button nav, bool selected)
        {
            if (selected)
                nav.SetResourceReference(Control.BackgroundProperty, "AccentTint");
            else
                nav.ClearValue(Control.BackgroundProperty);
            nav.SetResourceReference(Control.ForegroundProperty, selected ? "AccentText" : "Muted");
        }

        private void OnRowButton(object sender, RoutedEventArgs args)
        {
            var button = args.OriginalSource as Button;
            var track = button == null ? null : button.DataContext as Track;
            if (track == null)
                return;
            if (Equals(button.Tag, "favorite"))
                ToggleFavorite(track);
            if (Equals(button.Tag, "menu"))
                ShowTrackMenu(track, button, PlacementMode.Bottom);
            if (Equals(button.Tag, "artist") && !track.IsCollection)
                EditArtist(track);
            args.Handled = true;
        }

        private ContextMenu NewMenu(FrameworkElement target, PlacementMode placement)
        {
            var menu = new ContextMenu
            {
                PlacementTarget = target, Placement = placement, Style = (Style)View.FindResource("PlayerMenu"),
                FontFamily = View.FontFamily
            };
            menu.Resources.MergedDictionaries.Add(_theme);
            return menu;
        }

        private MenuItem AddMenu(ContextMenu menu, string title, Action action)
        {
            var item = new MenuItem { Header = title, Style = (Style)View.FindResource("PlayerMenuItem") };
            item.Click += delegate { action(); };
            menu.Items.Add(item);
            return item;
        }

        private void ShowTrackMenu(Track track, FrameworkElement target, PlacementMode placement)
        {
            var menu = NewMenu(target, placement);
            AddMenu(menu, "播放", () => SelectTrack(track));
            AddMenu(menu, "下一首播放", () =>
            {
                _manualQueue.RemoveAll(key => Same(key, track.Key));
                _manualQueue.Insert(0, track.Key);
                _failed.Remove(track.Key);
                UpdateQueue();
                ShowStatus("已设为下一首  ·  " + track.Title);
            });
            AddMenu(menu, track.IsFavorite ? "取消收藏" : "收藏", () => ToggleFavorite(track));
            if (!track.IsCollection)
                AddMenu(menu, "编辑歌手", () => EditArtist(track));
            AddMenu(menu, "编辑显示信息", () => EditTrack(track));
            menu.IsOpen = true;
        }

        private void ToggleFavorite(Track track)
        {
            if (!_favorites.Add(track.Key))
                _favorites.Remove(track.Key);
            track.IsFavorite = _favorites.Contains(track.Key);
            if (_view == LibraryView.Favorites)
                UpdateLibraryView();
            UpdateTransport();
            UpdateQueue();
            ScheduleSave();
        }

        private void EditTrack(Track track)
        {
            Window dialog = Editor("编辑显示信息");
            var form = new StackPanel { Margin = new Thickness(20) };
            var title = new TextBox { Text = track.Title };
            var detail = new TextBox { Text = track.Detail };
            AddField(form, "名称", title);
            var artist = new TextBox { Text = track.Artist };
            if (!track.IsCollection)
                AddField(form, "歌手（多位用顿号分隔）", artist);
            AddField(form, "版本备注", detail);
            if (!ShowEditor(dialog, form, title))
                return;
            SaveTrackEdit(track, new TrackEdit { Title = title.Text, Detail = detail.Text, Artist = track.IsCollection ? null : artist.Text });
        }

        private void EditArtist(Track track)
        {
            Window dialog = Editor("编辑歌手");
            var form = new StackPanel { Margin = new Thickness(20) };
            var caption = new TextBlock { Text = track.Title, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 0, 0, 12) };
            caption.SetResourceReference(TextBlock.ForegroundProperty, "Text");
            form.Children.Add(caption);
            var artist = new TextBox { Text = string.Join("、", track.ArtistNames) };
            AddField(form, "歌手（多位用顿号分隔）", artist);
            if (!ShowEditor(dialog, form, artist, true))
                return;
            TrackEdit existing;
            _library.Edits.TryGetValue(track.Key, out existing);
            SaveTrackEdit(track, new TrackEdit
            {
                Title = existing == null ? null : existing.Title,
                Detail = existing == null ? null : existing.Detail,
                Artist = artist.Text.Trim()
            });
        }

        private void SaveTrackEdit(Track track, TrackEdit edit)
        {
            _library.Edits[track.Key] = edit;
            track.ApplyEdit(edit);
            OrderTracks();
            UpdateLibraryView();
            UpdateTransport();
            if (track == _current)
                UpdatePlaybackPanel();
            UpdateQueue();
            ScheduleSave();
        }

        private void RenamePlayer()
        {
            Window dialog = Editor("重命名播放器");
            var form = new StackPanel { Margin = new Thickness(20) };
            var name = new TextBox { Text = View.Title, MaxLength = 40 };
            AddField(form, "播放器名称", name);
            if (!ShowEditor(dialog, form, name))
                return;
            _preferences.DisplayName = name.Text.Trim();
            UpdatePlayerName();
            ScheduleSave();
        }

        private void UpdatePlayerName()
        {
            View.Title = string.IsNullOrWhiteSpace(_preferences.DisplayName) ? "本地音乐" : _preferences.DisplayName.Trim();
            Find<TextBlock>("PlayerName").Text = View.Title;
        }

        private Window Editor(string title)
        {
            var editor = new Window
            {
                Title = title, Owner = View, Width = 380, SizeToContent = SizeToContent.Height, ResizeMode = ResizeMode.NoResize,
                WindowStartupLocation = WindowStartupLocation.CenterOwner, FontFamily = View.FontFamily, FontSize = 13, ShowInTaskbar = false
            };
            editor.Resources.MergedDictionaries.Add(_theme);
            editor.SetResourceReference(Control.BackgroundProperty, "Panel");
            editor.SetResourceReference(Control.ForegroundProperty, "Text");
            return editor;
        }

        private bool ShowEditor(Window dialog, Panel form, TextBox field, bool allowEmpty = false)
        {
            var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 6, 0, 0) };
            var cancel = new Button { Content = "取消", IsCancel = true, Style = (Style)View.FindResource("FlatButton"), Width = 62 };
            var save = new Button { Content = "保存", IsDefault = true, Style = (Style)View.FindResource("PrimaryButton"), Width = 64, Margin = new Thickness(8, 0, 0, 0) };
            save.Click += delegate { if (allowEmpty || !string.IsNullOrWhiteSpace(field.Text)) dialog.DialogResult = true; else field.Focus(); };
            buttons.Children.Add(cancel);
            buttons.Children.Add(save);
            form.Children.Add(buttons);
            dialog.Content = form;
            dialog.Loaded += delegate { field.Focus(); field.SelectAll(); };
            return dialog.ShowDialog() == true;
        }

        private void AddField(Panel form, string label, Control field)
        {
            var caption = new TextBlock { Text = label, Margin = new Thickness(0, 0, 0, 5) };
            caption.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
            form.Children.Add(caption);
            field.Height = 32;
            field.Margin = new Thickness(0, 0, 0, 11);
            field.Padding = new Thickness(7, 3, 7, 3);
            if (field is TextBox)
            {
                field.SetResourceReference(Control.BackgroundProperty, "SearchSurface");
                field.SetResourceReference(Control.ForegroundProperty, "Text");
                field.SetResourceReference(Control.BorderBrushProperty, "Line");
                ((TextBox)field).SetResourceReference(TextBox.CaretBrushProperty, "Accent");
            }
            AutomationProperties.SetName(field, label);
            form.Children.Add(field);
        }

        private void ShowStatus(string message)
        {
            if (_closing)
                return;
            foreach (string name in new[] { "Status", "StageStatus" })
            {
                var status = Find<TextBlock>(name);
                status.Text = message;
                status.Visibility = Visibility.Visible;
            }
            _statusTimer.Stop();
            _statusTimer.Start();
        }

        private void ShowPlaybackModes()
        {
            var menu = NewMenu(Find<Button>("ModeButton"), PlacementMode.Top);
            foreach (PlaybackMode mode in Enum.GetValues(typeof(PlaybackMode)))
            {
                PlaybackMode choice = mode;
                var item = AddMenu(menu, ModeName(choice), () =>
                {
                    if (_mode != choice)
                    {
                        _mode = choice;
                        ResetShuffle(true);
                        UpdateModeButton();
                        UpdateQueue();
                        ScheduleSave();
                    }
                });
                item.IsCheckable = true;
                item.IsChecked = _mode == choice;
            }
            menu.IsOpen = true;
        }

        private static string ModeName(PlaybackMode mode)
        {
            switch (mode)
            {
                case PlaybackMode.Shuffle: return "随机播放";
                case PlaybackMode.RepeatAll: return "列表循环";
                case PlaybackMode.RepeatOne: return "单曲循环";
                default: return "顺序播放";
            }
        }

        private void UpdateModeButton()
        {
            var button = Find<Button>("ModeButton");
            var icons = new[] { "Sequence", "Shuffle", "Repeat", "RepeatOne" };
            SetIcon("ModeGlyph", icons[(int)_mode]);
            button.ToolTip = ModeName(_mode);
            button.SetResourceReference(Control.ForegroundProperty, _mode == PlaybackMode.Sequence ? "Muted" : "AccentText");
            AutomationProperties.SetName(button, "播放模式 · " + ModeName(_mode));
        }

        private void SelectTrack(Track track)
        {
            _failed.Remove(track.Key);
            _manualQueue.RemoveAll(key => Same(key, track.Key));
            OpenTrack(track, true, 0, true, true, BrowserScope);
            ShowPlaybackView(true);
        }

        private void PlayCurrentView()
        {
            List<Track> visible = VisibleTracks();
            if (visible.Count == 0)
                return;
            Track first = _mode == PlaybackMode.Shuffle ? visible[_random.Next(visible.Count)] : visible[0];
            ResetShuffle(false);
            SelectTrack(first);
        }

        private void ResetShuffle(bool keepCurrent)
        {
            _cyclePlayed.Clear();
            _shuffleRank.Clear();
            if (keepCurrent && _current != null)
                _cyclePlayed.Add(_current.Key);
        }

        private double ShuffleRank(Track track)
        {
            double rank;
            if (!_shuffleRank.TryGetValue(track.Key, out rank))
            {
                rank = _random.NextDouble();
                _shuffleRank[track.Key] = rank;
            }
            return rank;
        }

        private IEnumerable<Track> Following()
        {
            List<Track> pool = TracksIn(_current == null ? BrowserScope : _playbackScope).ToList();
            if (_mode == PlaybackMode.Shuffle)
                return pool.Where(track => !_failed.Contains(track.Key) && !_cyclePlayed.Contains(track.Key))
                    .OrderBy(ShuffleRank);
            int index = pool.FindIndex(track => Same(track.Key, _anchor));
            IEnumerable<Track> following = pool.Skip(index + 1);
            if (_mode == PlaybackMode.RepeatAll && index >= 0)
                following = following.Concat(pool.Take(index + 1));
            return following.Where(track => !_failed.Contains(track.Key));
        }

        private bool IsFollowing(Track track)
        {
            Track following = Following().FirstOrDefault();
            return following != null && Same(track.Key, following.Key);
        }

        private void PlayNext(bool automatic)
        {
            if (_current == null)
                _playbackScope = BrowserScope;
            while (_manualQueue.Count > 0)
            {
                string key = _manualQueue[0];
                _manualQueue.RemoveAt(0);
                Track queued;
                if (_tracks.TryGetValue(key, out queued) && !_failed.Contains(key))
                {
                    OpenTrack(queued, true, 0, true, IsFollowing(queued));
                    return;
                }
            }
            if (automatic && _mode == PlaybackMode.RepeatOne && _current != null && !_failed.Contains(_current.Key) && _opened)
            {
                OpenTrack(_current, true, 0, false, false);
                return;
            }
            Track next = Following().FirstOrDefault();
            if (next == null && _mode == PlaybackMode.Shuffle)
            {
                ResetShuffle(false);
                List<Track> nextRound = Following().ToList();
                next = nextRound.FirstOrDefault(track => _current == null || !Same(track.Key, _current.Key)) ?? nextRound.FirstOrDefault();
            }
            if (next == null)
            {
                UpdateQueue();
                if (!automatic && _current != null)
                    ShowStatus("已到播放列表末尾");
                return;
            }
            OpenTrack(next, true, 0, true, true);
        }

        private void PreviousTrack()
        {
            while (_history.Count > 0)
            {
                HistoryEntry entry = _history.Pop();
                Track previous;
                if (_tracks.TryGetValue(entry.Key, out previous) && !_failed.Contains(entry.Key))
                {
                    _anchor = entry.Anchor;
                    OpenTrack(previous, true, 0, false, false, entry.Scope);
                    return;
                }
            }
            if (_current != null)
                SeekTo(0);
        }

        private void OpenTrack(Track track, bool play, double position, bool history, bool updateAnchor, PlaybackScope? scope = null)
        {
            if (_closing)
                return;
            if (_current != null)
            {
                if (history && !Same(_current.Key, track.Key))
                    _history.Push(new HistoryEntry { Key = _current.Key, Anchor = _anchor, Scope = _playbackScope });
                _current.IsCurrent = false;
            }
            if (scope.HasValue)
            {
                PlaybackScope next = scope.Value;
                if (_playbackScope.View != next.View || _playbackScope.Letter != next.Letter || !Same(_playbackScope.Artist, next.Artist))
                    ResetShuffle(false);
                _playbackScope = next;
            }
            ClosePlayer();
            _spectrum.Reset();
            _vinyl.Reset();
            _current = track;
            track.IsCurrent = true;
            _cyclePlayed.Add(track.Key);
            if (updateAnchor)
                _anchor = track.Key;
            _pendingPosition = double.IsNaN(position) || double.IsInfinity(position) ? 0 : Math.Max(0, position);
            _opened = false;
            _ended = false;
            _playbackError = null;
            _playing = play;
            _openingSince = DateTime.UtcNow;

            var player = new MediaPlayer { Volume = _volume.Value, SpeedRatio = _preferences.PlaybackSpeed };
            _player = player;
            player.MediaOpened += delegate
            {
                if (player != _player)
                    return;
                if (!player.HasAudio && !player.HasVideo)
                {
                    PlaybackFailed("没有可播放的音轨或视频画面");
                    return;
                }
                _opened = true;
                player.SpeedRatio = _preferences.PlaybackSpeed;
                if (player.HasVideo)
                {
                    player.ScrubbingEnabled = true;
                    int width = player.NaturalVideoWidth;
                    int height = player.NaturalVideoHeight;
                    var frame = width > 0 && height > 0 ? new Rect(0, 0, width, height) : new Rect(0, 0, 16, 9);
                    _videoImage.Source = new DrawingImage(new VideoDrawing { Player = player, Rect = frame });
                }
                if (player.NaturalDuration.HasTimeSpan)
                    track.Seconds = player.NaturalDuration.TimeSpan.TotalSeconds;
                _pendingPosition = ClampPosition(_pendingPosition);
                if (track.Seconds > 0 && _pendingPosition >= track.Seconds - .25)
                    _pendingPosition = 0;
                if (_pendingPosition > 0)
                    player.Position = TimeSpan.FromSeconds(_pendingPosition);
                SetPositionDisplay(_pendingPosition);
                UpdateTransport();
                UpdatePlaybackPanel();
                if (_playing)
                    player.Play();
                else
                    player.Pause();
            };
            player.MediaFailed += delegate { if (player == _player) PlaybackFailed("无法播放"); };
            player.MediaEnded += delegate
            {
                if (player != _player)
                    return;
                _ended = true;
                _playing = false;
                UpdateTransport();
                SetPositionDisplay(track.Seconds);
                Save();
                PlayNext(true);
            };

            UpdateTransport();
            SetPositionDisplay(_pendingPosition);
            UpdatePlaybackPanel();
            LoadLyrics();
            UpdateQueue();
            try
            {
                player.Open(new Uri(track.Path));
                if (play)
                    player.Play();
                ScheduleSave();
            }
            catch (IOException) { PlaybackFailed("无法读取文件"); }
            catch (UnauthorizedAccessException) { PlaybackFailed("无法读取文件"); }
        }

        private void ClosePlayer()
        {
            _videoImage.Source = null;
            if (_player == null)
                return;
            MediaPlayer player = _player;
            _player = null;
            player.Close();
        }

        private void PlaybackFailed(string reason)
        {
            bool advance = _playing;
            _failed.Add(_current.Key);
            _opened = false;
            _playing = false;
            _playbackError = reason;
            ClosePlayer();
            if (!_showPlayback || advance)
                ShowStatus(reason + "  ·  " + _current.Title);
            UpdateTransport();
            UpdatePlaybackPanel();
            UpdateQueue();
            if (advance)
                PlayNext(true);
        }

        private void TogglePlayback()
        {
            if (_current == null)
            {
                if (_manualQueue.Count > 0)
                {
                    PlayNext(false);
                    if (_current != null)
                        ShowPlaybackView(true);
                }
                else
                    PlayCurrentView();
                return;
            }
            if (_player == null)
            {
                _failed.Remove(_current.Key);
                OpenTrack(_current, true, 0, false, false);
                ShowPlaybackView(true);
                return;
            }
            _playing = !_playing;
            if (_playing)
            {
                if (_ended)
                    SeekTo(0);
                _player.Play();
                ShowPlaybackView(true);
            }
            else
            {
                _player.Pause();
                ScheduleSave();
            }
            UpdateTransport();
        }

        private double Position()
        {
            if (_ended && _current != null)
                return _current.Seconds;
            return _player != null && _opened ? _player.Position.TotalSeconds : _pendingPosition;
        }

        private double ClampPosition(double seconds)
        {
            return _current != null && _current.Seconds > 0 ? Math.Max(0, Math.Min(_current.Seconds, seconds)) : Math.Max(0, seconds);
        }

        private void SeekTo(double seconds)
        {
            if (_player == null || _current == null)
                return;
            _ended = false;
            _pendingPosition = ClampPosition(seconds);
            if (_opened)
                _player.Position = TimeSpan.FromSeconds(_pendingPosition);
            SetPositionDisplay(_pendingPosition);
            ScheduleSave();
        }

        private void JumpBy(double seconds)
        {
            if (_opened && _current.Seconds > 0)
                SeekTo(Position() + seconds);
        }

        private void SetPositionDisplay(double position)
        {
            double seconds = _current == null ? 0 : _current.Seconds;
            _updatingSeek = true;
            _seek.Maximum = Math.Max(1, seconds);
            _seek.Value = Math.Max(0, Math.Min(_seek.Maximum, position));
            _seek.IsEnabled = _opened && seconds > 0;
            _updatingSeek = false;
            Find<TextBlock>("Elapsed").Text = DurationText.Format(position);
            Find<TextBlock>("Duration").Text = DurationText.Format(seconds);
            HighlightLyrics(position);
        }

        private void OnPlaybackTick()
        {
            if (_player == null)
                return;
            if (!_opened && DateTime.UtcNow - _openingSince > TimeSpan.FromSeconds(12))
            {
                PlaybackFailed("读取音频超时");
                return;
            }
            if (!_dragging)
                SetPositionDisplay(Position());
            if (_playing && _opened && DateTime.UtcNow - _lastSaved > TimeSpan.FromSeconds(8))
                Save();
        }

        private void UpdateTransport()
        {
            bool collection = _current != null && _current.IsCollection;
            bool video = _videoImage.Source != null;
            Find<Border>("CurrentTile").SetResourceReference(Border.BackgroundProperty, collection ? "CollectionTile" : "SingleTile");
            Find<ContentControl>("CurrentGlyph").SetResourceReference(Control.ForegroundProperty, collection ? "CollectionGlyph" : "SingleGlyph");
            SetIcon("CurrentGlyph", video ? "NowPlayingIcon" : collection ? "Album" : "Music");
            Find<TextBlock>("CurrentTitle").Text = _current == null ? "尚未播放" : _current.Title;
            Find<TextBlock>("CurrentDetail").Text = _current == null ? "从媒体库选择音频或视频" :
                video && string.IsNullOrEmpty(_current.Artist) && string.IsNullOrEmpty(_current.Detail) ? "视频" : _current.PlaybackDetail;
            SetIcon("MainGlyph", _playing ? "PauseIcon" : "PlayIcon");
            var play = Find<Button>("MainPlay");
            play.IsEnabled = _ordered.Count > 0 || _current != null;
            play.ToolTip = _playing ? "暂停" : "播放";
            AutomationProperties.SetName(play, play.ToolTip.ToString());
            Find<Button>("NextButton").IsEnabled = _ordered.Count > 0;
            Find<Button>("PreviousButton").IsEnabled = _current != null;
            var favorite = Find<Button>("FavoriteCurrent");
            favorite.IsEnabled = _current != null;
            favorite.SetResourceReference(Control.ForegroundProperty, _current != null && _current.IsFavorite ? "AccentText" : "Muted");
        }

        private static double BoundVolume(double value, double fallback)
        {
            return double.IsNaN(value) || double.IsInfinity(value) ? fallback : Math.Min(1, Math.Max(0, value));
        }

        private void ToggleMute()
        {
            _volume.Value = _volume.Value > 0 ? 0 : _preferences.PreviousVolume > 0 ? _preferences.PreviousVolume : .7;
        }

        private void UpdateVolumeButton()
        {
            SetIcon("VolumeGlyph", _volume.Value > 0 ? "Speaker" : "MutedSpeaker");
            Find<Button>("MuteButton").ToolTip = _volume.Value > 0 ? "静音" : "恢复音量";
        }

        private void SetPlaybackSpeed(double speed)
        {
            _preferences.PlaybackSpeed = speed;
            if (_player != null)
                _player.SpeedRatio = speed;
            UpdateSpeedButton();
            ScheduleSave();
        }

        private void UpdateSpeedButton()
        {
            double rate = _preferences.PlaybackSpeed;
            string label = rate.ToString("0.0#", System.Globalization.CultureInfo.InvariantCulture) + "×";
            var button = Find<Button>("SpeedButton");
            button.Content = label;
            button.ToolTip = "播放倍速 " + label;
            button.SetResourceReference(Control.ForegroundProperty, Math.Abs(rate - 1) < .001 ? "Muted" : "AccentText");
            Find<TextBlock>("SpeedValue").Text = label;
        }

        private void ChooseBackground()
        {
            double aspect = View.ActualHeight > 0 ? View.ActualWidth / View.ActualHeight : 1.5;
            var editor = new BackgroundEditor(View, _theme, aspect, _backgroundSource, _preferences.Background);
            if (editor.View.ShowDialog() != true)
                return;
            SaveBackground(editor.Result, editor.Picture);
        }

        private void SaveBackground(BackgroundPreferences next, BitmapSource picture)
        {
            BackgroundPreferences previous = _preferences.Background;
            string newCache = null;
            try
            {
                if (next != null)
                {
                    if (previous != null && picture == _backgroundSource)
                        next.CacheName = previous.CacheName;
                    else
                        next.CacheName = newCache = BackgroundPicture.Store(_settingsFile.DataDirectory, picture);
                }
            }
            catch (IOException) { ShowStatus("暂时无法保存背景图片"); return; }
            catch (UnauthorizedAccessException) { ShowStatus("没有保存背景图片的权限"); return; }
            catch (NotSupportedException) { ShowStatus("无法保存这张背景图片"); return; }
            _preferences.Background = next;
            if (!Save())
            {
                _preferences.Background = previous;
                BackgroundPicture.DeleteCache(_settingsFile.DataDirectory, newCache);
                return;
            }
            _backgroundSource = next == null ? null : picture;
            ApplyTheme();
            UpdateBackdrop();
            if (previous != null && (next == null || !Same(previous.CacheName, next.CacheName)))
                BackgroundPicture.DeleteCache(_settingsFile.DataDirectory, previous.CacheName);
        }

        private void UpdateBackdrop()
        {
            var image = Find<Image>("BackdropImage");
            if (_backgroundSource == null)
            {
                image.Source = null;
                image.Effect = null;
                image.Visibility = Visibility.Collapsed;
                return;
            }
            BackgroundPreferences settings = _preferences.Background;
            double blur = BackgroundPicture.Limit(settings.Blur, 0, BackgroundPicture.MaxBlur, 22);
            image.Source = BackgroundPicture.Crop(_backgroundSource, settings);
            image.Effect = blur <= 0 ? null : new BlurEffect { Radius = blur };
            image.Margin = new Thickness(-blur * .65);
            image.Visibility = Visibility.Visible;
        }

        private void SetSide(SideView side)
        {
            _side = side;
            Find<Border>("SidePane").Visibility = side == SideView.Closed ? Visibility.Collapsed : Visibility.Visible;
            _lyricsList.Visibility = side == SideView.Lyrics ? Visibility.Visible : Visibility.Collapsed;
            _queueList.Visibility = side == SideView.Queue ? Visibility.Visible : Visibility.Collapsed;
            Find<Button>("LyricsButton").SetResourceReference(Control.ForegroundProperty, side == SideView.Lyrics ? "AccentText" : "Muted");
            Find<Button>("QueueButton").SetResourceReference(Control.ForegroundProperty, side == SideView.Queue ? "AccentText" : "Muted");
            if (side == SideView.Lyrics)
            {
                Find<TextBlock>("PaneTitle").Text = "歌词";
                UpdateLyricsNote();
                if (_lyricIndex >= 0)
                    _lyricsList.ScrollIntoView(_lyrics[_lyricIndex]);
            }
            else if (side == SideView.Queue)
            {
                Find<TextBlock>("PaneTitle").Text = "播放队列";
                UpdateQueue();
            }
        }

        private void ShowPlaybackView(bool show)
        {
            if (_showPlayback == show)
                return;
            if (!show && _fullscreen != null)
                _fullscreen.Close();
            _showPlayback = show;
            Find<Grid>("LibraryViewPanel").Visibility = show ? Visibility.Collapsed : Visibility.Visible;
            Find<Grid>("NowPlayingPanel").Visibility = show ? Visibility.Visible : Visibility.Collapsed;
            if (!show)
                _spectrum.Reset();
            UpdateNavSelection();
            UpdatePlaybackPanel();
        }

        private void ToggleFullscreen()
        {
            _speedPopup.IsOpen = false;
            if (_fullscreen != null)
            {
                _fullscreen.Close();
                return;
            }
            if (!_showPlayback || !_opened)
                return;

            var icon = new ContentControl
            {
                Style = (Style)View.FindResource("Icon"),
                Content = Icon("ExitFullscreenIcon"),
                Width = 16, Height = 16, Margin = new Thickness(0, 0, 7, 0)
            };
            var label = new TextBlock { Text = "退出全屏", VerticalAlignment = VerticalAlignment.Center };
            var content = new StackPanel { Orientation = Orientation.Horizontal };
            content.Children.Add(icon);
            content.Children.Add(label);
            var exit = new Button
            {
                Style = (Style)View.FindResource("FullscreenOverlayButton"),
                Content = content,
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(0, 16, 18, 0),
                ToolTip = "退出全屏（Esc）"
            };
            AutomationProperties.SetName(exit, "退出全屏");

            var lyrics = Find<Button>("LyricsButton");
            var queue = Find<Button>("QueueButton");
            _fullscreen = new PlaybackFullscreen(View, _theme, Find<Grid>("StageSlot"), Find<Grid>("TransportSlot"),
                Find<Border>("VideoMatte"), exit, TogglePlayback, () => _speedPopup.IsOpen);
            lyrics.Visibility = queue.Visibility = Visibility.Collapsed;
            _fullscreen.View.Closed += delegate
            {
                _speedPopup.IsOpen = false;
                _fullscreen = null;
                lyrics.Visibility = queue.Visibility = Visibility.Visible;
                if (!_closing)
                    View.Activate();
            };
            try
            {
                _fullscreen.Show();
            }
            catch (System.ComponentModel.Win32Exception)
            {
                ShowStatus("暂时无法进入全屏");
            }
        }

        private void UpdatePlaybackPanel()
        {
            bool hasVideo = _opened && _videoImage.Source != null;
            bool audioOnly = _opened && !hasVideo;
            Find<Border>("VideoMatte").Visibility = hasVideo ? Visibility.Visible : Visibility.Collapsed;
            Find<Border>("VinylSurface").Visibility = audioOnly ? Visibility.Visible : Visibility.Collapsed;
            Find<TextBlock>("StageTitle").Text = _current == null ? "正在播放" : _current.Title;
            Find<TextBlock>("StageDetail").Text = _current == null ? "" :
                !string.IsNullOrEmpty(_current.Detail) || (!_current.IsCollection && !string.IsNullOrEmpty(_current.Artist)) ? _current.PlaybackDetail :
                !_opened ? "" : hasVideo ? "视频" : _current.IsCollection ? "歌手合集" : "音频";
            var message = Find<TextBlock>("StageMessage");
            message.Visibility = _opened ? Visibility.Collapsed : Visibility.Visible;
            message.Text = _current == null ? "从媒体库选择音频或视频" : _playbackError ?? "正在打开…";
            Find<Button>("FullscreenButton").IsEnabled = _opened;
            foreach (string name in JumpButtons)
                Find<Button>(name).IsEnabled = _opened && _current.Seconds > 0;

            if (_showPlayback && audioOnly)
            {
                OnSpectrumTick();
                _spectrumTimer.Start();
            }
            else
                _spectrumTimer.Stop();
        }

        private void OnSpectrumTick()
        {
            double position = _dragging ? _seek.Value : Position();
            float[] bands = _playing && !_dragging ? _spectrum.Get(_current.Path, position, _current.Seconds) : null;
            _vinyl.Update(bands, position);
        }

        private void UpdateQueue()
        {
            if (_side != SideView.Queue)
                return;
            Find<TextBlock>("PaneNote").Visibility = Visibility.Visible;
            var queue = new List<QueueRow>();
            foreach (string key in _manualQueue)
            {
                Track track;
                if (_tracks.TryGetValue(key, out track))
                    queue.Add(new QueueRow { Key = key, Title = track.Title, Kind = "手动添加", Manual = true });
            }
            if (_mode != PlaybackMode.RepeatOne || _current == null)
            {
                queue.AddRange(Following().Where(track => !_manualQueue.Contains(track.Key, StringComparer.OrdinalIgnoreCase))
                    .Select(track => new QueueRow { Key = track.Key, Title = track.Title, Kind = track.CategoryLabel }));
            }
            _queueList.ItemsSource = queue;
            Find<TextBlock>("PaneNote").Text = queue.Count > 0 ? "接下来播放  ·  " + ModeName(_mode) :
                _mode == PlaybackMode.RepeatOne && _current != null ? "当前歌曲会循环播放" :
                _mode == PlaybackMode.Shuffle && _current != null ? "本轮已播完，下一轮会重新打乱" : "暂无待播放歌曲";
        }

        private void LoadLyrics()
        {
            _lyricContent = null;
            if (_current != null)
            {
                try { _lyricContent = LocalLyrics.Read(_current.Path); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
            _lyrics = _lyricContent == null ? new List<LyricLine>() : _lyricContent.Lines;
            _lyricIndex = -1;
            _lyricsList.ItemsSource = _lyrics;
            HighlightLyrics(Position());
            if (_side == SideView.Lyrics)
                UpdateLyricsNote();
        }

        private void UpdateLyricsNote()
        {
            Find<TextBlock>("PaneNote").Visibility = Visibility.Visible;
            Find<TextBlock>("PaneNote").Text = _current == null ? "选一首歌开始播放" :
                _lyricContent != null ? _current.Title + "  ·  " + _lyricContent.Label :
                "暂无歌词。可将同名 .lrc 文件放进「歌词」文件夹。";
        }

        private void HighlightLyrics(double seconds)
        {
            if (_lyricContent == null || !_lyricContent.Timed)
                return;
            int lo = 0;
            int hi = _lyrics.Count;
            while (lo < hi)
            {
                int mid = lo + (hi - lo) / 2;
                if (_lyrics[mid].Seconds <= seconds)
                    lo = mid + 1;
                else
                    hi = mid;
            }
            int index = lo - 1;
            if (index == _lyricIndex)
                return;
            if (_lyricIndex >= 0)
                _lyrics[_lyricIndex].IsActive = false;
            _lyricIndex = index;
            if (index >= 0)
            {
                _lyrics[index].IsActive = true;
                if (_side == SideView.Lyrics)
                    _lyricsList.ScrollIntoView(_lyrics[index]);
            }
        }

        private void ScheduleSave()
        {
            if (_closing)
                return;
            _saveTimer.Stop();
            _saveTimer.Start();
        }

        private bool Save()
        {
            _lastSaved = DateTime.UtcNow;
            _preferences.Volume = _volume.Value;
            _preferences.Mode = _mode;
            _library.LastTrack = _current == null ? null : _current.Key;
            _library.LastPosition = _ended ? 0 : Position();
            _library.Favorites = _favorites.OrderBy(key => key, StringComparer.OrdinalIgnoreCase).ToList();
            try { _settingsFile.Save(_preferences); return true; }
            catch (IOException) { ShowStatus("暂时无法保存播放设置"); }
            catch (UnauthorizedAccessException) { ShowStatus("没有保存播放设置的权限"); }
            return false;
        }
    }
}
