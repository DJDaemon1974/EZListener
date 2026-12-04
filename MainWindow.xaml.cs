using System.Diagnostics;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using EZListener.Core;

namespace EZListener;

/// <summary>The compact player: clock, scrolling title, loudness figures, live peak meter, transport.</summary>
public partial class MainWindow : Window
{
    private const string MarqueeGap = "   ✦   ";
    private const double MeterFloorDb = -60;

    private readonly PlayerCore _core;
    private readonly App _app;
    private readonly DispatcherTimer _timer;
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private double _lastTick;

    private string _marqueeSource = "";
    private double _marqueeLoop;
    private double _marqueeX;
    private double _marqueeHold;

    private double _barL = -100, _barR = -100;
    private double _holdDb = -100;
    private double _holdAge;
    private double _loudnessAge;
    private bool _seeking;

    public MainWindow(PlayerCore core, App app)
    {
        _core = core;
        _app = app;
        InitializeComponent();

        Topmost = core.Settings.AlwaysOnTop;
        VolumeSlider.Value = core.Settings.Volume;
        PlaceWindow();

        _timer = new DispatcherTimer(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(33) };
        _timer.Tick += (_, _) => Tick();

        core.Changed += Refresh;
        core.Stations.CollectionChanged += (_, _) => BuildStations();
        IsVisibleChanged += (_, _) =>
        {
            if (IsVisible) { _lastTick = _clock.Elapsed.TotalSeconds; _timer.Start(); Refresh(); }
            else _timer.Stop();
        };
        StateChanged += (_, _) =>
        {
            if (WindowState != WindowState.Minimized) return;
            WindowState = WindowState.Normal;
            _app.HideToTray();
        };
        SizeChanged += (_, _) => { _marqueeSource = ""; Refresh(); };
        PreviewKeyDown += OnKey;

        LedStation.MouseLeftButtonDown += (_, e) => { e.Handled = true; _app.ShowFeed(); };
        LedChat.MouseLeftButtonDown += (_, e) => { e.Handled = true; _app.ShowChat(); };
        LedAdmin.MouseLeftButtonDown += (_, e) => { e.Handled = true; _app.ShowFeed(alerts: true); };

        BuildStations();
        Refresh();
    }

    private void PlaceWindow()
    {
        var area = SystemParameters.WorkArea;
        var left = _core.Settings.WindowLeft;
        var top = _core.Settings.WindowTop;
        var visible = left is not null && top is not null &&
                      left >= SystemParameters.VirtualScreenLeft - 20 &&
                      top >= SystemParameters.VirtualScreenTop - 20 &&
                      left + Width <= SystemParameters.VirtualScreenLeft + SystemParameters.VirtualScreenWidth + 20 &&
                      top + Height <= SystemParameters.VirtualScreenTop + SystemParameters.VirtualScreenHeight + 20;
        WindowStartupLocation = WindowStartupLocation.Manual;
        Left = visible ? left!.Value : area.Right - Width - 16;
        Top = visible ? top!.Value : area.Bottom - Height - 16;
    }

    // ------------------------------------------------------------- redraw

    private void BuildStations()
    {
        StationPanel.Children.Clear();
        foreach (var station in _core.Stations.OrderBy(s => s.StationID))
        {
            var id = station.StationID;
            var button = new System.Windows.Controls.Primitives.ToggleButton
            {
                Style = (Style)FindResource("Tgl"),
                Content = $"STN {id}",
                Tag = id,
                ToolTip = station.Name,
            };
            button.Click += (_, _) => _core.SelectStation(id, play: true);
            StationPanel.Children.Add(button);
        }
        MarkStations();
    }

    private void MarkStations()
    {
        foreach (var child in StationPanel.Children)
            if (child is System.Windows.Controls.Primitives.ToggleButton b && b.Tag is int id)
            {
                b.IsChecked = !_core.PodcastMode && id == _core.StationId;
                b.ToolTip = _core.Stations.FirstOrDefault(s => s.StationID == id)?.Name;
            }
    }

