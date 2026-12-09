using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using Rawr.Core.Localization;
using Rawr.Core.Settings;
using Rawr.Services;
using Rawr.Utils;
using Rawr.Views;
using Microsoft.Win32;

namespace Rawr;

public enum ShellPage
{
    Home,
    Clips,
    Favorites,
    Scene,
    WhatsNew,
    Summary,
}

public partial class ShellWindow : Window
{
    private ShellPage _page;
    private bool _syncing;
    private readonly System.Windows.Threading.DispatcherTimer _timelapseClock = new() { Interval = TimeSpan.FromSeconds(1) };

    public ShellWindow(ShellPage page)
    {
        InitializeComponent();
        Loc.Instance.LanguageChanged += OnLanguageChanged;
        Themes.ThemeManager.Changed += UpdateRecorderStatus;
        App.Instance.RecorderStatusChanged += UpdateRecorderStatus;
        App.Instance.AccountChanged += UpdateAccountCard;
        Loc.Instance.LanguageChanged += UpdateAccountCard;
        Activated += (_, _) => App.Instance.RecordActivity();
        Closed += (_, _) =>
        {
            Loc.Instance.LanguageChanged -= OnLanguageChanged;
            Themes.ThemeManager.Changed -= UpdateRecorderStatus;
            App.Instance.RecorderStatusChanged -= UpdateRecorderStatus;
            App.Instance.AccountChanged -= UpdateAccountCard;
            Loc.Instance.LanguageChanged -= UpdateAccountCard;
        };
        UpdateAccountCard();

        _timelapseClock.Tick += (_, _) => UpdateRecorderStatus();
        Closed += (_, _) => _timelapseClock.Stop();
        UpdateRecorderStatus();
        Navigate(page);
#if DEBUG
        Loaded += async (_, _) => await RunDebugHooksAsync();
#endif
    }

    public ShellPage Page => _page;

    private EditorView? _editor;

    public bool IsEditorOpen => EditorHost.Visibility == Visibility.Visible;

    public void ShowEditor(string? file)
    {
        if (_editor is null)
        {
            _editor = new EditorView();
            _editor.BackRequested += CloseEditor;
            EditorHost.Children.Add(_editor);
            Closing += (_, _) => _editor.Shutdown();
        }

        MainLayout.Visibility = Visibility.Collapsed;
        EditorHost.Visibility = Visibility.Visible;
        UpdateCaptureExclusion();
        if (file is not null) _ = _editor.OpenExternalAsync(file);
        _editor.Focus();
    }

    public void CloseEditor()
    {
        if (!IsEditorOpen) return;
        _editor?.Pause();
        EditorHost.Visibility = Visibility.Collapsed;
        MainLayout.Visibility = Visibility.Visible;
        Title = "Rawr";
        UpdatePageTitle();
        UpdateCaptureExclusion();
    }

    public void Navigate(ShellPage page)
    {
        if (IsEditorOpen) CloseEditor();
        _page = page;
        _syncing = true;
        NavHome.IsChecked = page == ShellPage.Home;
        NavClips.IsChecked = page == ShellPage.Clips;
        NavFavorites.IsChecked = page == ShellPage.Favorites;
        NavScene.IsChecked = page == ShellPage.Scene;
        NavWhatsNew.IsChecked = page == ShellPage.WhatsNew;
        NavSummary.IsChecked = page == ShellPage.Summary;
        _syncing = false;

        PageHost.Content = page switch
        {
            ShellPage.Clips => new ClipsView(favoritesOnly: false),
            ShellPage.Favorites => new ClipsView(favoritesOnly: true),
            ShellPage.Scene => new SceneView(),
            ShellPage.WhatsNew => new WhatsNewView(),
            ShellPage.Summary => new SummaryView(),
            _ => new HomeView(),
        };
        UpdatePageTitle();
        UpdateCaptureExclusion();
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        WindowTheme.Apply(this);
        UpdateCaptureExclusion();
    }

