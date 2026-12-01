using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MeetingAssistant.App.Startup;
using MeetingAssistant.Core.Models;
using MeetingAssistant.Core.Services;

namespace MeetingAssistant.App.ViewModels;

/// <summary>Una fila de la lista de versiones: el original del catálogo o una edición.</summary>
public sealed class PromptVersionItem
{
    public PromptVersionItem(string title, string subtitle, string? text)
    {
        Title = title;
        Subtitle = subtitle;
        Text = text;
    }

    public string Title { get; }

    public string Subtitle { get; }

    /// <summary>El texto de esa versión; null en una vuelta al original (no hay texto que cargar).</summary>
    public string? Text { get; }

    public override string ToString() => $"{Title}. {Subtitle}";
}

/// <summary>Un prompt en la lista de la página Prompts.</summary>
public sealed class PromptListItem(PromptEntry entry, bool sharedLayer)
{
    public PromptEntry Entry { get; } = entry;

    public string Title => Entry.DisplayName;

    public string Subtitle => string.Join(" · ", new[]
    {
        Entry.Catalog.IsCustom ? "Conversation type" : "Built-in",
        Entry.InEffect switch
        {
            null => "original text",
            { IsMine: true } row => $"your version {row.Version}",
            { } row => $"shared version {row.Version}"
        },
        sharedLayer ? "everyone" : null,
        Entry.Catalog.IsArchived ? "archived" : null
    }.Where(part => part is not null));

    public override string ToString() => $"{Title}. {Subtitle}";
}

/// <summary>
/// La página Prompts: el catálogo (los del código y los tipos de conversación) y sus ediciones. Mi
/// capa se escribe con el token del dispositivo y vale sólo para mí; un admin que da su contraseña ve
/// también los archivados, la capa compartida y administra los tipos (decisión del dueño, 2026-11-30).
/// Guardar crea una versión nueva; "volver al original" escribe una vuelta al texto del catálogo.
/// </summary>
public partial class PromptEditorViewModel(PromptLibraryService library, PromptAdminService admin, UserLoginService login) : ObservableObject
{
    /// <summary>La página edita la capa compartida (vale para todos los que no tienen una versión propia).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DirtyHint))]
    private bool isSharedLayer;

    /// <summary>Un admin dio su contraseña en esta visita. El login en sí vence solo; cada acción lo vuelve a pedir.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanRename))]
    [NotifyPropertyChangedFor(nameof(CanArchive))]
    [NotifyPropertyChangedFor(nameof(CanRestore))]
    private bool isAdminMode;