    private void Refresh()
    {
        if (!IsVisible) return;
        var track = _core.CurrentTrack;
        var audio = _core.Audio;
        var station = _core.CurrentStation;
        var stationName = _core.PodcastMode ? "Podcast" : station?.Name ?? "ericade.radio";

        TitleText.Text = stationName;

        var title = track?.DisplayTitle ?? "";
        if (title.Length == 0) title = stationName;
        else if (track is { TrackerType.Length: > 0 } &&
                 !track.TrackerType.Equals("Podcast episode", StringComparison.OrdinalIgnoreCase))
            title += $" ({track.TrackerType})";
        SetMarquee(title);
        MarqueeCanvas.ToolTip = title;

        UpdateSubText();

        var fd = track?.FileData;
        UpdateLoudness();

        var format = new List<string>();
        if (fd is not null && fd.FormatLine().Length > 0) format.Add(fd.FormatLine());
        if (track?.Bpm is > 0) format.Add($"{track.Bpm.Value:0} BPM");
        if (track is { IsListenerRequested: true }) format.Add("listener request");
        if (_core.User is not null) format.Add("@" + _core.User.DisplayName);
        FormatText.Text = string.Join(" · ", format);

        // One button: start / stop for the live stream, play / pause for a podcast episode.
        (PlayButton.Content, PlayButton.ToolTip) = audio.State switch
        {
            PlayState.Playing when _core.PodcastMode => ("⏸", "Pause (Space)"),
            PlayState.Playing or PlayState.Connecting => ("■", "Stop (Space)"),
            _ when _core.LiveWanted => ("■", "Stop reconnecting (Space)"),
            _ => ("▶", "Play (Space)"),
        };
        StateGlyph.Text = audio.State switch
        {
            PlayState.Playing => "▶",
            PlayState.Paused => "⏸",
            PlayState.Connecting => "…",
            PlayState.Error => "!",
            _ => "■",
        };
        StateGlyph.Foreground = (Brush)FindResource(
            audio.State == PlayState.Error ? "ErrorBrush" : audio.State == PlayState.Playing ? "LcdBrush" : "LcdDimBrush");

        SetLed(LedStationDot, LedStation, _core.StationSocket);
        SetLed(LedChatDot, LedChat, _core.Chat, _core.User is null ? "sign in to connect" : null);
        SetLed(LedAdminDot, LedAdmin, _core.Admin, _core.User is null ? "administrators only - sign in to connect" : null);

        ChatButton.Content = _core.UnreadChat > 0 ? $"CHAT {_core.UnreadChat}" : "CHAT";
        ChatButton.Foreground = (Brush)FindResource(_core.UnreadChat > 0 ? "AccentBrush" : "TextBrush");
        FeedButton.Content = _core.UnreadAlerts > 0 ? $"FEED {_core.UnreadAlerts}" : "FEED";
        FeedButton.Foreground = (Brush)FindResource(_core.UnreadAlerts > 0 ? "WarnBrush" : "TextBrush");

        MarkStations();
    }

    private void UpdateSubText()
    {
        var audio = _core.Audio;
        var failed = audio.State == PlayState.Error;
        var text = audio.State switch
        {
            PlayState.Error => "Playback failed: " + audio.ErrorText,
            PlayState.Connecting => _core.PodcastMode ? "Opening the episode…" : "Connecting to the stream…",
            _ => SubLine(_core.CurrentTrack, _core.CurrentStation),
        };
        if (SubText.Text == text) return;
        SubText.Foreground = (Brush)FindResource(failed ? "ErrorBrush" : "LcdDimBrush");
        SubText.Text = text;
        SubText.ToolTip = text;
    }

