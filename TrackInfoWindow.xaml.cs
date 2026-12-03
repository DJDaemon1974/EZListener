using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using EZListener.Core;

namespace EZListener;

/// <summary>
/// The track data popup. As a toast it appears above the notification area when a new track
/// starts and fades away by itself; opened from the player it stays and follows what is on air.
/// </summary>
public partial class TrackInfoWindow : Window
{
    private static readonly TimeSpan ToastTime = TimeSpan.FromSeconds(9);

    private readonly PlayerCore _core;
    private readonly bool _toast;
    private readonly DispatcherTimer? _closeTimer;
    private Track? _shown;
    private bool _closing;
    private bool _moved;
    private int _imageRequest;

    public TrackInfoWindow(PlayerCore core, App app, Track? track, bool toast)
    {
        _core = core;
        _toast = toast;
        InitializeComponent();

        if (toast)
        {
            ShowActivated = false;
            Focusable = false;
            ButtonRow.Visibility = Visibility.Collapsed;
            Cursor = Cursors.Hand;
            MouseLeftButtonUp += (_, _) => { Close(); app.ShowTrackInfo(); };
            _closeTimer = new DispatcherTimer { Interval = ToastTime };
            _closeTimer.Tick += (_, _) => FadeOut();
            MouseEnter += (_, _) => _closeTimer.Stop();
            MouseLeave += (_, _) => _closeTimer.Start();
            _closeTimer.Start();
        }
        else
        {
            core.Changed += OnCoreChanged;
            Closed += (_, _) => core.Changed -= OnCoreChanged;
            KeyDown += (_, e) => { if (e.Key == Key.Escape) Close(); };
        }

        SizeChanged += (_, _) => Dock();
        Loaded += (_, _) => Dock();
        Render(track ?? core.CurrentTrack);
    }

    /// <summary>Bottom-right of the work area, just above the notification area.</summary>
    private void Dock()
    {
        if (_moved) return;
        var area = SystemParameters.WorkArea;
        Left = area.Right - ActualWidth - 12;
        Top = area.Bottom - ActualHeight - 12;
    }

    private void OnCoreChanged()
    {
        if (!ReferenceEquals(_shown, _core.CurrentTrack)) Render(_core.CurrentTrack);
        else RenderVolatile(_core.CurrentTrack);
    }

    private void Render(Track? t)
    {
        _shown = t;
        if (t is null)
        {
            HeaderText.Text = "NOTHING ON AIR YET";
            TitleText.Text = "Waiting for the station…";
            ArtistText.Text = AlbumText.Text = FactsText.Text = RatingText.Text = MoreText.Text = "";
            LufsText.Text = LraText.Text = DrText.Text = TpText.Text = "--";
            WebButton.IsEnabled = false;
            return;
        }

        HeaderText.Text = t.OnDemand
            ? "PODCAST EPISODE"
            : (t.IsLive ? "LIVE · " : "NOW PLAYING · ") + t.StationName.ToUpperInvariant();
        TitleText.Text = t.Title.Length > 0 ? t.Title : t.Artist;
        ArtistText.Text = t.Title.Length > 0 ? t.Artist : "";
        AlbumText.Text = t.Album;
        AlbumText.Visibility = t.Album.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

        var facts = new List<string>();
        if (t.PlayLength > 0) facts.Add(Fmt.Time(TimeSpan.FromSeconds(t.PlayLength)));
        if (t.TrackerType.Length > 0) facts.Add(t.TrackerType);
        else if (t.Type.Length > 0) facts.Add(t.Type);
        if (t.CreationDateHR.Length > 0) facts.Add((t.OnDemand ? "broadcast " : "added ") + t.CreationDateHR);
        if (t.TrackTotalPlays > 0) facts.Add($"{t.TrackTotalPlays} plays");
        if (t.IsNew) facts.Add("new");
        if (t.IsListenerRequested) facts.Add("listener request");
        FactsText.Text = string.Join(" · ", facts);

        var fd = t.FileData;
        LufsText.Text = Fmt.Num(fd?.Lufs);
        LraText.Text = Fmt.Num(fd?.Lra);
        DrText.Text = Fmt.Num(fd?.Dr, "0.#");
        TpText.Text = Fmt.Num(fd?.TruePeak);

        var more = new List<string>();
        if (fd?.LeftRms is not null)
            more.Add(fd.RightRms is not null
                ? $"RMS L {Fmt.Num(fd.LeftRms)} / R {Fmt.Num(fd.RightRms)} dBFS"
                : $"RMS {Fmt.Num(fd.LeftRms)} dBFS");
        if (fd?.StereoSeparation is not null) more.Add($"stereo separation {Fmt.Num(fd.StereoSeparation)} dB");
        if (t.Bpm is > 0) more.Add($"{t.Bpm.Value:0} BPM");
        if (fd is not null && fd.FormatLine().Length > 0) more.Add(fd.FormatLine());
        MoreText.Text = string.Join("   ·   ", more);
        MoreText.Visibility = more.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

        AboutText.Text = t.About.Trim();
        AboutText.Visibility = t.About.Trim().Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        TagsText.Text = string.Join("  ", t.Tags.Select(tag => "#" + tag));
        TagsText.Visibility = t.Tags.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

        WebButton.IsEnabled = IsStationLink(t.Slug);
        RenderVolatile(t);
        _ = LoadImagesAsync(t);
    }

