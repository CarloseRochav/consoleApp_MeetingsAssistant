using System.ComponentModel;
using MeetingAssistant.App.ViewModels;
using MeetingAssistant.Core.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace MeetingAssistant.App.Views;

/// <summary>El catálogo de prompts y, para un admin, los tipos de conversación.</summary>
public sealed partial class PromptsPage : Page, IConfirmNavigation
{
    private readonly UserLoginService _login;

    /// <summary>Mientras el code-behind acomoda la lista o las pestañas, sus eventos no cuentan.</summary>
    private bool _synchronizing;

    public PromptsPage()
    {
        _synchronizing = true;
        InitializeComponent();
        _login = App.Services.GetRequiredService<UserLoginService>();
        PromptList.ItemsSource = ViewModel.Prompts;
        _synchronizing = false;
        ViewModel.EnsureLogin = EnsureLoginAsync;
        Loaded += async (_, _) =>
        {
            ViewModel.PropertyChanged += ViewModel_PropertyChanged;
            await LoadAsync();
        };
        Unloaded += (_, _) => ViewModel.PropertyChanged -= ViewModel_PropertyChanged;
    }

    private PromptEditorViewModel ViewModel => Editor.ViewModel;

    public bool HasUnsavedChanges => ViewModel.HasUnsavedEdits;

    public Task<bool> ConfirmLeaveAsync() => ViewModel.ConfirmLeaveAsync();

    private Task<bool> EnsureLoginAsync() =>
        _login.IsUnlocked ? Task.FromResult(true) : PasswordDialog.ShowAsync(XamlRoot, ActualTheme, _login);

    private async Task LoadAsync()
    {
        await ViewModel.LoadAsync();
        Apply();
    }

    private void ViewModel_PropertyChanged(object? sender, PropertyChangedEventArgs e) => Apply();

    /// <summary>La visibilidad y la selección, en code-behind como el resto de las páginas.</summary>
    private void Apply()
    {
        static Visibility When(bool show) => show ? Visibility.Visible : Visibility.Collapsed;

        BusyBar.Visibility = When(ViewModel.IsBusy);
        ManageButton.Visibility = When(!ViewModel.IsAdminMode);
        NewTypeButton.Visibility = When(ViewModel.IsAdminMode);
        LayerBar.Visibility = When(ViewModel.IsAdminMode);
        RenameButton.Visibility = When(ViewModel.CanRename);
        ArchiveButton.Visibility = When(ViewModel.CanArchive);
        RestoreButton.Visibility = When(ViewModel.CanRestore);
        RefreshButton.IsEnabled = ManageButton.IsEnabled = NewTypeButton.IsEnabled = LayerBar.IsEnabled = PromptList.IsEnabled = !ViewModel.IsBusy;

        _synchronizing = true;
        try
        {
            PromptList.SelectedItem = ViewModel.Prompts.FirstOrDefault(item =>
                string.Equals(item.Entry.PromptId, ViewModel.SelectedPrompt?.PromptId, StringComparison.OrdinalIgnoreCase));
            LayerBar.SelectedItem = ViewModel.IsSharedLayer ? SharedItem : MineItem;
        }
        finally
        {
            _synchronizing = false;
        }
    }

    private async void PromptList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_synchronizing || PromptList.SelectedItem is not PromptListItem next) return;
        await ViewModel.TrySelectPromptAsync(next.Entry);
        Apply();
    }

    private async void LayerBar_SelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        if (_synchronizing) return;
        await ViewModel.TrySetSharedLayerAsync(sender.SelectedItem == SharedItem);
        Apply();
    }

    private async void Refresh_Click(object sender, RoutedEventArgs e)
    {
        if (await ViewModel.ConfirmLeaveAsync()) await LoadAsync();
    }

    private async void Manage_Click(object sender, RoutedEventArgs e)
    {
        if (!await EnsureLoginAsync()) return;
        await ViewModel.EnterAdminModeAsync();
        Apply();
    }

    private async void NewType_Click(object sender, RoutedEventArgs e)
    {
        if (!await ViewModel.ConfirmLeaveAsync()) return;
        if (await PromptTypeDialog.ShowAsync(XamlRoot, ActualTheme, null) is { } type)
        {
            await ViewModel.CreateTypeAsync(type.Name, type.Description, type.Text);
        }
    }

    private async void Rename_Click(object sender, RoutedEventArgs e)
    {
        if (ViewModel.SelectedPrompt is not { } prompt || !await ViewModel.ConfirmLeaveAsync()) return;
        if (await PromptTypeDialog.ShowAsync(XamlRoot, ActualTheme, prompt.Catalog) is { } type)
        {
            await ViewModel.RenameTypeAsync(type.Name, type.Description);
        }
    }

    private async void Archive_Click(object sender, RoutedEventArgs e)
    {
        if (ViewModel.SelectedPrompt is not { } prompt || !await ViewModel.ConfirmLeaveAsync()) return;
        if (await ConfirmDialog.ShowAsync(XamlRoot, ActualTheme, "Archive this type?",
                $"Nobody will be able to pick \"{prompt.DisplayName}\". Its reports stay, and you can restore it later.", "Archive"))
        {
            await ViewModel.ArchiveTypeAsync();
        }
    }

    private async void Restore_Click(object sender, RoutedEventArgs e) => await ViewModel.RestoreTypeAsync();
}