    private string SubLine(Track? track, Station? station)
    {
        if (_core.PodcastMode)
        {
            // What is on in the episode right now, from its PlayList and the playback position.
            if (_core.PodcastSegment is { Length: > 0 } segment) return "♪ " + segment;
            var parts = new[] { track?.Album ?? "", track?.CreationDateHR ?? "" }.Where(p => p.Length > 0);
            return string.Join(" · ", parts);
        }
        if (track is { IsLive: true }) return "LIVE" + (track.About.Length > 0 ? " · " + track.About : "");
        if (_core.PlaylistNow.Length > 0) return "♪ " + _core.PlaylistNow;
        if (_core.NextUp is { } next && next.DisplayTitle.Length > 0) return "Next: " + next.DisplayTitle;
        if (_core.RequestQueue.Length > 0) return _core.RequestQueue;
        if (track is null) return _core.StationSocket.State == SocketState.Ready ? "Waiting for the station…" : _core.StationSocket.Status;
        return station?.Description is { Length: > 0 } d ? d : "ericade.radio";
    }

    private static void SetLed(System.Windows.Shapes.Ellipse dot, FrameworkElement host, ReconnectingSocket socket, string? idle = null)
    {
        dot.Fill = socket.State switch
        {
            SocketState.Ready => new SolidColorBrush(Color.FromRgb(0x46, 0xF5, 0x8A)),
            SocketState.Connected or SocketState.Connecting or SocketState.Waiting => new SolidColorBrush(Color.FromRgb(0xFF, 0xB0, 0x20)),
            SocketState.Failed => new SolidColorBrush(Color.FromRgb(0xFF, 0x5A, 0x5A)),
            _ => new SolidColorBrush(Color.FromRgb(0x55, 0x55, 0x55)),
        };
        var status = socket.State == SocketState.Stopped && idle is not null ? idle : socket.Status;
        host.ToolTip = $"{socket.Name} WebSocket: {status}";
    }

    // ------------------------------------------------------------ marquee

    private double TextWidth(string text)
    {
        var formatted = new FormattedText(text, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
            new Typeface(MarqueeText.FontFamily, MarqueeText.FontStyle, MarqueeText.FontWeight, MarqueeText.FontStretch),
            MarqueeText.FontSize, Brushes.White, VisualTreeHelper.GetDpi(this).PixelsPerDip);
        return formatted.WidthIncludingTrailingWhitespace;
    }

    private void SetMarquee(string text)
    {
        if (text == _marqueeSource) return;
        _marqueeSource = text;
        var available = MarqueeCanvas.ActualWidth > 0 ? MarqueeCanvas.ActualWidth : 320;
        _marqueeX = 0;
        _marqueeHold = 2.0;
        if (TextWidth(text) <= available)
        {
            MarqueeText.Text = text;
            _marqueeLoop = 0;
        }
        else
        {
            MarqueeText.Text = text + MarqueeGap + text;
            _marqueeLoop = TextWidth(text + MarqueeGap);
        }
        Canvas.SetLeft(MarqueeText, 0);
    }

    // --------------------------------------------------------------- tick

    private void Tick()
    {
        var now = _clock.Elapsed.TotalSeconds;
        var dt = Math.Clamp(now - _lastTick, 0, 0.5);
        _lastTick = now;

        UpdateClock();
        UpdateMeter(dt);
        _loudnessAge += dt;
        if (_loudnessAge >= 0.5)
        {
            UpdateLoudness();
            // The podcast segment follows the playback position, not an event.
            if (_core.PodcastMode && IsVisible) UpdateSubText();
        }

        if (_marqueeLoop > 0)
        {
            if (_marqueeHold > 0) _marqueeHold -= dt;
            else
            {
                _marqueeX -= 38 * dt;
                if (_marqueeX <= -_marqueeLoop)
                {
                    _marqueeX = 0;
                    _marqueeHold = 2.0;
                }
                Canvas.SetLeft(MarqueeText, Math.Round(_marqueeX));
            }
        }
    }

