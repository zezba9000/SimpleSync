using System;
using System.Diagnostics;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using SimpleSync.ViewModels;
using SimpleUpdate.Integrations;

namespace SimpleSync;

public partial class MainWindow : Window
{
    private readonly MainWindowViewModel _model = new();
    private bool _closeStarted, _released;

    public MainWindow()
    {
        InitializeComponent();
        DataContext = _model;
        Title += $" v{typeof(MainWindow).Assembly.GetName().Version!.ToString(3)}";
        UpdateButton.Attach(this, Updates, "Restarting SimpleSync closes the active mesh session and interrupts any sync in progress. Let the current sync finish before installing.");
    }

    protected override async void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        if (!Design.IsDesignMode) await _model.InitializeAsync();
    }

    private async Task<string?> PickFolderAsync(string title)
    {
        if (!StorageProvider.CanPickFolder)
            throw new NotSupportedException("A local folder picker is unavailable on this device.");
        var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = title,
            AllowMultiple = false
        });
        if (folders.Count == 0) return null;
        using var folder = folders[0];
        return folder.TryGetLocalPath()
            ?? throw new InvalidOperationException("Choose a folder on the local filesystem.");
    }

    private async void HostClicked(object? sender, RoutedEventArgs e)
        => await _model.HostAsync(() => PickFolderAsync("Choose a folder to host"));

    private async void JoinClicked(object? sender, RoutedEventArgs e)
        => await _model.JoinAsync(() => PickFolderAsync("Choose the local folder to sync"));

    private async void ReopenClicked(object? sender, RoutedEventArgs e) => await _model.ReopenAsync();
    private void CancelDeleteClicked(object? sender, RoutedEventArgs e) => DeleteMeshButton.Flyout?.Hide();

    private async void DeleteSavedClicked(object? sender, RoutedEventArgs e)
    {
        DeleteMeshButton.Flyout?.Hide();
        await _model.DeleteSavedAsync();
    }

    private async void HostSavedClicked(object? sender, RoutedEventArgs e) => await _model.HostSavedAsync();
    private async void JoinSavedClicked(object? sender, RoutedEventArgs e) => await _model.JoinSavedAsync();
    private async void RefreshClicked(object? sender, RoutedEventArgs e) => await _model.ReloadAsync();
    private async void StopClicked(object? sender, RoutedEventArgs e) => await _model.StopAsync();
    private async void SyncClicked(object? sender, RoutedEventArgs e) => await _model.SyncAsync();

    private async void AutoSyncClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is not CheckBox box || box.IsChecked is not bool enabled) return;
        // Click has already toggled the box. Show only the manager-confirmed value,
        // even if the request fails without a state change.
        box.SetCurrentValue(CheckBox.IsCheckedProperty, _model.AutoSyncEnabled);
        await _model.SetAutoSyncAsync(enabled);
    }

    private async void UseGitIgnoreClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is not CheckBox box || box.IsChecked is not bool enabled) return;
        box.SetCurrentValue(CheckBox.IsCheckedProperty, _model.UseGitIgnore);
        await _model.SetFiltersAsync(useGitIgnore: enabled);
    }

    private async void IgnoreHiddenClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is not CheckBox box || box.IsChecked is not bool enabled) return;
        box.SetCurrentValue(CheckBox.IsCheckedProperty, _model.IgnoreHidden);
        await _model.SetFiltersAsync(ignoreHidden: enabled);
    }

    private async void IncludeGitDirectoryClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is not CheckBox box || box.IsChecked is not bool enabled) return;
        box.SetCurrentValue(CheckBox.IsCheckedProperty, _model.IncludeGitDirectory);
        await _model.SetFiltersAsync(includeGitDirectory: enabled);
    }

    private async void CopyClicked(object? sender, RoutedEventArgs e)
    {
        if (!_model.CanCopy) return;
        try
        {
            var clipboard = Clipboard ?? throw new NotSupportedException("Clipboard unavailable. Select the address and copy it manually.");
            await clipboard.SetTextAsync(_model.Endpoint);
        }
        catch (Exception ex) { _model.ShowError(ex.Message); }
    }

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        base.OnClosing(e);
        if (e.Cancel || _released) return;
        // Keep the desktop dispatcher alive until sockets and port mappings are released.
        e.Cancel = true;
        if (_closeStarted) return;
        _closeStarted = true;
        _ = ReleaseAndCloseAsync();
    }

    private async Task ReleaseAndCloseAsync()
    {
        await ReleaseAsync();
        _released = true;
        // Disposal may complete synchronously: finish the first Closing event before retrying.
        Dispatcher.UIThread.Post(Close);
    }

    protected override async void OnClosed(EventArgs e)
    {
        base.OnClosed(e);
        if (!_closeStarted) await ReleaseAsync();
    }

    private async Task ReleaseAsync()
    {
        try { await _model.DisposeAsync(); }
        catch (Exception ex) { Trace.TraceError("Mesh cleanup failed: {0}", ex); }
    }
}
