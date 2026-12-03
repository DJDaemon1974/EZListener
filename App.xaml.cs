using System.Windows;
using System.Windows.Media;
using EZListener.Core;

namespace EZListener;

/// <summary>
/// Owns the player core, the tray icon and the windows. The process keeps running - and playing -
/// with every window hidden; it ends only through Exit.
/// </summary>
public partial class App : Application
{
    private const string InstanceName = "EZListener.SingleInstance";
    private const string ShowSignalName = "EZListener.ShowWindow";

    private Mutex? _instance;
    private EventWaitHandle? _showSignal;
    private PlayerCore? _core;
    private TrayIcon? _tray;
    private MainWindow? _main;
    private TrackInfoWindow? _info, _toast;
    private PodcastWindow? _podcasts;
    private ChatWindow? _chat;
    private FeedWindow? _feed;
    private bool _exiting;

    public ImageSource? WindowIcon { get; private set; }
    public bool IsMainVisible => _main is { IsVisible: true };

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        _instance = new Mutex(true, InstanceName, out var first);
        if (!first)
        {
            // Already running: ask that instance to show itself, then leave.
            try
            {
                using var signal = EventWaitHandle.OpenExisting(ShowSignalName);
                signal.Set();
            }
            catch (WaitHandleCannotBeOpenedException) { }
            _instance.Dispose();
            _instance = null;
            Shutdown();
            return;
        }

        _showSignal = new EventWaitHandle(false, EventResetMode.AutoReset, ShowSignalName);
        var waiter = new Thread(() =>
        {
            while (_showSignal.WaitOne())
            {
                if (_exiting) return;
                Dispatcher.BeginInvoke(ShowMain);
            }
        })
        { IsBackground = true, Name = "EZListener show signal" };
        waiter.Start();

        DispatcherUnhandledException += (_, args) =>
        {
            // A drawing or event glitch must not stop the music.
            _core?.AddActivity("", "player", "low", "Unexpected error: " + args.Exception.Message);
            args.Handled = true;
        };

        _core = new PlayerCore(Settings.Load());
        _tray = new TrayIcon(_core, this);
        WindowIcon = _tray.WindowIcon;
        _main = new MainWindow(_core, this) { Icon = WindowIcon };

        _core.TrackStarted += OnTrackStarted;
        _core.Notify += (title, text, warning) => _tray?.Balloon(title, text, warning);

        var startHidden = e.Args.Any(a => a.Equals("--minimized", StringComparison.OrdinalIgnoreCase) ||
                                          a.Equals("/minimized", StringComparison.OrdinalIgnoreCase));
        if (!startHidden) _main.Show();
        if (e.Args.Any(a => a.Equals("--play", StringComparison.OrdinalIgnoreCase))) _core.PlayLive();

        await _core.StartAsync();
    }

    private void OnTrackStarted(Track track)
    {
        if (_core is null || !_core.Settings.PopupOnTrackChange) return;
        // Only while listening: nobody wants popups from a radio that is switched off.
        if (_core.Audio.State is not (PlayState.Playing or PlayState.Connecting)) return;
        if (_info is { IsVisible: true }) return;   // the details window is already showing it

        _toast?.Close();
        _toast = new TrackInfoWindow(_core, this, track, toast: true) { Icon = WindowIcon };
        _toast.Closed += (s, _) => { if (ReferenceEquals(_toast, s)) _toast = null; };
        _toast.Show();
    }

    // ------------------------------------------------------------ windows

    public void ShowMain()
    {
        if (_main is null) return;
        _main.Show();
        _main.WindowState = WindowState.Normal;
        _main.Activate();
    }

    public void ToggleMain()
    {
        if (_main is null) return;
        // Clicking the tray icon takes the focus away first, so visibility is the only usable test.
        if (_main.IsVisible) HideToTray();
        else ShowMain();
    }

    public void HideToTray()
    {
        if (_main is null || _core is null) return;
        _main.Hide();
        if (_core.Settings.TrayHintShown) return;
        _core.Settings.TrayHintShown = true;
        _core.Settings.Save();
        _tray?.Balloon("EZListener keeps running here",
            "Click the icon to bring the player back, right-click it for the menu.", false);
    }

    public void ShowTrackInfo()
    {
        if (_core is null) return;
        _toast?.Close();
        if (_info is null)
        {
            _info = new TrackInfoWindow(_core, this, null, toast: false) { Icon = WindowIcon };
            _info.Closed += (_, _) => _info = null;
        }
        _info.Show();
        _info.Activate();
    }

    public void ShowPodcasts()
    {
        if (_core is null) return;
        if (_podcasts is null)
        {
            _podcasts = new PodcastWindow(_core) { Icon = WindowIcon };
            _podcasts.Closed += (_, _) => _podcasts = null;
        }
        Bring(_podcasts);
    }

    public void ShowChat()
    {
        if (_core is null) return;
        if (_chat is null)
        {
            _chat = new ChatWindow(_core, this) { Icon = WindowIcon };
            _chat.Closed += (_, _) => _chat = null;
        }
        Bring(_chat);
    }

    public void ShowFeed(bool alerts = false)
    {
        if (_core is null) return;
        if (_feed is null)
        {
            _feed = new FeedWindow(_core, this) { Icon = WindowIcon };
            _feed.Closed += (_, _) => _feed = null;
        }
        if (alerts) _feed.ShowAlerts();
        Bring(_feed);
    }

    public void ShowLogin(Window? owner)
    {
        if (_core is null || _core.User is not null) return;
        var login = new LoginWindow(_core) { Icon = WindowIcon };
        if (owner is { IsVisible: true }) login.Owner = owner;
        else login.WindowStartupLocation = WindowStartupLocation.CenterScreen;
        login.ShowDialog();
    }

    private static void Bring(Window window)
    {
        window.Show();
        if (window.WindowState == WindowState.Minimized) window.WindowState = WindowState.Normal;
        window.Activate();
    }

    public void ExitApp()
    {
        if (_exiting) return;
        _exiting = true;
        if (_core is not null && _main is not null && !double.IsNaN(_main.Left) && !double.IsNaN(_main.Top))
        {
            _core.Settings.WindowLeft = _main.Left;
            _core.Settings.WindowTop = _main.Top;
        }
        _tray?.Dispose();
        _core?.Dispose();
        _showSignal?.Set();
        Shutdown();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        if (!_exiting)
        {
            _tray?.Dispose();
            _core?.Dispose();
        }
        _instance?.Dispose();
        base.OnExit(e);
    }
}