    private void UpdateClock()
    {
        var track = _core.CurrentTrack;
        var audio = _core.Audio;
        TimeSpan position, total;

        if (_core.PodcastMode)
        {
            position = audio.Position;
            total = audio.Duration;
            if (total <= TimeSpan.Zero && track is { PlayLength: > 0 }) total = TimeSpan.FromSeconds(track.PlayLength);
            PositionSlider.IsHitTestVisible = total > TimeSpan.Zero && audio.State is PlayState.Playing or PlayState.Paused;
        }
        else
        {
            // The station is on air whether we listen or not: show where the track is.
            position = track?.AudibleFrom is { } from ? DateTimeOffset.Now - from : TimeSpan.Zero;
            total = track is { PlayLength: > 0 } ? TimeSpan.FromSeconds(track.PlayLength) : TimeSpan.Zero;
            if (position < TimeSpan.Zero) position = TimeSpan.Zero;
            if (total > TimeSpan.Zero && position > total) position = total;
            PositionSlider.IsHitTestVisible = false;
        }

        var text = Fmt.Time(position);
        if (TimeText.Text != text)
        {
            TimeText.Text = text;
            TimeText.FontSize = text.Length > 5 ? 19 : 25;
        }

        var totalText = total > TimeSpan.Zero ? "/ " + Fmt.Time(total) : _core.PodcastMode ? "PODCAST" : "LIVE";
        if (audio.State == PlayState.Stopped && !_core.PodcastMode) totalText += "  OFF";
        if (TotalText.Text != totalText) TotalText.Text = totalText;

        if (_seeking) return;
        var max = Math.Max(1, total.TotalSeconds);
        if (Math.Abs(PositionSlider.Maximum - max) > 0.01) PositionSlider.Maximum = max;
        PositionSlider.Value = total > TimeSpan.Zero ? Math.Min(position.TotalSeconds, max) : 0;
    }

    private static double ToDb(float linear) => linear <= 0.00001f ? -100 : 20 * Math.Log10(linear);

    private void UpdateMeter(double dt)
    {
        var playing = _core.Audio.State == PlayState.Playing;
        var (l, r) = _core.Audio.TakePeaks();
        var dbL = playing ? ToDb(l) : -100;
        var dbR = playing ? ToDb(r) : -100;
        if (playing && (l > 0 || r > 0)) _core.NoteAudioHealthy();

        // Instant attack, 26 dB/s release - the feel of a peak programme meter.
        _barL = dbL > _barL ? dbL : Math.Max(dbL, _barL - 26 * dt);
        _barR = dbR > _barR ? dbR : Math.Max(dbR, _barR - 26 * dt);
        SetBar(BarL, MaskL, _barL);
        SetBar(BarR, MaskR, _barR);

        var peak = Math.Max(dbL, dbR);
        _holdAge += dt;
        if (peak >= _holdDb || _holdAge > 2.0)
        {
            _holdDb = peak;
            _holdAge = 0;
        }

        var text = !playing || _holdDb <= -99 ? "--" : _holdDb.ToString("0.0", CultureInfo.InvariantCulture);
        if (PeakText.Text != text)
        {
            PeakText.Text = text;
            PeakText.Foreground = (Brush)FindResource(playing && _holdDb >= -0.05 ? "ErrorBrush" : "LcdBrush");
        }
    }

    /// <summary>LUFS, LRA, DR and TPP measured from the stream, over what has been heard of the track.</summary>
    private void UpdateLoudness()
    {
        _loudnessAge = 0;
        var live = _core.Audio.State is PlayState.Playing or PlayState.Paused ? _core.Audio.Loudness : null;
        SetText(LufsText, Fmt.Num(live?.Lufs));
        SetText(LraText, Fmt.Num(live?.Lra));
        SetText(DrText, Fmt.Num(live?.Dr, "0.#"));
        SetText(TpText, Fmt.Num(live?.TruePeak));
        TpText.Foreground = (Brush)FindResource(TruePeakBrush(live?.TruePeak));
    }

    /// <summary>
    /// Green below -1.0 dBTP, orange from -1.0 up to 0.0, red from +0.1: any positive true peak
    /// means inter-sample clipping. Judged on the value as shown (one decimal).
    /// </summary>
    private static string TruePeakBrush(double? dbtp)
    {
        if (dbtp is not { } v) return "LcdBrush";
        var shown = Math.Round(v, 1, MidpointRounding.AwayFromZero);
        return shown >= 0.1 ? "ErrorBrush" : shown < -1.0 ? "LcdBrush" : "WarnBrush";
    }

    private static void SetText(TextBlock block, string text)
    {
        if (block.Text != text) block.Text = text;
    }

