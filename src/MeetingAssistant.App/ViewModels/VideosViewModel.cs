using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MeetingAssistant.App.Startup;
using MeetingAssistant.Core.Models;
using MeetingAssistant.Core.Services;

namespace MeetingAssistant.App.ViewModels;

/// <summary>Una fila del listado de videos.</summary>
public sealed class VideoListItem(VideoRow video)
{
    public VideoRow Video { get; } = video;

    public string Title => VideoText.Title(Video);

    public string Subtitle
    {
        get
        {
            var parts = new List<string> { Video.When.ToLocalTime().ToString("MMM d, yyyy, HH:mm", SessionListItem.DisplayCulture) };
            if (Video.DurationSeconds is { } seconds) parts.Add(VideoText.Duration(TimeSpan.FromSeconds(seconds)));
            if (!string.IsNullOrWhiteSpace(Video.Quality)) parts.Add(Video.Quality.Trim());
            parts.Add(VideoText.Bytes(Video.Bytes));
            if (!Video.IsReady) parts.Add("uploading from the phone");
            return string.Join(" · ", parts);
        }
    }

    public override string ToString() => $"{Title}. {Subtitle}";
}

/// <summary>Los videos del teléfono: el espacio que ocupan, la lista y el borrado. El reproductor es de la página.</summary>
public partial class VideosViewModel(VideoLibraryService videos) : ObservableObject
{
    private bool _loaded;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsEmpty))]
    [NotifyPropertyChangedFor(nameof(CanDelete))]
    private bool isLoading;

    [ObservableProperty]
    private string? statusMessage;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsEmpty))]
    private string? errorDetails;

    [ObservableProperty]
    private double usedPercent;

    [ObservableProperty]
    private string? usageText;

    [ObservableProperty]
    private bool usageWarning;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanDelete))]
    [NotifyPropertyChangedFor(nameof(UploadingText))]
    private VideoListItem? selectedVideo;

    public ObservableCollection<VideoListItem> Videos { get; } = [];

    public bool IsEmpty => _loaded && !IsLoading && string.IsNullOrEmpty(ErrorDetails) && Videos.Count == 0;

    public bool CanDelete => SelectedVideo is not null && !IsLoading;

    /// <summary>Null si ya se puede ver.</summary>
    public string? UploadingText => SelectedVideo is { Video.IsReady: false } item
        ? "The phone is still uploading this video (it uploads on Wi-Fi only). Its current link expires " +
          item.Video.UploadExpiresAt.ToLocalTime().ToString("MMM d, HH:mm", SessionListItem.DisplayCulture) + "."
        : null;

    [RelayCommand]
    private async Task RefreshAsync()
    {
        IsLoading = true;
        ErrorDetails = null;
        StatusMessage = "Loading videos...";
        long? selected = SelectedVideo?.Video.IdVideo;
        try
        {
            VideoLibrary library = await videos.LoadAsync();
            _loaded = true;

            // Si nada cambió, la lista no se toca: rearmarla cortaría el video que se está viendo.
            if (!Videos.Select(item => item.Video).SequenceEqual(library.Videos))
            {
                Videos.Clear();
                foreach (VideoRow video in library.Videos) Videos.Add(new VideoListItem(video));
                SelectedVideo = Videos.FirstOrDefault(item => item.Video.IdVideo == selected);
            }

            ShowUsage(library.Usage);
            StatusMessage = Videos.Count switch
            {
                0 => null,
                1 => "1 video.",
                VideoLibraryService.ListLimit => $"The {VideoLibraryService.ListLimit} most recent videos.",
                _ => $"{Videos.Count} videos."
            };
        }
        catch (Exception exception)
        {
            AppLog.Failure("VideosViewModel.Refresh", exception);
            StatusMessage = "Could not read the videos from the server. " + Describe(exception);
            ErrorDetails = exception.ToString();
        }
        finally
        {
            IsLoading = false;
            OnPropertyChanged(nameof(IsEmpty));
        }
    }

    /// <summary>Quien llama ya preguntó: el borrado no se puede deshacer.</summary>
    public async Task DeleteAsync(VideoListItem item)
    {
        IsLoading = true;
        ErrorDetails = null;
        try
        {
            await videos.DeleteAsync(item.Video.IdVideo);
        }
        catch (Exception exception)
        {
            AppLog.Failure("VideosViewModel.Delete", exception);
            StatusMessage = "Could not delete the video. " + Describe(exception);
            ErrorDetails = exception.ToString();
            return;
        }
        finally
        {
            IsLoading = false;
        }

        SelectedVideo = null;
        await RefreshAsync();
        if (ErrorDetails is null) StatusMessage = $"\"{item.Title}\" was deleted.";
    }

    private void ShowUsage(VideoUsage usage)
    {
        UsedPercent = usage.QuotaBytes <= 0 ? 100 : Math.Clamp(usage.UsedBytes * 100.0 / usage.QuotaBytes, 0, 100);
        UsageWarning = usage.Warn;
        UsageText = $"{VideoText.Bytes(usage.UsedBytes)} of {VideoText.Bytes(usage.QuotaBytes)} used" +
            (usage.ReservedBytes > 0 ? $" · {VideoText.Bytes(usage.ReservedBytes)} held for uploads in progress" : string.Empty) +
            $" · {VideoText.Bytes(usage.FreeBytes)} free" +
            (usage.HasOwnQuota ? " · limit set by an admin" : string.Empty) +
            (usage.Warn ? ". Almost full: delete videos you no longer need, or new uploads will be refused." : string.Empty);
    }

    private static string Describe(Exception exception) => exception is ApiException api ? api.Error.Describe() : exception.Message;
}
