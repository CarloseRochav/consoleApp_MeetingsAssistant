using MeetingAssistant.App.Startup;
using MeetingAssistant.Core.Abstractions;
using MeetingAssistant.Core.Models;
using MeetingAssistant.Core.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Graphics.Imaging;
using Windows.Media.Core;
using Windows.Media.Playback;
using Windows.Storage.Streams;

namespace MeetingAssistant.App.Views;

/// <summary>
/// El reproductor de un video de la nube. Pide el enlace (15 minutos, una credencial: sólo va al
/// reproductor, nunca al log), lo renueva un minuto antes de vencer sin perder la posición, y muestra
/// la miniatura del punto bajo el cursor si el video tiene hoja. Nada se guarda en disco.
/// </summary>
public sealed partial class VideoPlayer : UserControl
{
    /// <summary>El límite del servidor para una hoja (Videos:MaxThumbsBytes).</summary>
    private const int MaxSheetBytes = 32 << 20;

    private const int MaxCachedFrames = 120;

    private readonly VideoLibraryService _videos;
    private readonly ISignedDownloader _downloader;
    private readonly DispatcherQueueTimer _positionTimer;
    private readonly DispatcherQueueTimer _renewTimer;

    /// <summary>Sube con cada video abierto o cerrado: lo que vuelve tarde de uno anterior se descarta.</summary>
    private int _generation;
    private long _idVideo;
    private MediaPlayer? _player;
    private DateTimeOffset _linkExpires;
    private DateTimeOffset _lastRenewal;
    private TimeSpan? _resumeAt;
    private bool _resumePlaying;
    private bool _renewing;
    private bool _ended;

    private bool _dragging;
    private bool _settingTimeline;

    private IRandomAccessStream? _sheetStream;
    private BitmapDecoder? _sheet;
    private VideoThumbGrid? _grid;
    private readonly Dictionary<int, SoftwareBitmapSource> _frames = [];
    private int _wantedFrame = -1;
    private int _shownFrame = -1;
    private bool _decoding;

    public VideoPlayer()
    {
        InitializeComponent();
        _videos = App.Services.GetRequiredService<VideoLibraryService>();
        _downloader = App.Services.GetRequiredService<ISignedDownloader>();

        _positionTimer = DispatcherQueue.CreateTimer();
        _positionTimer.Interval = TimeSpan.FromMilliseconds(250);
        _positionTimer.Tick += (_, _) => ShowPosition();
        _renewTimer = DispatcherQueue.CreateTimer();
        _renewTimer.IsRepeating = false;
        _renewTimer.Tick += async (_, _) => await LoadLinkAsync(keepPosition: true);

        // El Slider marca los eventos del puntero como atendidos: sin esto no llegan.
        Timeline.AddHandler(PointerPressedEvent, new PointerEventHandler(Timeline_PointerPressed), true);
        Timeline.AddHandler(PointerReleasedEvent, new PointerEventHandler(Timeline_PointerReleased), true);
        Timeline.AddHandler(PointerCaptureLostEvent, new PointerEventHandler(Timeline_PointerReleased), true);
        Timeline.AddHandler(PointerMovedEvent, new PointerEventHandler(Timeline_PointerMoved), true);
        Timeline.PointerExited += (_, _) => HidePreview();
        Media.RegisterPropertyChangedCallback(MediaPlayerElement.IsFullWindowProperty, (_, _) =>
            Media.AreTransportControlsEnabled = Media.IsFullWindow);
    }

    public void Open(long idVideo, bool hasThumbs)
    {
        Close();
        _idVideo = idVideo;
        int generation = _generation;

        var player = new MediaPlayer { AutoPlay = false, Volume = VolumeSlider.Value / 100 };
        // Los eventos del reproductor llegan en otro hilo.
        player.MediaOpened += (_, _) => DispatcherQueue.TryEnqueue(() => OnOpened(generation));
        player.MediaFailed += (_, args) => DispatcherQueue.TryEnqueue(() => OnFailed(generation, args.Error));
        player.MediaEnded += (_, _) => DispatcherQueue.TryEnqueue(() =>
        {
            if (generation == _generation) _ended = true;
        });
        _player = player;
        Media.SetMediaPlayer(player);
        _ = LoadLinkAsync(keepPosition: false);
        if (hasThumbs) _ = LoadThumbsAsync(generation);
    }

