using System.Windows;
using System.Windows.Controls;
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

    public FeedWindow(PlayerCore core, App app)
    {
        _core = core;
        _app = app;
        InitializeComponent();

        FeedList.ItemsSource = core.Activity;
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
                              (_core.Activity.Count == 0 ? " · nothing has happened yet" : "");
        }
        AlertTab.Content = _core.UnreadAlerts > 0 ? $"ADMIN ALERTS ({_core.UnreadAlerts})" : "ADMIN ALERTS";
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
