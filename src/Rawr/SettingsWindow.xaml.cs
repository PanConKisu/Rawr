using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Threading;
using Rawr.Core.Localization;
using Rawr.Services;
using Rawr.Utils;
using Rawr.ViewModels;
using Microsoft.Win32;

namespace Rawr;

public partial class SettingsWindow : Window
{
    private readonly SettingsViewModel _vm;
    private bool _saved;

    public SettingsWindow()
    {
        InitializeComponent();
        var app = App.Instance;
        _vm = new SettingsViewModel(app.Settings, app.HotkeyText);
        DataContext = _vm;
        RefreshLinkedFolders();

        var recorder = app.Recorder;
        _vm.DesktopDevices = SettingsViewModel.WithDefault(
            recorder?.ListDesktopDevices().Select(d => new DeviceOption(d.Id, d.Name)) ?? [], _vm.DesktopAudioDevice);
        _vm.Microphones = SettingsViewModel.WithDefault(
            recorder?.ListMicrophones().Select(d => new DeviceOption(d.Id, d.Name)) ?? [], _vm.MicrophoneDevice);
        _vm.EncoderInfo = string.IsNullOrEmpty(recorder?.EncoderDescription) ? string.Empty : Loc.F("encoder.using", recorder.EncoderDescription);
        foreach (var slot in _vm.SoundSlots) slot.BrowseRequested += OnBrowseSoundRequested;

        PreviewKeyDown += OnPreviewKeyDown;
        Closing += OnClosing;
        Loc.Instance.LanguageChanged += OnLanguageChanged;
        Closed += (_, _) => Loc.Instance.LanguageChanged -= OnLanguageChanged;
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        WindowTheme.ApplyDarkTitleBar(this);
    }

    private void OnHotkeyClick(object sender, RoutedEventArgs e)
    {
        _vm.CapturingTimelapseHotkey = false;
        _vm.CapturingLongHotkey = false;
        _vm.CapturingHotkey = true;
        _vm.HotkeyError = null;
        App.Instance.SuspendHotkey();
        Keyboard.Focus(HotkeyButton);
    }

    private void OnLongHotkeyClick(object sender, RoutedEventArgs e)
    {
        _vm.CapturingHotkey = false;
        _vm.CapturingTimelapseHotkey = false;
        _vm.CapturingLongHotkey = true;
        _vm.LongHotkeyError = null;
        App.Instance.SuspendHotkey();
        Keyboard.Focus(LongHotkeyButton);
    }

    private void OnTimelapseHotkeyClick(object sender, RoutedEventArgs e)
    {
        _vm.CapturingLongHotkey = false;
        _vm.CapturingHotkey = false;
        _vm.CapturingTimelapseHotkey = true;
        _vm.TimelapseHotkeyError = null;
        App.Instance.SuspendHotkey();
        Keyboard.Focus(TimelapseHotkeyButton);
    }

    private void OnHotkeyLostFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (_vm.CapturingHotkey || _vm.CapturingTimelapseHotkey || _vm.CapturingLongHotkey) EndHotkeyCapture();
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (_vm.CapturingHotkey || _vm.CapturingTimelapseHotkey || _vm.CapturingLongHotkey)
        {
            CaptureHotkey(e);
            return;
        }

