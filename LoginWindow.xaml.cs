using System.Windows;
using EZListener.Core;

namespace EZListener;

/// <summary>
/// Signs in to the ERICADE API. The password goes straight to POST authenticate/login and is
/// never stored; only the user token the API answers with is kept (encrypted with DPAPI).
/// </summary>
public partial class LoginWindow : Window
{
    private readonly PlayerCore _core;

    public LoginWindow(PlayerCore core)
    {
        _core = core;
        InitializeComponent();
        Loaded += (_, _) => IdentifierBox.Focus();
    }

    private async void Ok_Click(object sender, RoutedEventArgs e)
    {
        var identifier = IdentifierBox.Text.Trim();
        var password = PasswordBox.Password;
        if (identifier.Length == 0 || password.Length == 0)
        {
            Fail("Enter your user name (or e-mail address) and your password.");
            return;
        }

        OkButton.IsEnabled = false;
        ErrorText.Visibility = Visibility.Collapsed;
        try
        {
            await _core.LoginAsync(identifier, password, RememberBox.IsChecked == true);
            PasswordBox.Clear();
            Close();
        }
        catch (ApiException ex)
        {
            Fail(ex.RetryAfter > 0 ? $"{ex.Message} Try again in {ex.RetryAfter} s." : ex.Message);
        }
        catch (Exception ex) when (ex is System.Net.Http.HttpRequestException or TaskCanceledException)
        {
            Fail("Could not reach the API: " + ex.Message);
        }
        finally
        {
            OkButton.IsEnabled = true;
        }
    }

    private void Fail(string message)
    {
        ErrorText.Text = message;
        ErrorText.Visibility = Visibility.Visible;
    }
}