    private void UpdatePageTitle() => PageTitle.Text = Loc.T(_page switch
    {
        ShellPage.Clips => "nav.clips",
        ShellPage.Favorites => "nav.favorites",
        ShellPage.Scene => "scene.title",
        ShellPage.WhatsNew => "nav.whatsNew",
        ShellPage.Summary => "home.summary",
        _ => "nav.home",
    });

    private const uint WdaNone = 0;
    private const uint WdaExcludeFromCapture = 0x11;

    [System.Runtime.InteropServices.DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowDisplayAffinity(IntPtr hwnd, uint affinity);

    private void UpdateCaptureExclusion()
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;
        SetWindowDisplayAffinity(hwnd, _page == ShellPage.Scene && !IsEditorOpen ? WdaExcludeFromCapture : WdaNone);
    }

    private void UpdateRecorderStatus()
    {
        var app = App.Instance;
        var recorder = app.Recorder;
        var state = recorder?.State ?? RecorderState.Off;
        var (title, brushKey, fallback) = state switch
        {
            RecorderState.Recording => ("side.rec.recording", "SuccessBrush", Colors.Transparent),
            RecorderState.Starting => ("side.rec.starting", "WarningBrush", Colors.Transparent),
            RecorderState.Error => ("side.rec.error", "DangerBrush", Colors.Transparent),
            _ => ("side.rec.off", "TextMutedBrush", Colors.Transparent),
        };
        RecDot.Fill = TryFindResource(brushKey) as Brush ?? new SolidColorBrush(fallback);
        RecTitle.Text = Loc.T(title);

        var settings = app.Settings.Recorder;
        RecDetail.Text = "· " + Loc.F("side.rec.detail", app.HotkeyText, settings.SecondsBefore + settings.SecondsAfter);
        RecSource.Text = state == RecorderState.Error
            ? recorder?.Error ?? string.Empty
            : app.CurrentGame is { } game ? Loc.F("side.rec.game", game.DisplayName) : Loc.T("side.rec.screen");
        if (recorder is { IsLongRecording: true })
        {
            RecSource.Text = Loc.F("side.rec.long", Utils.TimeFormat.Format((DateTime.Now - recorder.LongRecordingStartedAt).TotalSeconds, centiseconds: false));
            if (!_timelapseClock.IsEnabled) _timelapseClock.Start();
        }
        else if (recorder is { IsTimelapseRunning: true })
        {
            RecSource.Text = Loc.F("side.rec.timelapse", Utils.TimeFormat.Format((DateTime.Now - recorder.TimelapseStartedAt).TotalSeconds, centiseconds: false));
            if (!_timelapseClock.IsEnabled) _timelapseClock.Start();
        }
        else
        {
            _timelapseClock.Stop();
        }

        RecSource.ToolTip = RecSource.Text;

        var paused = state is RecorderState.Off or RecorderState.Error;
        RecToggle.Content = paused ? "" : "";
        RecToggle.ToolTip = Loc.T(paused ? "side.rec.resume" : "side.rec.pause");
        RecToggle.Visibility = recorder is null ? Visibility.Collapsed : Visibility.Visible;
        UpdateCapturePill(state);
        UpdateUpdateButton();
    }

    private void UpdateUpdateButton()
    {
        var app = App.Instance;
        if (app.UpdateProgress is { } progress)
        {
            UpdateText.Text = Loc.F("update.downloading", (int)Math.Round(progress * 100));
            UpdateButton.IsEnabled = false;
            UpdateButton.Visibility = Visibility.Visible;
            return;
        }

        UpdateButton.IsEnabled = true;
        if (app.OfferedUpdate is { } update)
        {
            UpdateText.Text = Loc.F("update.button", update.Version.ToString(3));
            UpdateButton.ToolTip = Loc.T("update.button.tip");
            UpdateButton.Visibility = Visibility.Visible;
        }
        else
        {
            UpdateButton.Visibility = Visibility.Collapsed;
        }
    }

    private async void OnUpdateClick(object sender, RoutedEventArgs e) => await App.Instance.InstallUpdateAsync();