    /// <summary>Para el video y suelta todo. Se puede llamar más de una vez.</summary>
    public void Close()
    {
        _generation++;
        _positionTimer.Stop();
        _renewTimer.Stop();
        if (Media.IsFullWindow) Media.IsFullWindow = false;
        Media.SetMediaPlayer(null);
        MediaPlayer? player = _player;
        _player = null;
        if (player is not null)
        {
            player.Pause();
            (player.Source as MediaSource)?.Dispose();
            player.Source = null;
            player.Dispose();
        }

        _sheet = null;
        _grid = null;
        _sheetStream?.Dispose();
        _sheetStream = null;
        PreviewImage.Source = null;
        foreach (SoftwareBitmapSource frame in _frames.Values) frame.Dispose();
        _frames.Clear();
        _wantedFrame = _shownFrame = -1;
        _resumeAt = null;
        _resumePlaying = false;
        _renewing = false;
        _dragging = false;
        _ended = false;
        _lastRenewal = default;
        HidePreview();
        SetEnabled(false);
        Busy.IsActive = false;
        RetryButton.Visibility = Visibility.Collapsed;
        MessageText.Text = string.Empty;
        SetTimeline(0, 1);
        TimeText.Text = "0:00 / 0:00";
        PlayIcon.Glyph = "";
    }

    // ------------------------------------------------------------------ enlace

    private async Task LoadLinkAsync(bool keepPosition)
    {
        if (_renewing || _player is not { } player) return;
        int generation = _generation;
        _renewing = true;
        _renewTimer.Stop();
        Busy.IsActive = true;
        RetryButton.Visibility = Visibility.Collapsed;
        MessageText.Text = string.Empty;
        _lastRenewal = DateTimeOffset.UtcNow;
        try
        {
            VideoLink? link = await _videos.GetLinkAsync(_idVideo);
            if (generation != _generation) return;
            if (link is null)
            {
                player.Pause();
                SetEnabled(false);
                Stop("This video is no longer available.", retry: false);
                return;
            }

            // La posición se lee ahora y no antes de pedir: mientras tanto el video siguió.
            if (keepPosition && _resumeAt is null)
            {
                _resumeAt = player.PlaybackSession.Position;
                _resumePlaying = IsPlaying(player);
            }

            _linkExpires = link.ExpiresAt;
            var previous = player.Source as MediaSource;
            player.Source = MediaSource.CreateFromUri(new Uri(link.Url));
            previous?.Dispose();
            _renewTimer.Interval = MediaLinkSchedule.RenewIn(link.ExpiresAt, DateTimeOffset.UtcNow);
            _renewTimer.Start();
        }
        catch (Exception exception)
        {
            if (generation != _generation) return;
            AppLog.Failure("VideoPlayer.Link", exception);
            string why = exception is ApiException api ? api.Error.Describe() : exception.Message;

            // Si lo que suena sigue con su enlace, un fallo al renovar no lo corta: se intenta otra vez.
            if (keepPosition && !MediaLinkSchedule.IsStale(_linkExpires, DateTimeOffset.UtcNow) && player.Source is not null && _resumeAt is null)
            {
                Busy.IsActive = false;
                _renewTimer.Interval = TimeSpan.FromSeconds(15);
                _renewTimer.Start();
                return;
            }

            Stop($"Could not get the video. {why}", retry: true);
        }
        finally
        {
            if (generation == _generation) _renewing = false;
        }
    }

