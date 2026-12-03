using System.Collections.Specialized;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using EZListener.Core;

namespace EZListener;

/// <summary>The station chat (bridged to Discord): read, write, reply and react.</summary>
public partial class ChatWindow : Window
{
    private readonly PlayerCore _core;
    private readonly App _app;
    private readonly DispatcherTimer _errorTimer;
    private ChatMessage? _replyTo;
    private ChatMessage? _reactTo;

    public ChatWindow(PlayerCore core, App app)
    {
        _core = core;
        _app = app;
        InitializeComponent();

        MessageList.ItemsSource = core.ChatMessages;
        core.ChatMessages.CollectionChanged += OnMessagesChanged;
        core.Changed += Refresh;
        core.ChatError += ShowError;
        Closed += (_, _) =>
        {
            core.ChatMessages.CollectionChanged -= OnMessagesChanged;
            core.Changed -= Refresh;
            core.ChatError -= ShowError;
        };
        Activated += (_, _) => MarkRead();

        _errorTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(8) };
        _errorTimer.Tick += (_, _) =>
        {
            _errorTimer.Stop();
            ErrorText.Visibility = Visibility.Collapsed;
        };

        Loaded += (_, _) =>
        {
            ScrollToEnd();
            InputBox.Focus();
        };
        Refresh();
    }

    private void MarkRead()
    {
        if (_core.UnreadChat == 0) return;
        _core.UnreadChat = 0;
        Refresh();
    }

    private void Refresh()
    {
        if (IsActive && _core.UnreadChat != 0) _core.UnreadChat = 0;

        var user = _core.User;
        var socket = _core.Chat;
        var ready = socket.State == SocketState.Ready;

        SignButton.Content = user is null ? "Sign in…" : "Sign out";
        WhoText.Text = user is null
            ? "Sign in with your radio.ericade.net account to chat"
            : ready ? $"{_core.ChatInfo?.Name ?? user.DisplayName}" : user.DisplayName;

        var parts = new List<string> { user is null ? "Not connected" : socket.Status };
        if (ready)
        {
            parts.Add($"{_core.ChatUsers} online");
            if (_core.DiscordConnected is { } up) parts.Add(up ? "Discord bridge up" : "Discord bridge DOWN");
            if (!_core.ChatCanSend) parts.Add("read-only for this account");
        }
        StatusText.Text = string.Join(" · ", parts);

        ReconnectButton.Visibility = user is not null && socket.State is SocketState.Failed or SocketState.Stopped
            ? Visibility.Visible : Visibility.Collapsed;

        var canSend = ready && _core.ChatCanSend;
        InputBox.IsEnabled = canSend;
        SendButton.IsEnabled = canSend;
        if (_core.ChatInfo is { MaxLength: > 0 } info) InputBox.MaxLength = info.MaxLength;
    }

    private void OnMessagesChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.Action is NotifyCollectionChangedAction.Add or NotifyCollectionChangedAction.Reset) ScrollToEnd();
    }

    private void ScrollToEnd()
    {
        if (MessageList.Items.Count == 0) return;
        Dispatcher.BeginInvoke(() =>
        {
            if (MessageList.Items.Count > 0) MessageList.ScrollIntoView(MessageList.Items[^1]);
        }, DispatcherPriority.Background);
    }

    private void ShowError(string message)
    {
        ErrorText.Text = message;
        ErrorText.Visibility = Visibility.Visible;
        _errorTimer.Stop();
        _errorTimer.Start();
    }

    // ------------------------------------------------------------ sending

    private async void Send_Click(object sender, RoutedEventArgs e)
    {
        var text = InputBox.Text.Trim();
        if (text.Length == 0) return;
        var sent = await _core.Chat.SendTextAsync(text, _replyTo?.ID);
        if (!sent)
        {
            ShowError("Not connected - the message was not sent.");
            return;
        }
        InputBox.Clear();
        SetReply(null);
    }

    private void Input_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            Send_Click(sender, e);
            e.Handled = true;
        }
        else if (e.Key == Key.Escape && _replyTo is not null)
        {
            SetReply(null);
            e.Handled = true;
        }
    }

    private void SetReply(ChatMessage? message)
    {
        _replyTo = message is { ID.Length: > 0 } ? message : null;
        ReplyBanner.Visibility = _replyTo is null ? Visibility.Collapsed : Visibility.Visible;
        if (_replyTo is not null)
        {
            var text = _replyTo.Text.ReplaceLineEndings(" ");
            ReplyText.Text = $"Replying to {_replyTo.Name}: {text}";
            InputBox.Focus();
        }
    }

    private void CancelReply_Click(object sender, RoutedEventArgs e) => SetReply(null);

    // -------------------------------------------------- message actions

    private static ChatMessage? MessageOf(object sender) =>
        sender is FrameworkElement { DataContext: ChatMessage m } ? m : null;

    private void Reply_Click(object sender, RoutedEventArgs e) => SetReply(MessageOf(sender));

    private void Copy_Click(object sender, RoutedEventArgs e)
    {
        if (MessageOf(sender) is not { } message) return;
        try { Clipboard.SetText($"{message.Name}: {message.Text}"); }
        catch (System.Runtime.InteropServices.ExternalException) { /* clipboard busy */ }
    }

    private void React_Click(object sender, RoutedEventArgs e)
    {
        if (MessageOf(sender) is not { ID.Length: > 0 } message) return;
        var emoji = _core.ChatInfo?.ReactionEmoji ?? [];
        if (emoji.Count == 0 || _core.Chat.State != SocketState.Ready)
        {
            ShowError("Reactions are available once the chat is connected.");
            return;
        }

        _reactTo = message;
        if (EmojiPanel.Children.Count != emoji.Count)
        {
            EmojiPanel.Children.Clear();
            foreach (var symbol in emoji)
            {
                var button = new Button
                {
                    Style = (Style)FindResource("Btn"),
                    Content = symbol,
                    Width = 34,
                    Height = 30,
                    Padding = new Thickness(0),
                    Margin = new Thickness(1),
                    FontSize = 15,
                    FontFamily = new System.Windows.Media.FontFamily("Segoe UI Emoji, Segoe UI Symbol, Segoe UI"),
                    Focusable = false,
                };
                button.Click += async (_, _) =>
                {
                    EmojiPopup.IsOpen = false;
                    if (_reactTo is null) return;
                    var mine = _reactTo.Reactions.FirstOrDefault(r => r.Emoji == symbol)?.Mine ?? false;
                    await _core.Chat.ReactAsync(_reactTo.ID, symbol, on: !mine);
                };
                EmojiPanel.Children.Add(button);
            }
        }
        EmojiPopup.IsOpen = true;
    }

    private async void Reaction_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: ChatReaction reaction }) return;
        if (reaction.MessageID.Length == 0) return;
        if (!reaction.Mine && !reaction.Pickable)
        {
            ShowError("That emoji cannot be picked from here - it was added in Discord.");
            return;
        }
        await _core.Chat.ReactAsync(reaction.MessageID, reaction.Emoji, on: !reaction.Mine);
    }

    // ------------------------------------------------------------ account

    private void Sign_Click(object sender, RoutedEventArgs e)
    {
        if (_core.User is null) _app.ShowLogin(this);
        else _ = _core.LogoutAsync();
    }

    private void Reconnect_Click(object sender, RoutedEventArgs e) => _core.ReconnectChat();
}
