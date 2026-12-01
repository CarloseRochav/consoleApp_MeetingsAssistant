using System.ComponentModel;
using MeetingAssistant.App.ViewModels;
using MeetingAssistant.Core.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace MeetingAssistant.App.Views;

public sealed partial class VideosPage : Page
{
    private long? _shownVideo;

    public VideosPage()
    {
        InitializeComponent();
        DataContext = App.Services.GetRequiredService<VideosViewModel>();
        Loaded += VideosPage_Loaded;
        Unloaded += VideosPage_Unloaded;
    }

    private VideosViewModel ViewModel => (VideosViewModel)DataContext;

    private async void VideosPage_Loaded(object sender, RoutedEventArgs e)
    {
        ViewModel.PropertyChanged += ViewModel_PropertyChanged;
        await ViewModel.RefreshCommand.ExecuteAsync(null);
        Apply();
    }

    private void VideosPage_Unloaded(object sender, RoutedEventArgs e)
    {
        ViewModel.PropertyChanged -= ViewModel_PropertyChanged;
        Player.Close();
    }

    private void ViewModel_PropertyChanged(object? sender, PropertyChangedEventArgs e) => Apply();

    private void Apply()
    {
        static Visibility When(bool show) => show ? Visibility.Visible : Visibility.Collapsed;

        LoadingBar.Visibility = When(ViewModel.IsLoading);
        EmptyStatePanel.Visibility = When(ViewModel.IsEmpty);
        DetailPanel.Visibility = When(ViewModel.SelectedVideo is not null);
        UploadingLabel.Visibility = When(ViewModel.UploadingText is not null);
        DeleteButton.IsEnabled = ViewModel.CanDelete;
        UsageBar.ShowPaused = ViewModel.UsageWarning;

        // El reproductor sigue a la selección, y sólo cuando de verdad cambia el video que se puede ver.
        long? watchable = ViewModel.SelectedVideo is { Video: { IsReady: true } video } ? video.IdVideo : null;
        Player.Visibility = When(watchable is not null);
        if (watchable == _shownVideo) return;
        _shownVideo = watchable;
        if (watchable is { } idVideo) Player.Open(idVideo, ViewModel.SelectedVideo!.Video.HasThumbs);
        else Player.Close();
    }

    private async void Delete_Click(object sender, RoutedEventArgs e)
    {
        if (ViewModel.SelectedVideo is not { } item) return;
        if (!await ConfirmDialog.ShowAsync(XamlRoot, ActualTheme, "Delete this video?",
                $"\"{item.Title}\" ({VideoText.Bytes(item.Video.Bytes)}) is removed from the cloud. This cannot be undone.", "Delete"))
        {
            return;
        }

        await ViewModel.DeleteAsync(item);
    }
}