    private void Stop(string message, bool retry)
    {
        Busy.IsActive = false;
        MessageText.Text = message;
        RetryButton.Visibility = retry ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnOpened(int generation)
    {
        if (generation != _generation || _player is not { } player) return;
        Busy.IsActive = false;
        MessageText.Text = string.Empty;
        TimeSpan duration = player.PlaybackSession.NaturalDuration;
        SetTimeline(0, Math.Max(1, duration.TotalSeconds));
        SetEnabled(true);
        if (_resumeAt is { } position)
        {
            _resumeAt = null;
            player.PlaybackSession.Position = position;
            if (_resumePlaying) player.Play();
        }

        _positionTimer.Start();
        ShowPosition();
    }

    private void OnFailed(int generation, MediaPlayerError error)
    {
        if (generation != _generation || _player is not { } player) return;

        // Sólo el tipo: el texto del error puede traer el enlace.
        AppLog.Diagnostic($"Video: el reproductor falló ({error}).");
        _resumeAt ??= TimeSpan.FromSeconds(Timeline.Value);
        _resumePlaying |= IsPlaying(player);
        if (MediaLinkSchedule.MayRenewAfterError(_lastRenewal, DateTimeOffset.UtcNow))
        {
            _ = LoadLinkAsync(keepPosition: true);
            return;
        }

        Stop(error == MediaPlayerError.NetworkError ? "The connection to the video was lost." : "This video cannot be played.", retry: true);
    }

    private async void Retry_Click(object sender, RoutedEventArgs e) => await LoadLinkAsync(keepPosition: true);

    // ------------------------------------------------------------------ controles

    private static bool IsPlaying(MediaPlayer player) =>
        player.PlaybackSession.PlaybackState is MediaPlaybackState.Playing or MediaPlaybackState.Buffering or MediaPlaybackState.Opening;

    private async void Play_Click(object sender, RoutedEventArgs e)
    {
        if (_player is not { } player) return;
        if (IsPlaying(player))
        {
            player.Pause();
            return;
        }

        if (_ended)
        {
            _ended = false;
            player.PlaybackSession.Position = TimeSpan.Zero;
        }

        // De vuelta de una suspensión con el enlace vencido: uno nuevo antes de que falle.
        if (MediaLinkSchedule.IsStale(_linkExpires, DateTimeOffset.UtcNow))
        {
            _resumeAt = player.PlaybackSession.Position;
            _resumePlaying = true;
            await LoadLinkAsync(keepPosition: true);
            return;
        }

        player.Play();
    }

    private void Back_Click(object sender, RoutedEventArgs e) => Seek(Timeline.Value - 10);

    private void Forward_Click(object sender, RoutedEventArgs e) => Seek(Timeline.Value + 10);

    private void Seek(double seconds)
    {
        if (_player is not { } player) return;
        double target = Math.Clamp(seconds, 0, Timeline.Maximum);
        _ended = false;
        player.PlaybackSession.Position = TimeSpan.FromSeconds(target);
        SetTimeline(target, Timeline.Maximum);
        ShowTime(target);
    }

    private void Volume_ValueChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (_player is { } player) player.Volume = e.NewValue / 100;
    }

    private void Full_Click(object sender, RoutedEventArgs e) => Media.IsFullWindow = true;

    private void SetEnabled(bool enabled) =>
        Timeline.IsEnabled = PlayButton.IsEnabled = BackButton.IsEnabled = ForwardButton.IsEnabled = FullButton.IsEnabled = enabled;

    private void SetTimeline(double value, double maximum)
    {
        _settingTimeline = true;
        Timeline.Maximum = maximum;
        Timeline.Value = value;
        _settingTimeline = false;
    }

    private void ShowPosition()
    {
        if (_player is not { } player) return;
        PlayIcon.Glyph = IsPlaying(player) ? "" : "";

        // Mientras se arrastra, o mientras se cambia el enlace, la barra es del usuario.
        if (_dragging || _resumeAt is not null || _renewing) return;
        double seconds = player.PlaybackSession.Position.TotalSeconds;
        SetTimeline(Math.Min(seconds, Timeline.Maximum), Timeline.Maximum);
        ShowTime(seconds);
    }

    private void ShowTime(double seconds) =>
        TimeText.Text = $"{VideoText.Duration(TimeSpan.FromSeconds(seconds))} / {VideoText.Duration(TimeSpan.FromSeconds(Timeline.Maximum))}";

    // ------------------------------------------------------------------ línea de tiempo

    private void Timeline_PointerPressed(object sender, PointerRoutedEventArgs e) => _dragging = true;