    /// <summary>The parts that change while the same track plays: rating and what comes next.</summary>
    private void RenderVolatile(Track? t)
    {
        if (t is null) return;
        var stars = Math.Clamp((int)Math.Round(t.CompositeRating ?? 0), 0, 5);
        RatingText.Text = t.CompositeRating is > 0
            ? $"{new string('★', stars)}{new string('☆', 5 - stars)}  {Fmt.Num(t.CompositeRating)} ({t.Votes} votes)"
            : "";
        RatingText.Visibility = RatingText.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

        var next = _toast || t.OnDemand ? null : _core.NextUp;
        var playlist = t.OnDemand ? "" : _core.PlaylistNow;
        NextText.Text = playlist.Length > 0 ? "♪ " + playlist : next is not null ? "Next: " + next.DisplayTitle : "";
        NextText.Visibility = NextText.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private async Task LoadImagesAsync(Track t)
    {
        var request = ++_imageRequest;
        CoverImage.Source = null;
        WaveImage.Source = null;
        WaveImage.Visibility = Visibility.Collapsed;

        var coverUrl = t.Image.Length > 0 ? t.Image : t.Artists.FirstOrDefault(a => a.Image.Length > 0)?.Image ?? "";
        var cover = await LoadBitmapAsync(coverUrl, 192);
        if (request != _imageRequest) return;
        CoverImage.Source = cover;

        if (_toast) return;
        var wave = await LoadBitmapAsync(t.FileData?.WaveformUrl ?? "", 760);
        if (request != _imageRequest || wave is null) return;
        WaveImage.Source = wave;
        WaveImage.Visibility = Visibility.Visible;
    }

    private async Task<BitmapSource?> LoadBitmapAsync(string url, int decodeWidth)
    {
        if (url.Length == 0) return null;
        var bytes = await _core.Api.DownloadAsync(url);
        if (bytes is null || bytes.Length == 0) return null;
        try
        {
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.DecodePixelWidth = decodeWidth;
            image.StreamSource = new MemoryStream(bytes);
            image.EndInit();
            image.Freeze();
            return image;
        }
        catch (Exception e) when (e is NotSupportedException or IOException or InvalidOperationException
                                      or ArgumentException or System.Runtime.InteropServices.COMException)
        {
            // An image format this Windows has no codec for (WebP without the extension, say).
            return null;
        }
    }

    private static bool IsStationLink(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps &&
        (uri.Host.Equals("radio.ericade.net", StringComparison.OrdinalIgnoreCase) ||
         uri.Host.EndsWith(".ericade.net", StringComparison.OrdinalIgnoreCase) ||
         uri.Host.Equals("ericade.radio", StringComparison.OrdinalIgnoreCase) ||
         uri.Host.EndsWith(".ericade.radio", StringComparison.OrdinalIgnoreCase));

    private void Web_Click(object sender, RoutedEventArgs e)
    {
        if (_shown is null || !IsStationLink(_shown.Slug)) return;
        try { Process.Start(new ProcessStartInfo(_shown.Slug) { UseShellExecute = true }); }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException) { }
    }

    private void FadeOut()
    {
        if (_closing) return;
        _closing = true;
        _closeTimer?.Stop();
        var fade = new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(450));
        fade.Completed += (_, _) => Close();
        BeginAnimation(OpacityProperty, fade);
    }

    protected override void OnClosed(EventArgs e)
    {
        _closeTimer?.Stop();
        base.OnClosed(e);
    }

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (_toast || e.ButtonState != MouseButtonState.Pressed) return;
        _moved = true;   // the user chose a place: stop docking to the corner
        DragMove();
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();
}
