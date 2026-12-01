using MeetingAssistant.App.Startup;
using MeetingAssistant.Core.Models;
using MeetingAssistant.Core.Services;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace MeetingAssistant.App.Views;

// Los diálogos se arman en código, nunca como recurso de una página: declarado en Page.Resources, un
// ContentDialog oscurece la ventana y no se dibuja (Windows App SDK 2.3.1, reproducido 2026-11-30).

internal static class DialogHost
{
    /// <summary>Sólo puede haber un diálogo abierto: si hay otro, es como cancelar (y queda en el log).</summary>
    public static async Task<bool> ConfirmedAsync(ContentDialog dialog)
    {
        try
        {
            return await dialog.ShowAsync() == ContentDialogResult.Primary;
        }
        catch (Exception exception)
        {
            AppLog.Failure("DialogHost", exception);
            return false;
        }
    }
}

/// <summary>Una pregunta con el botón seguro por defecto.</summary>
internal static class ConfirmDialog
{
    public static Task<bool> ShowAsync(XamlRoot root, ElementTheme theme, string title, string message, string action) =>
        DialogHost.ConfirmedAsync(new ContentDialog
        {
            XamlRoot = root,
            RequestedTheme = theme,
            Title = title,
            Content = new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap },
            PrimaryButtonText = action,
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Close
        });
}

/// <summary>
/// Pide la contraseña de DevLog. Sale del PasswordBox a un arreglo que <see cref="UserLoginService"/>
/// borra con ceros, y la caja se vacía (el string que guarda el propio PasswordBox lo recoge el GC,
/// como en el inicio de sesión).
/// </summary>
internal static class PasswordDialog
{
    public static Task<bool> ShowAsync(XamlRoot root, ElementTheme theme, UserLoginService login)
    {
        var password = new PasswordBox { Header = "DevLog password" };
        var error = new TextBlock { TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed };
        var dialog = new ContentDialog
        {
            XamlRoot = root,
            RequestedTheme = theme,
            Title = "Confirm it is you",
            PrimaryButtonText = "Continue",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            Content = new StackPanel
            {
                Spacing = 12,
                MinWidth = 360,
                Children =
                {
                    new TextBlock
                    {
                        Text = "Shared changes need your login. It is kept in memory only, for up to 15 minutes, and is never saved on this machine.",
                        TextWrapping = TextWrapping.Wrap
                    },
                    password,
                    error
                }
            }
        };

        dialog.Opened += (_, _) => password.Focus(FocusState.Programmatic);
        dialog.Closed += (_, _) => password.Password = string.Empty;
        dialog.PrimaryButtonClick += async (_, args) =>
        {
            ContentDialogButtonClickDeferral deferral = args.GetDeferral();
            // Se cancela hasta saber: una excepción no puede cerrar el diálogo como si hubiera salido bien.
            args.Cancel = true;
            dialog.IsPrimaryButtonEnabled = false;
            char[] typed = password.Password.ToCharArray();
            password.Password = string.Empty;
            try
            {
                UnlockResult result = await login.UnlockAsync(typed);
                args.Cancel = !result.Unlocked;
                error.Text = result.Message;
                error.Visibility = result.Unlocked ? Visibility.Collapsed : Visibility.Visible;
            }
            catch (Exception exception)
            {
                AppLog.Failure("PasswordDialog", exception);
                error.Text = $"Could not check the password: {exception.Message}";
                error.Visibility = Visibility.Visible;
            }
            finally
            {
                Array.Clear(typed);
                dialog.IsPrimaryButtonEnabled = true;
                deferral.Complete();
            }
        };
        return DialogHost.ConfirmedAsync(dialog);
    }
}

internal sealed record PromptTypeInput(string Name, string Description, string Text);

/// <summary>Un tipo de conversación nuevo, o el nombre y la descripción de uno que ya existe.</summary>
internal static class PromptTypeDialog
{
    /// <returns>Null si se canceló.</returns>
    public static async Task<PromptTypeInput?> ShowAsync(XamlRoot root, ElementTheme theme, CatalogPrompt? existing)
    {
        bool creating = existing is null;
        var name = new TextBox { Header = "Name", MaxLength = PromptAdminService.NameMax, Text = existing?.Name ?? string.Empty, PlaceholderText = "For example: Sales call" };
        var description = new TextBox
        {
            Header = "Description (optional)", MaxLength = PromptAdminService.DescriptionMax, Text = existing?.Description ?? string.Empty,
            PlaceholderText = "When to use it", TextWrapping = TextWrapping.Wrap
        };
        var text = new TextBox
        {
            Header = "Instructions for the AI", MaxLength = PromptAdminService.TextMax, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap,
            Height = 200, IsSpellCheckEnabled = false
        };
        ScrollViewer.SetVerticalScrollBarVisibility(text, ScrollBarVisibility.Auto);
        var error = new TextBlock { TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed };
        var body = new StackPanel { Spacing = 12, MinWidth = 440 };
        body.Children.Add(new TextBlock
        {
            Text = creating
                ? "A kind of conversation everyone can pick for their recordings. The AI writes the report in Markdown, following your instructions."
                : "Everyone sees the new name. The text is edited in the Shared tab.",
            TextWrapping = TextWrapping.Wrap
        });
        body.Children.Add(name);
        body.Children.Add(description);
        if (creating) body.Children.Add(text);
        body.Children.Add(error);

        var dialog = new ContentDialog
        {
            XamlRoot = root,
            RequestedTheme = theme,
            Title = creating ? "New conversation type" : "Rename conversation type",
            PrimaryButtonText = creating ? "Create" : "Save",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            Content = new ScrollViewer { Content = body, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled }
        };
        dialog.PrimaryButtonClick += (_, args) =>
        {
            if (PromptAdminService.Validate(name.Text, description.Text, text.Text, creating) is not { } problem) return;
            error.Text = problem;
            error.Visibility = Visibility.Visible;
            args.Cancel = true;
        };
        return await DialogHost.ConfirmedAsync(dialog) ? new PromptTypeInput(name.Text, description.Text, text.Text) : null;
    }
}