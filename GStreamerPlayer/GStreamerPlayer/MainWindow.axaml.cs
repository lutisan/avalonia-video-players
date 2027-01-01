using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;

namespace GStreamerPlayer;

/// <summary>
/// The main window of the GStreamer player.
/// It handles the file picker and the mouse on the position slider; everything else is in <see cref="MainWindowViewModel"/>.
/// </summary>
public partial class MainWindow : Window
{
    private MainWindowViewModel? ViewModel => DataContext as MainWindowViewModel;

    /// <summary>
    /// Creates the window and its view model, and connects the position slider.
    /// </summary>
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

    /// <summary>
    /// Redraws the picture. The bitmap object stays the same for all frames of a video,
    /// so Avalonia does not notice on its own that its content changed.
    /// </summary>
    private void OnFrameReady(Avalonia.Media.Imaging.WriteableBitmap bitmap)
    {
        Dispatcher.UIThread.Post(() =>
        {
            VideoPlayerImage.InvalidateVisual();
        });
    }

    /// <summary>
    /// The user pressed the mouse button on the slider: pause until the button is released.
    /// </summary>
    private void Slider_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        ViewModel?.StartSeeking();
    }

    /// <summary>
    /// The user released the slider: seek to its position and continue playback if the video was playing.
    /// </summary>
    private void Slider_PointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (ViewModel != null)
        {
            ViewModel.CompleteSeek(PositionSlider.Value);
        }
    }

    /// <summary>
    /// Lets the user choose a video file and opens it.
    /// </summary>
    private async void OpenButton_Click(object? sender, RoutedEventArgs e)
    {
        if (ViewModel == null) return;

        string[] patterns = ["*.mp4", "*.mkv", "*.avi", "*.mov", "*.webm"];
        if (OperatingSystem.IsLinux())
        {
            // Linux file dialogs treat "*.mp4" and "*.MP4" as different patterns. Windows ignores the case.
            patterns = [.. patterns, .. patterns.Select(pattern => pattern.ToUpperInvariant())];
        }

        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Open Video File",
            AllowMultiple = false,
            FileTypeFilter = new[]
            {
                new FilePickerFileType("Video Files")
                {
                    Patterns = patterns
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

    /// <summary>
    /// Stops playback and releases the player when the window is closed.
    /// </summary>
    /// <param name="e">The event data.</param>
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