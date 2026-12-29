using System;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;

namespace FFmpegPlayer;

public partial class MainWindow : Window
{
    private MainWindowViewModel? ViewModel => DataContext as MainWindowViewModel;

    public MainWindow()
    {
        InitializeComponent();

        var vm = new MainWindowViewModel();
        DataContext = vm;

        // Register custom event handlers for Slider to handle manual seeking correctly
        // Tunnel: the seek must start before the slider changes its value
        PositionSlider.AddHandler(PointerPressedEvent, Slider_PointerPressed, RoutingStrategies.Tunnel, true);
        PositionSlider.AddHandler(PointerReleasedEvent, Slider_PointerReleased, RoutingStrategies.Bubble, true);
    }

    private void Slider_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        ViewModel?.StartSeeking(true);
    }

    private void Slider_PointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        ViewModel?.CompleteSeek();
    }

    private async void OpenButton_Click(object? sender, RoutedEventArgs e)
    {
        if (ViewModel == null) return;

        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Open Video File",
            AllowMultiple = false,
            FileTypeFilter = new[]
            {
                new FilePickerFileType("Video Files")
                {
                    Patterns = new[] { "*.mp4", "*.mkv", "*.avi", "*.mov", "*.webm" }
                }
            }
        });

        if (files.Count > 0)
        {
            var file = files[0];
            var localPath = file.Path.LocalPath;
            ViewModel.OpenFile(localPath);
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        if (ViewModel != null)
        {
            ViewModel.Dispose();
        }
        base.OnClosed(e);
    }
}