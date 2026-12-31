using System;
using System.Linq;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;

namespace FFmpegPlayer;

/// <summary>
/// The main window of the FFmpeg and NAudio player.
/// It handles the file picker and the mouse on the position slider; everything else is in <see cref="MainWindowViewModel"/>.
/// </summary>
public partial class MainWindow : Window
{
    private MainWindowViewModel? ViewModel => DataContext as MainWindowViewModel;
    // True while the window waits for the next call of OnBeforeDrawing
    private bool _isDrawingRequested;

    /// <summary>
    /// Creates the window and its view model, and connects the position slider.
    /// </summary>
    public MainWindow()
    {
        InitializeComponent();

        var vm = new MainWindowViewModel();
        DataContext = vm;
        vm.PropertyChanged += (s, e) =>
        {
            if (e.PropertyName == nameof(MainWindowViewModel.IsPlaying)) RequestDrawing();
        };

        // Register custom event handlers for Slider to handle manual seeking correctly
        // Tunnel: the seek must start before the slider changes its value
        PositionSlider.AddHandler(PointerPressedEvent, Slider_PointerPressed, RoutingStrategies.Tunnel, true);
        PositionSlider.AddHandler(PointerReleasedEvent, Slider_PointerReleased, RoutingStrategies.Bubble, true);
    }

    /// <summary>
    /// Asks for a call of <see cref="OnBeforeDrawing"/> while the video is playing.
    /// </summary>
    private void RequestDrawing()
    {
        if (_isDrawingRequested || ViewModel?.IsPlaying != true) return;
        _isDrawingRequested = true;
        RequestAnimationFrame(OnBeforeDrawing);
    }

    /// <summary>
    /// Avalonia is about to draw the window: show the next picture and ask for the next call.
    /// </summary>
    private void OnBeforeDrawing(TimeSpan time)
    {
        _isDrawingRequested = false;
        ViewModel?.UpdateBeforeDrawing();
        RequestDrawing();
    }

    /// <summary>
    /// The user pressed the mouse button on the slider: pause until the button is released.
    /// </summary>
    private void Slider_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        ViewModel?.StartSeeking(true);
    }

    /// <summary>
    /// The user released the slider: finish the seek and continue playback if the video was playing.
    /// </summary>
    private void Slider_PointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        ViewModel?.CompleteSeek();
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
            ViewModel.Dispose();
        }
        base.OnClosed(e);
    }
}