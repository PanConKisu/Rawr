using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Rawr.ViewModels;

namespace Rawr.Views;

public partial class ClipCard : UserControl
{
    private ClipItemViewModel? _observed;

    public ClipCard()
    {
        InitializeComponent();
        Loaded += (_, _) => Attach(DataContext as ClipItemViewModel);
        Unloaded += (_, _) => Attach(null);
        DataContextChanged += (_, e) =>
        {
            if (IsLoaded) Attach(e.NewValue as ClipItemViewModel);
        };
        Card.MouseEnter += (_, _) => UpdateChrome();
        Card.MouseLeave += (_, _) => UpdateChrome();
    }

    private ClipItemViewModel? Item => DataContext as ClipItemViewModel;

    private void Attach(ClipItemViewModel? item)
    {
        if (_observed is not null) _observed.PropertyChanged -= OnItemChanged;
        _observed = item;
        if (item is not null) item.PropertyChanged += OnItemChanged;

        var clips = App.Instance.Clips;
        if (item is null) clips.Hide(this);
        else clips.Show(this, item);
        UpdateChrome();
    }

    private void OnItemChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ClipItemViewModel.IsFavorite)) UpdateChrome();
    }

    private void UpdateChrome()
    {
        var hover = Card.IsMouseOver;
        var favorite = Item?.IsFavorite == true;
        Card.BorderBrush = (System.Windows.Media.Brush)FindResource(hover ? "AccentBrush" : "StrokeBrush");
        Actions.Visibility = hover ? Visibility.Visible : Visibility.Hidden;
        FavoriteButton.Visibility = hover || favorite ? Visibility.Visible : Visibility.Hidden;
        Star.Text = favorite ? "" : "";
        Star.Foreground = favorite ? (System.Windows.Media.Brush)FindResource("AccentTextBrush") : System.Windows.Media.Brushes.White;
    }

    private void OnCardClick(object sender, MouseButtonEventArgs e)
    {
        if (e.Handled || NameBox.IsVisible) return;
        if (Item is { } item) App.Instance.ShowEditor(item.FilePath);
    }

    private void OnNameClick(object sender, MouseButtonEventArgs e)
    {
        if (Item is not { } item) return;
        e.Handled = true;
        NameBox.Text = item.Name;
        NameText.Visibility = Visibility.Hidden;
        NameBox.Visibility = Visibility.Visible;
        NameBox.Focus();
        NameBox.SelectAll();
    }

#if DEBUG
    internal void DebugBeginRename() => OnNameClick(NameText, new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left) { RoutedEvent = MouseLeftButtonUpEvent });
#endif

    private async void OnNameKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            await CommitRenameAsync();
        }
        else if (e.Key == Key.Escape)
        {
            e.Handled = true;
            EndRename();
        }
    }

    private async void OnNameLostFocus(object sender, KeyboardFocusChangedEventArgs e) => await CommitRenameAsync();

    private async Task CommitRenameAsync()
    {
        if (!NameBox.IsVisible || Item is not { } item) return;
        var name = NameBox.Text;
        EndRename();
        await App.Instance.Clips.RenameAsync(item, name);
    }

    private void EndRename()
    {
        NameBox.Visibility = Visibility.Collapsed;
        NameText.Visibility = Visibility.Visible;
    }

    private void OnFavoriteClick(object sender, RoutedEventArgs e)
    {
        if (Item is { } item) App.Instance.Clips.ToggleFavorite(item);
    }

    private async void OnUploadClick(object sender, RoutedEventArgs e)
    {
        if (Item is { } item) await App.Instance.UploadAsync(item, Window.GetWindow(this));
    }

#if DEBUG
    internal void DebugShowActions()
    {
        Actions.Visibility = Visibility.Visible;
        FavoriteButton.Visibility = Visibility.Visible;
    }

    internal Task DebugUploadAsync() => Item is { } item ? App.Instance.UploadAsync(item, Window.GetWindow(this)) : Task.CompletedTask;
#endif

    private void OnShowInFolderClick(object sender, RoutedEventArgs e)
    {
        if (Item is { } item) Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{item.FilePath}\"") { UseShellExecute = true });
    }

    private async void OnDeleteClick(object sender, RoutedEventArgs e)
    {
        if (Item is { } item) await App.Instance.Clips.DeleteAsync(item);
    }
}
