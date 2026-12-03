using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using EZListener.Core;

namespace EZListener;

/// <summary>
/// What the sockets say besides "now playing": the public station feed (requests, ratings, live
/// overrides, station and system events) and, for administrators, the alerts socket.
/// </summary>
public partial class FeedWindow : Window
{
    private readonly PlayerCore _core;
    private readonly App _app;
    private readonly ListCollectionView _feed;

    public FeedWindow(PlayerCore core, App app)
    {
        _core = core;
        _app = app;
        InitializeComponent();

        // A view of its own, so the filter does not leak into anything else bound to the collection.
        _feed = new ListCollectionView(core.Activity) { Filter = ShowInFeed };
        FeedList.ItemsSource = _feed;
        AllEventsBox.IsChecked = core.Settings.FeedAllEvents;
        AlertList.ItemsSource = core.Alerts;
        core.Changed += Refresh;
        Closed += (_, _) => core.Changed -= Refresh;
        Activated += (_, _) => Refresh();
        Refresh();
    }

    public void ShowAlerts() => Select(alerts: true);

    private bool AlertsShown => AlertTab.IsChecked == true;

    private void Select(bool alerts)
    {
        FeedTab.IsChecked = !alerts;
        AlertTab.IsChecked = alerts;
        FeedList.Visibility = alerts ? Visibility.Collapsed : Visibility.Visible;
        AlertPane.Visibility = alerts ? Visibility.Visible : Visibility.Collapsed;
        AllEventsBox.Visibility = alerts ? Visibility.Collapsed : Visibility.Visible;
        Refresh();
    }

    private void Refresh()
    {
        if (AlertsShown)
        {
            if (IsActive) _core.UnreadAlerts = 0;
            var socket = _core.Admin;
            StatusText.Text = _core.User is null
                ? "Admin alerts WebSocket: sign in with an administrator account (≡ menu on the player)."
                : !_core.User.IsAdministrator && socket.State != SocketState.Ready
                    ? $"Admin alerts WebSocket: administrators only - {_core.User.DisplayName} is \"{_core.User.Privilege}\"."
                    : $"Admin alerts WebSocket: {socket.Status} · {_core.Alerts.Count} alerts";
        }
        else
        {
            var socket = _core.StationSocket;
            var queue = _core.RequestQueue;
            StatusText.Text = $"Station data WebSocket: {socket.Status}" + (queue.Length > 0 ? $" · {queue}" : "") +
                              (_feed.Count > 0 ? "" : _core.Settings.FeedAllEvents
                                  ? " · nothing has happened yet"
                                  : " · no requests, ratings or alerts yet");
        }
        AlertTab.Content = _core.UnreadAlerts > 0 ? $"ADMIN ALERTS ({_core.UnreadAlerts})" : "ADMIN ALERTS";
    }

    private bool ShowInFeed(object item) =>
        _core.Settings.FeedAllEvents || item is ActivityItem { IsHighlight: true };

    private void AllEvents_Click(object sender, RoutedEventArgs e)
    {
        _core.Settings.FeedAllEvents = AllEventsBox.IsChecked == true;
        _core.Settings.Save();
        _feed.Refresh();
        Refresh();
    }

    private void FeedTab_Click(object sender, RoutedEventArgs e) => Select(alerts: false);
    private void AlertTab_Click(object sender, RoutedEventArgs e) => Select(alerts: true);

    private void Alert_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (AlertList.SelectedItem is not AdminAlert alert)
        {
            AlertMeta.Text = "";
            AlertBody.Text = "";
            return;
        }
        var meta = new List<string> { alert.TimeText, alert.Level };
        if (alert.Source.Length > 0) meta.Add("source " + alert.Source);
        if (alert.Origin.Length > 0) meta.Add("origin " + alert.Origin);
        if (alert.AlertID > 0) meta.Add("#" + alert.AlertID);
        if (alert.Truncated) meta.Add("truncated - the full text is in the record");
        AlertMeta.Text = string.Join(" · ", meta);
        AlertBody.Text = alert.Message;
        AlertBody.ScrollToHome();
    }
}