    private void Timeline_PointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (!_dragging) return;
        _dragging = false;
        Seek(Timeline.Value);
        if (e.Pointer.PointerDeviceType != Microsoft.UI.Input.PointerDeviceType.Mouse) HidePreview();
    }

    private void Timeline_ValueChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (_settingTimeline) return;
        if (_dragging) ShowTime(e.NewValue);
        else Seek(e.NewValue); // el teclado
    }

    private void Timeline_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!Timeline.IsEnabled || Timeline.ActualWidth <= 0) return;
        double x = Math.Clamp(e.GetCurrentPoint(Timeline).Position.X, 0, Timeline.ActualWidth);
        double seconds = _dragging ? Timeline.Value : x / Timeline.ActualWidth * Timeline.Maximum;
        PreviewTime.Text = VideoText.Duration(TimeSpan.FromSeconds(seconds));
        Preview.Visibility = Visibility.Visible;
        double width = Preview.ActualWidth > 0 ? Preview.ActualWidth : 168;
        PreviewOffset.X = Math.Clamp(x - width / 2, 0, Math.Max(0, Timeline.ActualWidth - width));
        if (_grid is { } grid)
        {
            _wantedFrame = grid.IndexAt(TimeSpan.FromSeconds(seconds));
            _ = ShowWantedFrameAsync();
        }
    }

    private void HidePreview() => Preview.Visibility = Visibility.Collapsed;

    // ------------------------------------------------------------------ miniaturas

    private async Task LoadThumbsAsync(int generation)
    {
        InMemoryRandomAccessStream? stream = null;
        try
        {
            VideoThumbsLink? link = await _videos.GetThumbsAsync(_idVideo);
            if (generation != _generation || link is null || VideoThumbGrid.From(link) is not { } grid) return;
            byte[]? bytes = await _downloader.DownloadAsync(link.Url, MaxSheetBytes);
            if (generation != _generation || bytes is null) return;

            stream = new InMemoryRandomAccessStream();
            using (var writer = new DataWriter(stream.GetOutputStreamAt(0)))
            {
                writer.WriteBytes(bytes);
                await writer.StoreAsync();
            }

            BitmapDecoder decoder = await BitmapDecoder.CreateAsync(stream);
            (int lastX, int lastY) = grid.OriginOf(grid.Count - 1);
            int right = Math.Min(grid.Columns, grid.Count) * grid.FrameWidth;
            if (generation != _generation || lastX < 0 || right > decoder.PixelWidth || lastY + grid.FrameHeight > decoder.PixelHeight) return;

            _sheetStream = stream;
            stream = null;
            _sheet = decoder;
            _grid = grid;
        }
        catch (Exception exception)
        {
            // La barra funciona sin miniaturas. Sólo el tipo: el texto podría traer el enlace.
            AppLog.Diagnostic($"Video: sin miniaturas ({exception.GetType().Name}).");
        }
        finally
        {
            stream?.Dispose();
        }
    }

    /// <summary>Una decodificación a la vez; al terminar, la del último punto pedido.</summary>
    private async Task ShowWantedFrameAsync()
    {
        if (_decoding) return;
        _decoding = true;
        int generation = _generation;
        try
        {
            while (generation == _generation && _wantedFrame >= 0 && _wantedFrame != _shownFrame && _sheet is { } sheet && _grid is { } grid)
            {
                int index = _wantedFrame;
                if (!_frames.TryGetValue(index, out SoftwareBitmapSource? source))
                {
                    (int x, int y) = grid.OriginOf(index);
                    var transform = new BitmapTransform
                    {
                        Bounds = new BitmapBounds { X = (uint)x, Y = (uint)y, Width = (uint)grid.FrameWidth, Height = (uint)grid.FrameHeight }
                    };
                    using SoftwareBitmap bitmap = await sheet.GetSoftwareBitmapAsync(
                        BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied, transform,
                        ExifOrientationMode.IgnoreExifOrientation, ColorManagementMode.DoNotColorManage);
                    if (generation != _generation) return;
                    source = new SoftwareBitmapSource();
                    await source.SetBitmapAsync(bitmap);
                    if (generation != _generation)
                    {
                        source.Dispose();
                        return;
                    }

                    if (_frames.Count >= MaxCachedFrames)
                    {
                        int old = _frames.Keys.First(key => key != _shownFrame);
                        _frames.Remove(old, out SoftwareBitmapSource? dropped);
                        dropped?.Dispose();
                    }

                    _frames[index] = source;
                }

                PreviewImage.Source = source;
                _shownFrame = index;
            }
        }
        catch (Exception exception)
        {
            AppLog.Diagnostic($"Video: no se pudo cortar una miniatura ({exception.GetType().Name}).");
            if (generation == _generation)
            {
                _grid = null;
                PreviewImage.Source = null;
            }
        }
        finally
        {
            _decoding = false;
        }
    }
}