    private void UpdateCapturePill(RecorderState state)
    {
        if (state != RecorderState.Recording)
        {
            CapturePill.Visibility = Visibility.Collapsed;
            return;
        }

        var app = App.Instance;
        ImageSource? icon = null;
        if (app.CurrentGame is { } game)
        {
            CaptureText.Text = Loc.F(app.GameOutOfFocus ? "header.capture.background" : "header.capture.game", game.DisplayName);
            CaptureGlyph.Text = "";
            icon = game.Icon;
        }
        else if (app.DetectedGame is { } pending)
        {
            CaptureText.Text = Loc.F("header.capture.hooking", pending.DisplayName);
            CaptureGlyph.Text = "";
            icon = pending.Icon;
        }
        else if (app.Settings.Recorder is { UsesWindow: true } windowSettings)
        {
            CaptureText.Text = Loc.F("header.capture.game", Services.OpenWindows.AppName(windowSettings.WindowExecutable!));
            CaptureGlyph.Text = "";
            icon = Services.OpenWindows.IconOf(windowSettings.WindowExecutable);
        }
        else
        {
            var screens = Services.RecorderService.ChosenScreens(app.Settings.Recorder);
            CaptureText.Text = screens.Count > 1
                ? Loc.F("header.capture.screens", ScreenNumber.Of(screens[0].DeviceName), ScreenNumber.Of(screens[1].DeviceName))
                : Loc.F("header.capture.screen", ScreenNumber.Of(screens[0].DeviceName));
            CaptureGlyph.Text = "";
        }

        CaptureIcon.Source = icon;
        CaptureIcon.Visibility = icon is null ? Visibility.Collapsed : Visibility.Visible;
        CaptureGlyph.Visibility = icon is null ? Visibility.Visible : Visibility.Collapsed;
        CapturePill.Visibility = Visibility.Visible;
    }

    private void OnLanguageChanged()
    {
        UpdatePageTitle();
        UpdateRecorderStatus();
    }

    private void OnNavChecked(object sender, RoutedEventArgs e)
    {
        if (_syncing) return;
        if (ReferenceEquals(sender, NavClips)) Navigate(ShellPage.Clips);
        else if (ReferenceEquals(sender, NavFavorites)) Navigate(ShellPage.Favorites);
        else if (ReferenceEquals(sender, NavScene)) Navigate(ShellPage.Scene);
        else if (ReferenceEquals(sender, NavWhatsNew)) Navigate(ShellPage.WhatsNew);
        else if (ReferenceEquals(sender, NavSummary)) Navigate(ShellPage.Summary);
        else Navigate(ShellPage.Home);
    }

    private void OnSettingsClick(object sender, RoutedEventArgs e) => App.Instance.ShowSettings();

    private void OnAccountClick(object sender, System.Windows.Input.MouseButtonEventArgs e) => App.Instance.ShowAccount(this);

    private void OnAccountHover(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (AccountRow.IsMouseOver) AccountRow.SetResourceReference(Border.BackgroundProperty, "SurfaceHoverBrush");
        else AccountRow.Background = Brushes.Transparent;
    }

    private void UpdateAccountCard()
    {
        var app = App.Instance;
        var signedIn = app.SignedInAs;
        AccountAvatar.Show(signedIn, signedIn is null ? null : app.ProfilePicture);
        AccountName.Text = signedIn ?? Loc.T("nav.signIn");
        AccountStatus.Text = Loc.T(signedIn is null ? "side.account.signedOut" : "side.account.signedIn");
        AccountRow.ToolTip = signedIn is null ? Loc.T("login.title") : Loc.F("login.signedIn", signedIn);
    }

    private void OnCaptureSourceClick(object sender, System.Windows.Input.MouseButtonEventArgs e) => App.Instance.ShowCaptureSource();

    private void OnAboutClick(object sender, RoutedEventArgs e) => new AboutWindow { Owner = this }.ShowDialog();

    private void OnRecToggleClick(object sender, RoutedEventArgs e) => App.Instance.ToggleRecording();

