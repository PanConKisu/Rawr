using System.Windows;
using System.Windows.Input;
using Rawr.Core.Accounts;
using Rawr.Core.Localization;
using Rawr.Utils;

namespace Rawr;

public partial class LoginWindow : Window
{
    private CancellationTokenSource? _signIn;

    public LoginWindow()
    {
        InitializeComponent();
        var remembered = App.Instance.Settings.RememberedAccount;
        UsernameBox.Text = remembered ?? string.Empty;
        RememberBox.IsChecked = remembered is not null;
        ShowState();
        Loaded += (_, _) =>
        {
            if (App.Instance.SignedInAs is not null) return;
            if (UsernameBox.Text.Length == 0) UsernameBox.Focus();
            else PasswordBox.Focus();
        };
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape && App.Instance.SignedInAs is null) Close();
        };
        Closing += (_, _) => _signIn?.Cancel();
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        WindowTheme.Apply(this);
    }

    private void ShowState()
    {
        var signedIn = App.Instance.SignedInAs;
        SignInPanel.Visibility = signedIn is null ? Visibility.Visible : Visibility.Collapsed;
        SignedInPanel.Visibility = signedIn is null ? Visibility.Collapsed : Visibility.Visible;
        Subtitle.Visibility = signedIn is null ? Visibility.Visible : Visibility.Collapsed;
        Heading.Text = Loc.T(signedIn is null ? "login.title" : "login.account");
        Title = Heading.Text;
        if (signedIn is null) return;
        SignedInText.Text = Loc.F("login.signedIn", signedIn);
        var picture = App.Instance.ProfilePicture;
        ProfileAvatar.Show(signedIn, picture);
        RemovePictureButton.Visibility = picture is null ? Visibility.Collapsed : Visibility.Visible;
    }

    private async void OnSignInClick(object sender, RoutedEventArgs e)
    {
        var username = AccountInput.CleanUsername(UsernameBox.Text);
        var password = PasswordBox.Password;
        if (AccountInput.Validate(username, password) is { } invalid)
        {
            ShowError(invalid);
            (username.Length == 0 ? (UIElement)UsernameBox : PasswordBox).Focus();
            return;
        }

        SetBusy(true);
        _signIn = new CancellationTokenSource();
        SignInResult result;
        try
        {
            result = await App.Instance.Accounts.SignInAsync(username, password, _signIn.Token);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex) when (ex is System.Net.Http.HttpRequestException or TimeoutException or System.IO.IOException)
        {
            result = SignInResult.Failure(SignInError.Network);
        }
        finally
        {
            if (IsLoaded) SetBusy(false);
        }

        if (!IsLoaded) return;
        if (!result.Succeeded)
        {
            PasswordBox.Clear();
            ShowError(result.Error ?? SignInError.Unavailable);
            PasswordBox.Focus();
            return;
        }

        PasswordBox.Clear();
        App.Instance.CompleteSignIn(result.DisplayName!, username, RememberBox.IsChecked == true);
        Close();
    }

#if DEBUG
    internal void DebugSubmit(string username)
    {
        UsernameBox.Text = username;
        PasswordBox.Password = username.Length == 0 ? string.Empty : "password";
        OnSignInClick(this, new RoutedEventArgs());
    }
#endif

    private void OnSignOutClick(object sender, RoutedEventArgs e)
    {
        App.Instance.SignOut();
        ShowState();
        PasswordBox.Focus();
    }

    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();

    private void OnChangePictureClick(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog { Title = Loc.T("login.picture.dialog"), Filter = Loc.T("login.picture.filter") };
        if (dialog.ShowDialog(this) != true) return;
        PictureError.Visibility = App.Instance.SetProfilePicture(dialog.FileName) ? Visibility.Collapsed : Visibility.Visible;
        ShowState();
    }

    private void OnRemovePictureClick(object sender, RoutedEventArgs e)
    {
        App.Instance.SetProfilePicture(null);
        PictureError.Visibility = Visibility.Collapsed;
        ShowState();
    }

    private void OnInputChanged(object sender, RoutedEventArgs e) => ErrorBox.Visibility = Visibility.Collapsed;

    private void OnPasswordKey(object sender, KeyEventArgs e) => UpdateCapsLock();

    private void OnPasswordFocus(object sender, KeyboardFocusChangedEventArgs e) => UpdateCapsLock();

    private void UpdateCapsLock() =>
        CapsLockNote.Visibility = PasswordBox.IsKeyboardFocused && Keyboard.IsKeyToggled(Key.CapsLock)
            ? Visibility.Visible
            : Visibility.Collapsed;

    private void ShowError(SignInError error)
    {
        ErrorText.Text = Loc.T(error switch
        {
            SignInError.MissingFields => "login.error.missing",
            SignInError.InvalidCredentials => "login.error.invalid",
            SignInError.Network => "login.error.network",
            _ => "login.error.unavailable",
        });
        ErrorBox.Visibility = Visibility.Visible;
    }

    private void SetBusy(bool busy)
    {
        SignInButton.IsEnabled = !busy;
        SignInButton.Content = Loc.T(busy ? "login.busy" : "login.submit");
        UsernameBox.IsEnabled = !busy;
        PasswordBox.IsEnabled = !busy;
        RememberBox.IsEnabled = !busy;
    }
}