        if (e.Key == Key.F && Keyboard.Modifiers == ModifierKeys.Control)
        {
            SearchBox.Focus();
            SearchBox.SelectAll();
            e.Handled = true;
        }
        else if (e.Key == Key.Escape && SearchBox.IsKeyboardFocusWithin && SearchBox.Text.Length > 0)
        {
            SearchBox.Clear();
            e.Handled = true;
        }
    }

    private void CaptureHotkey(KeyEventArgs e)
    {
        e.Handled = true;

        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (key == Key.Escape)
        {
            EndHotkeyCapture();
            return;
        }

        if (HotkeyGesture.IsModifierKey(key)) return;
        var timelapse = _vm.CapturingTimelapseHotkey;
        var gesture = new HotkeyGesture(Keyboard.Modifiers, key);
        var text = gesture.ToString();
        if (_vm.CapturingLongHotkey)
        {
            string? longError = null;
            if (gesture.BlocksTyping) longError = Loc.F("settings.hotkey.typing", text);
            else if (string.Equals(text, _vm.TimelapseHotkey, StringComparison.OrdinalIgnoreCase)) longError = Loc.F("settings.hotkey.long.timelapse", text);
            else if (!string.Equals(text, _vm.Hotkey, StringComparison.OrdinalIgnoreCase) && !HotkeyManager.IsAvailable(gesture))
            {
                longError = Loc.F("settings.hotkey.taken", text);
            }

            _vm.LongHotkeyError = longError;
            if (longError is null) _vm.LongHotkey = text;
            EndHotkeyCapture();
            return;
        }

        var other = timelapse ? _vm.Hotkey : _vm.TimelapseHotkey;

        string? error = null;
        if (gesture.BlocksTyping) error = Loc.F("settings.hotkey.typing", text);
        else if (string.Equals(text, other, StringComparison.OrdinalIgnoreCase))
        {
            error = Loc.F(timelapse ? "settings.hotkey.duplicateClip" : "settings.hotkey.duplicate", text);
        }
        else if (timelapse && _vm.LongRecordingEnabled && string.Equals(text, _vm.LongHotkey, StringComparison.OrdinalIgnoreCase))
        {
            error = Loc.F("settings.hotkey.long.timelapse", text);
        }
        else if (!HotkeyManager.IsAvailable(gesture)) error = Loc.F("settings.hotkey.taken", text);

        if (timelapse)
        {
            _vm.TimelapseHotkeyError = error;
            if (error is null) _vm.TimelapseHotkey = text;
        }
        else
        {
            _vm.HotkeyError = error;
            if (error is null) _vm.Hotkey = text;
        }

        EndHotkeyCapture();
    }

    private void EndHotkeyCapture()
    {
        _vm.CapturingHotkey = false;
        _vm.CapturingTimelapseHotkey = false;
        _vm.CapturingLongHotkey = false;
        App.Instance.ResumeHotkey();
    }

    private void OnClipLengthChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded || !_vm.IsCustomClipLength) return;
        Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
        {
            CustomLengthBox.Focus();
            CustomLengthBox.SelectAll();
        });
    }

    private void OnDigitsOnly(object sender, TextCompositionEventArgs e) => e.Handled = !e.Text.All(char.IsAsciiDigit);

    private void OnCustomLengthKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        CommitCustomLength();
        e.Handled = true;
    }

    private void CommitCustomLength() =>
        BindingOperations.GetBindingExpression(CustomLengthBox, TextBox.TextProperty)?.UpdateSource();

    private void OnSearchChanged(object sender, TextChangedEventArgs e) => ApplySearch();

    private void OnClearSearchClick(object sender, RoutedEventArgs e)
    {
        SearchBox.Clear();
        SearchBox.Focus();
    }

    private void OnLanguageChanged() => Dispatcher.BeginInvoke(DispatcherPriority.Background, ApplySearch);

    private void ApplySearch()
    {
        var query = SearchBox.Text.Trim();
        var words = query.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var anyVisible = false;
        foreach (var section in SectionsHost.Children.OfType<Panel>())
        {
            var header = section.Children.Count > 0 ? SearchText(section.Children[0]) : string.Empty;
            var sectionVisible = false;
            foreach (var tile in section.Children.OfType<Border>())
            {
                var visible = words.Length == 0 || Matches(header + " " + SearchText(tile), words);
                tile.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
                sectionVisible |= visible;
            }

            section.Visibility = sectionVisible ? Visibility.Visible : Visibility.Collapsed;
            anyVisible |= sectionVisible;
        }

        NoResults.Text = anyVisible ? string.Empty : Loc.F("settings.search.empty", query);
        NoResults.Visibility = anyVisible ? Visibility.Collapsed : Visibility.Visible;
        Scroller.ScrollToTop();
    }

    private static bool Matches(string text, string[] words) =>
        words.All(word => CultureInfo.InvariantCulture.CompareInfo.IndexOf(text, word, CompareOptions.IgnoreCase | CompareOptions.IgnoreNonSpace) >= 0);

    private static string SearchText(object root)
    {
        var text = new StringBuilder();
        Collect(root, text);
        return text.ToString();
    }

    private static void Collect(object node, StringBuilder text)
    {
        switch (node)
        {
            case string value:
                text.Append(value).Append(' ');
                return;
            case TextBlock block:
                text.Append(block.Text).Append(' ');
                break;
            case ComboBox combo:
                foreach (var item in combo.Items) text.Append(item).Append(' ');
                break;
        }

        if (node is FrameworkElement { Tag: string tag }) text.Append(tag).Append(' ');
        if (node is FrameworkElement { ToolTip: string tip }) text.Append(tip).Append(' ');
        if (node is DependencyObject element)
        {
            foreach (var child in LogicalTreeHelper.GetChildren(element)) Collect(child, text);
        }
    }

    private void OnBrowseFolderClick(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog { Title = Loc.T("settings.dialog.folder"), InitialDirectory = _vm.ClipsFolder };
        if (dialog.ShowDialog(this) != true) return;
        var chosen = dialog.FolderName.TrimEnd('\\');
        _vm.ClipsFolder = string.Equals(Path.GetFileName(chosen), "Rawr", StringComparison.OrdinalIgnoreCase) ? chosen : Path.Combine(chosen, "Rawr");
    }

    private static SoundService Sounds => App.Instance.Sounds ?? (_fallbackSounds ??= new SoundService());

    private static SoundService? _fallbackSounds;

    private void OnBrowseSoundClick(object sender, RoutedEventArgs e)
    {
        if (SlotOf(sender) is { } slot) BrowseSound(slot);
    }

    private void OnBrowseSoundRequested(SoundSlot slot) =>
        Dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
        {
            slot.ResyncSelection();
            BrowseSound(slot);
        });

    private async void BrowseSound(SoundSlot slot)
    {
        var dialog = new OpenFileDialog { Title = Loc.T("settings.dialog.sound"), Filter = Loc.T("settings.dialog.sound.filter") };
        if (dialog.ShowDialog(this) != true) return;

        var error = await Sounds.PrepareAsync(dialog.FileName);
        if (error is not null)
        {
            _vm.SoundError = Loc.F("settings.soundFailed", Path.GetFileName(dialog.FileName), error);
            return;
        }

        _vm.SoundError = null;
        slot.UseFile(dialog.FileName);
    }

    private void OnTestSoundClick(object sender, RoutedEventArgs e)
    {
        if (SlotOf(sender) is { } slot) Sounds.Play(slot.Kind, slot.Preset, slot.CustomPath, _vm.SoundVolume);
    }

    private static SoundSlot? SlotOf(object sender) => (sender as FrameworkElement)?.Tag as SoundSlot;

    private async void OnSaveClick(object sender, RoutedEventArgs e)
    {
        CommitCustomLength();
        _saved = true;
        _vm.ApplyTo(App.Instance.Settings);
        Close();
        await App.Instance.ApplySettingsAsync();
    }

    private void OnCancelClick(object sender, RoutedEventArgs e) => Close();

    private async void OnCheckUpdatesClick(object sender, RoutedEventArgs e)
    {
        _vm.UpdateStatus = Loc.T("settings.updates.checking");
        var update = await App.Instance.Updates.CheckAsync();
        _vm.UpdateStatus = update is null
            ? Loc.T(App.Instance.Updates.LastCheckSucceeded ? "settings.updates.none" : "settings.updates.failed")
            : Loc.F("settings.updates.found", update.Version.ToString(3));
        if (update is not null) await App.Instance.InstallUpdateAsync();
    }

    private void RefreshLinkedFolders() => LinkedFolders.ItemsSource = App.Instance.Settings.LinkedClipFolders.ToList();

    private void OnImportClick(object sender, RoutedEventArgs e)
    {
        new ImportWindow { Owner = this }.ShowDialog();
        RefreshLinkedFolders();
    }

    private async void OnUnlinkClick(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not string folder) return;
        var settings = App.Instance.Settings;
        settings.LinkedClipFolders.RemoveAll(f => string.Equals(f, folder, StringComparison.OrdinalIgnoreCase));
        settings.Save();
        RefreshLinkedFolders();
        await App.Instance.Clips.RefreshAsync();
    }

    private void OnOpenReportsClick(object sender, RoutedEventArgs e)
    {
        var folder = App.Instance.Reporter?.Folder;
        if (folder is null) return;
        Directory.CreateDirectory(folder);
        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(folder) { UseShellExecute = true });
    }

    private void OnClosing(object? sender, CancelEventArgs e)
    {
        if (_vm.CapturingHotkey || _vm.CapturingTimelapseHotkey) EndHotkeyCapture();
        if (!_saved) _vm.Cancel();
    }
}