    private void OnOpenClipClick(object sender, RoutedEventArgs e)
    {
        var folder = App.Instance.Clips.Folder;
        var dialog = new OpenFileDialog
        {
            Title = Loc.T("dialog.open.title"),
            Filter = Loc.T("dialog.open.filter"),
            InitialDirectory = Directory.Exists(folder) ? folder : null,
        };
        if (dialog.ShowDialog(this) == true) App.Instance.ShowEditor(dialog.FileName);
    }

#if DEBUG
    private async Task RunDebugHooksAsync()
    {
        var args = Environment.GetCommandLineArgs();
        string? Get(string name)
        {
            var i = Array.IndexOf(args, name);
            return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
        }

        if (Get("--debug-overlay") is { } overlay)
        {
            OverlayWindow.ExcludeFromCapture = false;
            var notices = App.Instance.Overlay;
            switch (overlay)
            {
                case "ready": notices.ShowReady(); break;
                case "screen": notices.ShowScreen(); break;
                case "game": notices.ShowGame(Imaging.CreateBitmapSourceFromHIcon(System.Drawing.SystemIcons.Application.Handle, Int32Rect.Empty, System.Windows.Media.Imaging.BitmapSizeOptions.FromEmptyOptions())); break;
                case "saved": notices.ShowSaved(1080); break;
                case "countdown": notices.ShowCountdown(10); break;
                case "timelapse": notices.ShowTimelapseStarted("F9"); break;
                case "timelapse-saved": notices.ShowTimelapseSaved(TimeSpan.FromMinutes(133), TimeSpan.FromSeconds(266)); break;
            }

            await Task.Delay(int.TryParse(Get("--debug-overlay-delay"), out var delay) ? delay : 700);
            var card = Application.Current.Windows.OfType<OverlayWindow>().FirstOrDefault();
            if (card is not null && Get("--debug-overlay-screenshot") is { } cardShot) EditorView.CaptureWindow(card, cardShot);
        }

        if (Get("--debug-capture-source-screenshot") is { } pickerShot)
        {
            var picker = new CaptureSourceWindow(App.Instance.Settings.Recorder) { Owner = this };
            picker.Show();
            await Task.Delay(800);
            EditorView.CaptureWindow(picker, pickerShot);
            picker.Close();
        }

        if (Get("--debug-signed-in") is { } account) App.Instance.CompleteSignIn(account, account, remember: false);
        if (Get("--debug-profile-picture") is { } profilePicture) App.Instance.SetProfilePicture(profilePicture);

        if (Get("--debug-login-screenshot") is { } loginShot)
        {
            var login = new LoginWindow { Owner = this };
            login.Show();
            await Task.Delay(500);
            if (Get("--debug-login-submit") is { } attempt)
            {
                login.DebugSubmit(attempt);
                await Task.Delay(1200);
            }

            EditorView.CaptureWindow(login, loginShot);
            login.Close();
        }

        if (!args.Any(a => a is "--debug-page" or "--debug-shell-screenshot" or "--debug-gallery-scroll")) return;

        if (Get("--debug-fake-game") is { } fakeGame)
        {
            for (var i = 0; i < 150 && App.Instance.Recorder?.State != RecorderState.Recording; i++) await Task.Delay(100);
            App.Instance.DebugFakeGame(fakeGame);
        }
        else if (int.TryParse(Get("--debug-focus-pid"), out var focusPid))
        {
            for (var i = 0; i < 150 && App.Instance.Recorder?.State != RecorderState.Recording; i++) await Task.Delay(100);
            App.Instance.DebugFocusProcess(focusPid);
            for (var i = 0; i < 100 && App.Instance.CurrentGame is null; i++) await Task.Delay(100);
            await Task.Delay(int.TryParse(Get("--debug-save-delay"), out var saveDelay) ? saveDelay : 1500);
            if (args.Contains("--debug-save-clip") && App.Instance.Recorder is { } saver)
            {
                var saved = new TaskCompletionSource<string?>();
                App.Instance.ClipSaved += path => saved.TrySetResult(path);
                saver.SaveFailed += _ => saved.TrySetResult(null);
                await saver.SaveClipAsync();
                Core.Diagnostics.Log.Info($"DEBUG saved clip: {await saved.Task.WaitAsync(TimeSpan.FromSeconds(60)) ?? "(failed)"}");
            }
        }
        else if (args.Contains("--debug-recorder"))
        {
            for (var i = 0; i < 150 && App.Instance.Recorder?.State != RecorderState.Recording; i++) await Task.Delay(100);
            if (args.Contains("--debug-save-clip") && App.Instance.Recorder is { } saver)
            {
                await Task.Delay(int.TryParse(Get("--debug-save-delay"), out var delay) ? delay : 1500);
                var saved = new TaskCompletionSource<string?>();
                App.Instance.ClipSaved += path => saved.TrySetResult(path);
                saver.SaveFailed += _ => saved.TrySetResult(null);
                await saver.SaveClipAsync();
                await saved.Task.WaitAsync(TimeSpan.FromSeconds(60));
                await Task.Delay(500);
                Core.Diagnostics.Log.Info($"DEBUG clips folder: {string.Join(", ", Directory.GetFiles(App.Instance.Settings.Recorder.ResolvedClipsFolder).Select(Path.GetFileName))}");
                await App.Instance.Clips.RefreshAsync();
            }
        }

        switch (Get("--debug-page"))
        {
            case "clips":
                Navigate(ShellPage.Clips);
                break;
            case "favorites":
                Navigate(ShellPage.Favorites);
                break;
            case "whatsnew":
                await Task.Delay(500);
                Navigate(ShellPage.WhatsNew);
                break;
            case "summary":
                await Task.Delay(500);
                Navigate(ShellPage.Summary);
                break;
            case "scene":
                await Task.Delay(500);
                Navigate(ShellPage.Scene);
                if (int.TryParse(Get("--debug-scene-select"), out var layerIndex) && PageHost.Content is SceneView scene)
                {
                    await Task.Delay(300);
                    scene.DebugSelect(layerIndex);
                    if (double.TryParse(Get("--debug-scene-scroll"), out var scroll)) scene.DebugScrollProps(scroll);
                }

                await Task.Delay(int.TryParse(Get("--debug-scene-wait"), out var sceneWait) ? sceneWait : 2500);
                break;
        }

        await Dispatcher.InvokeAsync(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
        for (var i = 0; i < 100 && !App.Instance.Clips.IsLoaded; i++) await Task.Delay(100);

        async Task WaitForVisibleThumbnails()
        {
            await Task.Delay(300);
            for (var i = 0; i < 150 && App.Instance.Clips.All.Any(c => c.VisibleCount > 0 && c.Thumbnail is null && c.Duration == 0); i++) await Task.Delay(100);
        }

        await WaitForVisibleThumbnails();
        var clips = App.Instance.Clips;
        Core.Diagnostics.Log.Info($"DEBUG shell opened: {clips.All.Count} clips, {clips.All.Count(c => c.VisibleCount > 0)} cards realized, {clips.ThumbnailsInMemory} thumbnails in memory");

        if (Get("--debug-rename") is { } newName && clips.All.FirstOrDefault() is { } first)
        {
            var renamed = await clips.RenameAsync(first, newName);
            Core.Diagnostics.Log.Info($"DEBUG rename {renamed}: {string.Join(", ", clips.All.Select(c => c.Name))}");
            await WaitForVisibleThumbnails();
        }

        if (args.Contains("--debug-rename-edit") && FindCard(this) is { } firstCard)
        {
            firstCard.DebugBeginRename();
            await Task.Delay(300);
        }

        if (FindCard(this) is { } uploadCard)
        {
            if (args.Contains("--debug-card-actions")) uploadCard.DebugShowActions();
            if (args.Contains("--debug-upload-first"))
            {
                _ = uploadCard.DebugUploadAsync();
                await Task.Delay(int.TryParse(Get("--debug-upload-wait"), out var uploadWait) ? uploadWait : 1000);
            }
        }

        static ClipCard? FindCard(DependencyObject parent)
        {
            for (var i = 0; i < System.Windows.Media.VisualTreeHelper.GetChildrenCount(parent); i++)
            {
                var child = System.Windows.Media.VisualTreeHelper.GetChild(parent, i);
                if (child is ClipCard found) return found;
                if (FindCard(child) is { } nested) return nested;
            }

            return null;
        }

        if (args.Contains("--debug-gallery-scroll") && PageHost.Content is ClipsView view && view.Scroller is { } scroller)
        {
            while (scroller.VerticalOffset + scroller.ViewportHeight < scroller.ExtentHeight - 1)
            {
                scroller.ScrollToVerticalOffset(scroller.VerticalOffset + 180);
                await Task.Delay(60);
            }

            await WaitForVisibleThumbnails();
            await Task.Delay(500);
            Core.Diagnostics.Log.Info($"DEBUG gallery scrolled to the end: {clips.All.Count(c => c.VisibleCount > 0)} cards realized, {clips.ThumbnailsInMemory} thumbnails in memory");
        }

        if (args.Contains("--debug-gallery-reopen"))
        {
            Navigate(ShellPage.Clips);
            await Task.Delay(2000);
        }

        if (args.Contains("--debug-gallery-reopen") && PageHost.Content is ClipsView gallery && gallery.Scroller is { } list)
        {
            list.ScrollToVerticalOffset(list.ScrollableHeight / 2);
            await Task.Delay(500);
            var before = list.VerticalOffset;
            ShowEditor(App.Instance.Clips.All[App.Instance.Clips.All.Count / 2].FilePath);
            await Task.Delay(2500);
            CloseEditor();
            await Task.Delay(800);
            var afterEditor = (PageHost.Content as ClipsView)?.Scroller?.VerticalOffset;
            await App.Instance.Clips.RefreshAsync();
            await Task.Delay(800);
            var afterRefresh = (PageHost.Content as ClipsView)?.Scroller?.VerticalOffset;
            Core.Diagnostics.Log.Info($"DEBUG gallery offset {before:0} -> after editor {afterEditor:0} -> after refresh {afterRefresh:0} (same view: {ReferenceEquals(PageHost.Content, gallery)})");
        }

        if (Get("--debug-import-screenshot") is { } importShot)
        {
            var import = new ImportWindow { Owner = this };
            import.Show();
            await Task.Delay(int.TryParse(Get("--debug-import-wait"), out var importWait) ? importWait : 4000);
            EditorView.CaptureWindow(import, importShot);
            import.Close();
        }

        if (Get("--debug-shell-screenshot") is { } shot)
        {
            SetWindowDisplayAffinity(new WindowInteropHelper(this).Handle, WdaNone);
            await Task.Delay(400);
            EditorView.CaptureWindow(this, shot);
            UpdateCaptureExclusion();
        }

        if (args.Contains("--debug-scene-edit"))
        {
            var scene = App.Instance.Scene;
            if (scene.Layers.FirstOrDefault(l => l.Kind == Core.Scenes.LayerKind.Text) is { } title)
            {
                title.CenterY = 0.62;
                title.Rotation = -8;
                title.Spans[0].Color = "#FFFFD43B";
                scene.TextEdited(title, commit: true);
            }

            if (scene.Layers.FirstOrDefault(l => l.Id == "pic") is { } picture) scene.Remove(picture);
            await Task.Delay(1500);
        }

        if (args.Contains("--debug-scene-clip") && App.Instance.Recorder is { } clipper)
        {
            var saved = new TaskCompletionSource<string?>();
            App.Instance.ClipSaved += path => saved.TrySetResult(path);
            clipper.SaveFailed += _ => saved.TrySetResult(null);
            await clipper.SaveClipAsync();
            Core.Diagnostics.Log.Info($"DEBUG saved clip: {await saved.Task.WaitAsync(TimeSpan.FromSeconds(60)) ?? "(failed)"}");
        }

        if (args.Contains("--debug-exit")) Application.Current.Shutdown();
    }
#endif
}