    private static void SetBar(FrameworkElement bar, FrameworkElement mask, double db)
    {
        var width = bar.ActualWidth;
        if (width <= 0) return;
        var fraction = Math.Clamp((db - MeterFloorDb) / -MeterFloorDb, 0, 1);
        mask.Width = Math.Round(width * (1 - fraction));
    }

    // -------------------------------------------------------------- input

    private void Drag_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed) DragMove();
    }

    private void OnKey(object sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Space:
                _core.TogglePlay();
                e.Handled = true;
                break;
            case Key.Up:
                VolumeSlider.Value = Math.Min(100, VolumeSlider.Value + 5);
                e.Handled = true;
                break;
            case Key.Down:
                VolumeSlider.Value = Math.Max(0, VolumeSlider.Value - 5);
                e.Handled = true;
                break;
        }
    }

    private void Play_Click(object sender, RoutedEventArgs e) => _core.TogglePlay();

    private void Volume_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_core is null) return;
        _core.Settings.Volume = e.NewValue;
        // A squared curve follows the ear better than a linear one.
        var v = e.NewValue / 100.0;
        _core.Audio.Volume = (float)(v * v);
        VolumeSlider.ToolTip = $"Volume {e.NewValue:0}%";
    }

    private void Position_PreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (_core.PodcastMode) _seeking = true;
    }

    private void Position_PreviewMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (!_seeking) return;
        // Let the slider settle on the clicked point before reading it.
        Dispatcher.BeginInvoke(() =>
        {
            _core.Audio.Seek(TimeSpan.FromSeconds(PositionSlider.Value));
            _seeking = false;
        }, DispatcherPriority.Input);
    }

    /// <summary>Starts the loudness readings over from what is heard next.</summary>
    private void Cls_Click(object sender, RoutedEventArgs e)
    {
        _core.Audio.ResetLoudness();
        _holdDb = -100;
        _holdAge = 0;
        UpdateLoudness();
    }

    private void Info_Click(object sender, RoutedEventArgs e) => _app.ShowTrackInfo();
    private void Podcast_Click(object sender, RoutedEventArgs e) => _app.ShowPodcasts();
    private void Chat_Click(object sender, RoutedEventArgs e) => _app.ShowChat();
    private void Feed_Click(object sender, RoutedEventArgs e) => _app.ShowFeed();
    private void Minimize_Click(object sender, RoutedEventArgs e) => _app.HideToTray();
    private void Close_Click(object sender, RoutedEventArgs e) => _app.ExitApp();

    private void Menu_Click(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu { PlacementTarget = MenuButton, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };

        menu.Items.Add(Check("Always on top", _core.Settings.AlwaysOnTop, on =>
        {
            _core.Settings.AlwaysOnTop = on;
            Topmost = on;
        }));
        menu.Items.Add(Check("Show a popup when a new track starts", _core.Settings.PopupOnTrackChange,
            on => _core.Settings.PopupOnTrackChange = on));
        menu.Items.Add(Check("Notify about administrators' alerts", _core.Settings.NotifyAdminAlerts,
            on => _core.Settings.NotifyAdminAlerts = on));
        menu.Items.Add(new Separator());

        if (_core.User is null) menu.Items.Add(Item("Sign in…", () => _app.ShowLogin(this)));
        else menu.Items.Add(Item($"Sign out ({_core.User.DisplayName})", () => _ = _core.LogoutAsync()));

        menu.Items.Add(new Separator());
        menu.Items.Add(Item("Minimize to the notification area", _app.HideToTray));
        menu.Items.Add(Item("Exit", _app.ExitApp));
        menu.IsOpen = true;
    }

    private MenuItem Check(string header, bool value, Action<bool> set)
    {
        var item = new MenuItem { Header = header, IsCheckable = true, IsChecked = value };
        item.Click += (_, _) =>
        {
            set(item.IsChecked);
            _core.Settings.Save();
        };
        return item;
    }

    private static MenuItem Item(string header, Action action)
    {
        var item = new MenuItem { Header = header };
        item.Click += (_, _) => action();
        return item;
    }
}