    /// <summary>Pide la contraseña si hace falta. False = se canceló.</summary>
    public Func<Task<bool>>? EnsureLogin { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StructuredOutputWarning))]
    [NotifyPropertyChangedFor(nameof(HasStructuredOutputWarning))]
    [NotifyPropertyChangedFor(nameof(SelectedPromptDescription))]
    [NotifyPropertyChangedFor(nameof(SelectedPromptName))]
    [NotifyCanExecuteChangedFor(nameof(SaveCommand))]
    [NotifyCanExecuteChangedFor(nameof(RestoreOriginalCommand))]
    [NotifyPropertyChangedFor(nameof(IsReadOnly))]
    [NotifyPropertyChangedFor(nameof(CanRename))]
    [NotifyPropertyChangedFor(nameof(CanArchive))]
    [NotifyPropertyChangedFor(nameof(CanRestore))]
    private PromptEntry? selectedPrompt;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsDirty))]
    [NotifyPropertyChangedFor(nameof(DirtyHint))]
    [NotifyCanExecuteChangedFor(nameof(SaveCommand))]
    [NotifyCanExecuteChangedFor(nameof(DiscardCommand))]
    private string editorText = string.Empty;

    [ObservableProperty]
    private string? note;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SaveCommand))]
    private string versionName = string.Empty;

    [ObservableProperty]
    private string? activeVersionText;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SaveCommand))]
    [NotifyCanExecuteChangedFor(nameof(RestoreOriginalCommand))]
    [NotifyPropertyChangedFor(nameof(CanRename))]
    [NotifyPropertyChangedFor(nameof(CanArchive))]
    [NotifyPropertyChangedFor(nameof(CanRestore))]
    private bool isBusy;

    [ObservableProperty]
    private string? statusMessage;

    [ObservableProperty]
    private string? errorDetails;

    [ObservableProperty]
    private string storageHint = "Loading prompts from the server...";

    private string? _loadedText;

    public ObservableCollection<PromptListItem> Prompts { get; } = [];

    public ObservableCollection<PromptVersionItem> Versions { get; } = [];

    public string SelectedPromptDescription => SelectedPrompt?.Catalog.Description ?? string.Empty;

    public string SelectedPromptName => SelectedPrompt?.DisplayName ?? string.Empty;

    /// <summary>Un tipo archivado se mira y se restaura, pero su texto no se edita (el servidor tampoco lo deja).</summary>
    public bool IsReadOnly => SelectedPrompt?.Catalog.IsArchived == true;

    private bool CanManageSelected => IsAdminMode && !IsBusy && SelectedPrompt?.Catalog.IsCustom == true;

    public bool CanRename => CanManageSelected && !IsReadOnly;

    public bool CanArchive => CanManageSelected && !IsReadOnly;

    public bool CanRestore => CanManageSelected && IsReadOnly;

    public bool IsDirty => SelectedPrompt is not null && Normalize(EditorText) != Normalize(SelectedPrompt.Text);

    public bool HasUnsavedEdits => _loadedText is not null && Normalize(EditorText) != Normalize(_loadedText);

    public Func<string, Task<bool>>? ConfirmDiscard { get; set; }

    public string DirtyHint => IsReadOnly
        ? "This type is archived: nobody can pick it, and its text cannot be edited. Restore it to use it again."
        : IsDirty && IsSharedLayer
        ? "There are unsaved changes. Saving changes the prompt for EVERYONE who has no version of their own."
        : IsDirty
        ? "There are unsaved changes. Saving creates a new version in your layer and applies to new reports (including the phone's)."
        : IsSharedLayer
        ? "No changes: the editor shows the shared text."
        : "No changes: the editor shows the version in effect for you.";

    public bool HasStructuredOutputWarning =>
        string.Equals(SelectedPrompt?.Catalog.OutputKind, "StructuredMeetingReport", StringComparison.OrdinalIgnoreCase);

    public string? StructuredOutputWarning => HasStructuredOutputWarning
        ? "This prompt has to return JSON with the schema the server expects: summary, insights, " +
          "taskList (task, priority high/medium/low, context), requirements, indications, and openQuestions. " +
          "You can change the instructions, but if you change the output format, the next report will fail when it is read."
        : null;

    /// <summary>Carga el catálogo y las ediciones de la capa. Lo llama la página al abrirse. False si no se pudo.</summary>
    public async Task<bool> LoadAsync(string? keepPromptId = null)
    {
        string? keep = keepPromptId ?? SelectedPrompt?.PromptId;
        IsBusy = true;
        ErrorDetails = null;
        try
        {
            IReadOnlyList<PromptEntry> entries = IsSharedLayer
                ? await library.LoadSharedAsync(includeArchived: IsAdminMode)
                : await library.LoadAsync(includeArchived: IsAdminMode);
            Prompts.Clear();
            foreach (PromptEntry entry in entries) Prompts.Add(new PromptListItem(entry, IsSharedLayer));
            StorageHint = IsSharedLayer
                ? "The shared text applies to everyone who has no version of their own."
                : "The instructions the AI follows to turn a transcript into a report. Your versions apply only to you, on every device.";
            SelectedPrompt = entries.FirstOrDefault(prompt => string.Equals(prompt.PromptId, keep, StringComparison.OrdinalIgnoreCase))
                ?? entries.FirstOrDefault();
            LoadActive();
            return true;
        }
        catch (Exception exception)
        {
            AppLog.Failure("PromptEditor.Load", exception);
            StorageHint = "Could not read prompts from the server: " + (exception is ApiException api ? api.Error.Describe() : exception.Message);
            ErrorDetails = exception.ToString();
            return false;
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>Cambia de capa (preguntando antes si hay cambios sin guardar). False = se queda donde estaba.</summary>
    public async Task<bool> TrySetSharedLayerAsync(bool shared)
    {
        if (shared == IsSharedLayer) return true;
        if (!await ConfirmLeaveAsync()) return false;
        IsSharedLayer = shared;
        if (await LoadAsync()) return true;

        // No se pudo leer la otra capa: el editor sigue siendo el de antes, y su capa también.
        IsSharedLayer = !shared;
        return false;
    }

    /// <summary>Un admin abrió su login: la lista pasa a mostrar también los archivados.</summary>
    public async Task EnterAdminModeAsync()
    {
        if (!login.IsAdmin)
        {
            StatusMessage = "Only an admin can manage conversation types and the shared text.";
            return;
        }

        if (!await ConfirmLeaveAsync()) return;
        IsAdminMode = true;
        await LoadAsync();
    }

    public Task CreateTypeAsync(string name, string description, string text) => WriteTypeAsync(() => admin.CreateAsync(name, description, text));

    public Task RenameTypeAsync(string name, string description) =>
        SelectedPrompt is { } prompt ? WriteTypeAsync(() => admin.RenameAsync(prompt.PromptId, name, description)) : Task.CompletedTask;

    public Task ArchiveTypeAsync() => SelectedPrompt is { } prompt ? WriteTypeAsync(() => admin.ArchiveAsync(prompt.PromptId)) : Task.CompletedTask;

    public Task RestoreTypeAsync() => SelectedPrompt is { } prompt ? WriteTypeAsync(() => admin.RestoreAsync(prompt.PromptId)) : Task.CompletedTask;

    /// <summary>Quien llama ya preguntó por los cambios sin guardar: después de escribir se recarga todo.</summary>
    private async Task WriteTypeAsync(Func<Task<PromptTypeResult>> write)
    {
        IsBusy = true;
        ErrorDetails = null;
        try
        {
            if (EnsureLogin is null || !await EnsureLogin()) return;
            PromptTypeResult result = await write();
            if (result.Saved) await LoadAsync(result.Prompt?.PromptId);
            StatusMessage = result.Message;
        }
        catch (Exception exception)
        {
            Failed("PromptEditor.WriteType", exception, "Could not save the conversation type.");
        }
        finally
        {
            IsBusy = false;
        }
    }

    private void Failed(string context, Exception exception, string message)
    {
        if (exception is LoginRequiredException)
        {
            StatusMessage = $"{message} {exception.Message}";
            return;
        }

        AppLog.Failure(context, exception);
        StatusMessage = message;
        ErrorDetails = exception.ToString();
    }

    public async Task<bool> ConfirmLeaveAsync()
    {
        if (!HasUnsavedEdits || ConfirmDiscard is null) return true;
        return await ConfirmDiscard(SelectedPrompt?.DisplayName ?? "this prompt");
    }

    public async Task<bool> TrySelectPromptAsync(PromptEntry prompt)
    {
        if (string.Equals(prompt.PromptId, SelectedPrompt?.PromptId, StringComparison.OrdinalIgnoreCase)) return true;
        if (!await ConfirmLeaveAsync()) return false;
        SelectedPrompt = prompt;
        return true;
    }

    public async Task LoadVersionAsync(PromptVersionItem item)
    {
        if (item.Text is null)
        {
            StatusMessage = "That row is a return to the original: it has no text of its own.";
            return;
        }

        if (!await ConfirmLeaveAsync()) return;
        EditorText = item.Text;
        _loadedText = item.Text;
        StatusMessage = $"Loaded {item.Title} into the editor. To put it in effect, save it as a new version.";
    }

    partial void OnSelectedPromptChanged(PromptEntry? value)
    {
        Note = null;
        StatusMessage = null;
        ErrorDetails = null;
        LoadActive();
    }

    private bool CanSave() => !IsReadOnly && IsDirty && !IsBusy && !string.IsNullOrWhiteSpace(EditorText) && !string.IsNullOrWhiteSpace(VersionName);

    [RelayCommand(CanExecute = nameof(CanSave))]
    private async Task SaveAsync()
    {
        if (SelectedPrompt is not { } prompt) return;
        IsBusy = true;
        ErrorDetails = null;
        try
        {
            if (IsSharedLayer && (EnsureLogin is null || !await EnsureLogin())) return;
            PromptSaveResult result = IsSharedLayer
                ? await admin.SaveSharedAsync(prompt, VersionName, EditorText, Note)
                : await library.SaveAsync(prompt, VersionName, EditorText, Note);
            StatusMessage = result.Message;
            if (result.Saved)
            {
                Note = null;
                await LoadAsync(prompt.PromptId);
                StatusMessage = result.Message;
            }
        }
        catch (Exception exception)
        {
            Failed("PromptEditor.Save", exception, "Could not save. Your text is still in the editor.");
        }
        finally
        {
            IsBusy = false;
        }
    }

    private bool CanDiscard() => IsDirty;

    [RelayCommand(CanExecute = nameof(CanDiscard))]
    private void Discard()
    {
        LoadActive();
        StatusMessage = "Changes discarded.";
    }

    private bool CanRestoreOriginal() => !IsBusy && !IsReadOnly && SelectedPrompt?.CanUseBuiltIn == true;

    [RelayCommand(CanExecute = nameof(CanRestoreOriginal))]
    private async Task RestoreOriginalAsync()
    {
        if (SelectedPrompt is not { } prompt) return;
        if (!await ConfirmLeaveAsync()) return;

        IsBusy = true;
        ErrorDetails = null;
        try
        {
            if (IsSharedLayer && (EnsureLogin is null || !await EnsureLogin())) return;
            PromptSaveResult result = IsSharedLayer ? await admin.UseBuiltInSharedAsync(prompt) : await library.UseBuiltInAsync(prompt);
            if (result.Saved) await LoadAsync(prompt.PromptId);
            StatusMessage = result.Message;
        }
        catch (Exception exception)
        {
            Failed("PromptEditor.RestoreOriginal", exception, "Could not go back to the original.");
        }
        finally
        {
            IsBusy = false;
        }
    }

    private void LoadActive()
    {
        Versions.Clear();
        if (SelectedPrompt is not { } prompt)
        {
            EditorText = string.Empty;
            _loadedText = null;
            ActiveVersionText = null;
            return;
        }

        EditorText = prompt.Text;
        _loadedText = prompt.Text;
        VersionName = prompt.SuggestedVersion(IsSharedLayer);

        ActiveVersionText = prompt.InEffect switch
        {
            { } row when IsSharedLayer => $"The shared version {row.Version} is in effect, from {Local(row.CreatedAt)}.",
            null when IsSharedLayer => $"The original ({prompt.Catalog.Version}) is the shared text.",
            null when prompt.BuiltInChosen => $"The original ({prompt.Catalog.Version}) is in effect: you went back to it.",
            null => $"The original ({prompt.Catalog.Version}) is in effect.",
            { IsMine: true } row => $"Your version {row.Version} is in effect, from {Local(row.CreatedAt)}.",
            { } row => $"The shared version {row.Version} is in effect, from {Local(row.CreatedAt)} (you do not have your own)."
        };

        Versions.Add(new PromptVersionItem(prompt.Catalog.Version, prompt.InEffect is null ? "original · in effect" : "original", prompt.Catalog.SystemPrompt));
        if (!IsSharedLayer && prompt.InEffect is { IsMine: false } shared)
        {
            Versions.Add(new PromptVersionItem(shared.Version ?? "(shared)", $"shared · {Local(shared.CreatedAt)} · in effect", shared.SystemPrompt));
        }

        foreach (PromptVersionRow row in prompt.Own)
        {
            bool active = prompt.InEffect?.IdPromptVersion == row.IdPromptVersion;
            string subtitle = string.Join(" · ", new[] { row.IsRevert ? "back to the original" : row.IsMine ? "yours" : "shared", Local(row.CreatedAt), active ? "in effect" : null,
                    prompt.IsOutdated(row) ? $"made on the older original {row.BaseVersion}, no longer applies" : null, row.Note }
                .Where(part => !string.IsNullOrWhiteSpace(part)));
            Versions.Add(new PromptVersionItem(row.Version ?? "(original)", subtitle, row.SystemPrompt));
        }
    }

    private static string Local(DateTimeOffset value) => value.ToLocalTime().ToString("MMM d, yyyy, HH:mm", SessionListItem.DisplayCulture);

    private static string Normalize(string? text) => (text ?? string.Empty).Replace("\r\n", "\n").Trim();
}
