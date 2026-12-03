using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using EZListener.Core;
using Drawing = System.Drawing;
using Forms = System.Windows.Forms;

namespace EZListener;

/// <summary>The notification-area icon the player lives in while its window is hidden.</summary>
internal sealed class TrayIcon : IDisposable
{
    private readonly PlayerCore _core;
    private readonly App _app;
    private readonly Forms.NotifyIcon _icon;
    private readonly Drawing.Icon _image;
    private readonly Forms.ToolStripMenuItem _showItem, _playItem, _stationsItem, _popupItem, _signItem;

    public TrayIcon(PlayerCore core, App app)
    {
        _core = core;
        _app = app;
        _image = CreateIcon();

        var menu = new Forms.ContextMenuStrip();
        _showItem = Add(menu, "Show player", _app.ToggleMain);
        _showItem.Font = new Drawing.Font(_showItem.Font, Drawing.FontStyle.Bold);
        menu.Items.Add(new Forms.ToolStripSeparator());
        _playItem = Add(menu, "Play", _core.TogglePlay);
        _stationsItem = new Forms.ToolStripMenuItem("Station");
        menu.Items.Add(_stationsItem);
        menu.Items.Add(new Forms.ToolStripSeparator());
        Add(menu, "Track details…", () => _app.ShowTrackInfo());
        Add(menu, "Podcast episodes…", _app.ShowPodcasts);
        Add(menu, "Chat…", _app.ShowChat);
        Add(menu, "Station feed and alerts…", () => _app.ShowFeed());
        menu.Items.Add(new Forms.ToolStripSeparator());
        _popupItem = Add(menu, "Popup when a new track starts", () =>
        {
            _core.Settings.PopupOnTrackChange = !_core.Settings.PopupOnTrackChange;
            _core.Settings.Save();
        });
        _signItem = Add(menu, "Sign in…", () =>
        {
            if (_core.User is null) _app.ShowLogin(null);
            else _ = _core.LogoutAsync();
        });
        menu.Items.Add(new Forms.ToolStripSeparator());
        Add(menu, "Exit", _app.ExitApp);
        menu.Opening += (_, _) => UpdateMenu();

        _icon = new Forms.NotifyIcon
        {
            Icon = _image,
            Text = "EZListener",
            ContextMenuStrip = menu,
            Visible = true,
        };
        _icon.MouseClick += (_, e) =>
        {
            if (e.Button == Forms.MouseButtons.Left) _app.ToggleMain();
        };
        _icon.BalloonTipClicked += (_, _) => _app.ShowMain();

        _core.Changed += UpdateTooltip;
        UpdateTooltip();
    }

    /// <summary>The same picture as a WPF image, for window icons.</summary>
    public ImageSource WindowIcon =>
        Imaging.CreateBitmapSourceFromHIcon(_image.Handle, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());

    private static Forms.ToolStripMenuItem Add(Forms.ContextMenuStrip menu, string text, Action action)
    {
        var item = new Forms.ToolStripMenuItem(text);
        item.Click += (_, _) => action();
        menu.Items.Add(item);
        return item;
    }

    private void UpdateMenu()
    {
        _showItem.Text = _app.IsMainVisible ? "Hide player" : "Show player";
        _playItem.Text = _core.Audio.State switch
        {
            PlayState.Playing when _core.PodcastMode => "Pause",
            PlayState.Paused => "Resume",
            PlayState.Playing or PlayState.Connecting => "Stop",
            _ => "Play",
        };
        _popupItem.Checked = _core.Settings.PopupOnTrackChange;
        _signItem.Text = _core.User is null ? "Sign in…" : $"Sign out ({_core.User.DisplayName})";

        _stationsItem.DropDownItems.Clear();
        foreach (var station in _core.Stations.OrderBy(s => s.StationID))
        {
            var id = station.StationID;
            var item = new Forms.ToolStripMenuItem($"{id}: {station.Name}")
            {
                Checked = !_core.PodcastMode && id == _core.StationId,
            };
            item.Click += (_, _) => _core.SelectStation(id, play: true);
            _stationsItem.DropDownItems.Add(item);
        }
    }

    private void UpdateTooltip()
    {
        var title = _core.CurrentTrack?.DisplayTitle ?? "";
        var state = _core.Audio.State switch
        {
            PlayState.Playing => "▶ ",
            PlayState.Paused => "❚❚ ",
            _ => "",
        };
        var text = title.Length > 0 ? $"{state}{title}" : "EZListener - ericade.radio";
        // The notification area cuts tooltips off; stay inside its limit.
        _icon.Text = text.Length > 120 ? text[..119] + "…" : text;
    }

    public void Balloon(string title, string text, bool warning)
    {
        if (text.Length == 0) text = title;
        _icon.ShowBalloonTip(6000, title.Length > 60 ? title[..60] : title, text.Length > 240 ? text[..240] : text,
            warning ? Forms.ToolTipIcon.Warning : Forms.ToolTipIcon.Info);
    }

    /// <summary>Draws the icon in code so the project needs no binary asset: three level bars.</summary>
    private static Drawing.Icon CreateIcon()
    {
        using var bitmap = new Drawing.Bitmap(32, 32);
        using (var g = Drawing.Graphics.FromImage(bitmap))
        {
            g.SmoothingMode = Drawing.Drawing2D.SmoothingMode.AntiAlias;
            g.Clear(Drawing.Color.Transparent);
            using var back = new Drawing.SolidBrush(Drawing.Color.FromArgb(0x14, 0x18, 0x16));
            using var path = new Drawing.Drawing2D.GraphicsPath();
            const int r = 7;
            path.AddArc(1, 1, r, r, 180, 90);
            path.AddArc(30 - r, 1, r, r, 270, 90);
            path.AddArc(30 - r, 30 - r, r, r, 0, 90);
            path.AddArc(1, 30 - r, r, r, 90, 90);
            path.CloseFigure();
            g.FillPath(back, path);
            using var green = new Drawing.SolidBrush(Drawing.Color.FromArgb(0x46, 0xF5, 0x8A));
            g.FillRectangle(green, 7, 15, 5, 11);
            g.FillRectangle(green, 14, 6, 5, 20);
            g.FillRectangle(green, 21, 11, 5, 15);
        }
        var handle = bitmap.GetHicon();
        try { return (Drawing.Icon)Drawing.Icon.FromHandle(handle).Clone(); }
        finally { DestroyIcon(handle); }
    }

    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(IntPtr handle);

    public void Dispose()
    {
        _core.Changed -= UpdateTooltip;
        _icon.Visible = false;
        _icon.Dispose();
        _image.Dispose();
    }
}
