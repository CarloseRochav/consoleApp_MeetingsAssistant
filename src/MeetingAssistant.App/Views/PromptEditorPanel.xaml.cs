using MeetingAssistant.App.Startup;
using System.ComponentModel;
using MeetingAssistant.App.ViewModels;
using MeetingAssistant.Core.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace MeetingAssistant.App.Views;

public sealed partial class PromptEditorPanel : UserControl
{
    public PromptEditorPanel()
    {
        InitializeComponent();
        DataContext = App.Services.GetRequiredService<PromptEditorViewModel>();
        ViewModel.PropertyChanged += ViewModel_PropertyChanged;
        ViewModel.ConfirmDiscard = ShowDiscardDialogAsync;
        ApplyVisibility();
    }

    public PromptEditorViewModel ViewModel => (PromptEditorViewModel)DataContext;

    public bool HasUnsavedEdits => ViewModel.HasUnsavedEdits;

    /// <summary>Para quien saca al usuario de la página: true si se puede seguir.</summary>
    public Task<bool> ConfirmLeaveAsync() => ViewModel.ConfirmLeaveAsync();

    private void ViewModel_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(PromptEditorViewModel.HasStructuredOutputWarning) or null)
        {
            ApplyVisibility();
        }
    }

    private async void Versions_ItemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is PromptVersionItem item)
        {
            await ViewModel.LoadVersionAsync(item);
        }
    }

    /// <summary>
    /// Ante la duda, no se pierde nada: si el diálogo no se puede mostrar (otro
    /// ContentDialog abierto, panel sin XamlRoot) la respuesta es "seguir
    /// editando".
    /// </summary>
    private async Task<bool> ShowDiscardDialogAsync(string promptName)
    {
        if (XamlRoot is null) return false;

        try
        {
            var dialog = new ContentDialog
            {
                XamlRoot = XamlRoot,
                Title = "Unsaved changes",
                Content = $"Changes to \"{promptName}\" were not saved. If you continue, they are lost.",
                PrimaryButtonText = "Discard changes",
                CloseButtonText = "Keep editing",
                DefaultButton = ContentDialogButton.Close
            };

            return await dialog.ShowAsync() == ContentDialogResult.Primary;
        }
        catch (Exception exception)
        {
            AppLog.Failure("PromptEditorPanel.ShowDiscardDialog", exception);
            return false;
        }
    }

    /// <summary>Mismo criterio que el resto de las páginas: visibilidad en code-behind, sin converters.</summary>
    private void ApplyVisibility()
    {
        StructuredWarning.IsOpen = ViewModel.HasStructuredOutputWarning;
        StructuredWarning.Visibility = ViewModel.HasStructuredOutputWarning ? Visibility.Visible : Visibility.Collapsed;
    }
}
