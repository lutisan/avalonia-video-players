using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;

namespace GStreamerPlayer;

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

        // Subscribe to FrameReady to force Image control redraw in Avalonia
        vm.Engine.FrameReady += OnFrameReady;
    }

    private void OnFrameReady(Avalonia.Media.Imaging.WriteableBitmap bitmap)
    {
        Dispatcher.UIThread.Post(() =>
        {
            VideoPlayerImage.InvalidateVisual();
        });
    }

    private void Slider_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        ViewModel?.StartSeeking();
    }

    private void Slider_PointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (ViewModel != null)
        {
            ViewModel.CompleteSeek(PositionSlider.Value);
        }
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
            ViewModel.Engine.FrameReady -= OnFrameReady;
            ViewModel.Dispose();
        }
        base.OnClosed(e);
    }
}