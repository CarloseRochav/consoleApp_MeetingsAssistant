using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using MeetingAssistant.App.Startup;
using MeetingAssistant.Core.Abstractions;
using MeetingAssistant.Core.Models;
using MeetingAssistant.Core.Services;
using Microsoft.UI.Dispatching;

namespace MeetingAssistant.App.ViewModels;

/// <summary>
/// Una fila del listado, sobre una sesión de la API (de cualquier dispositivo). Las fechas vienen en
/// UTC y sólo se convierten al mostrar.
/// </summary>
public sealed partial class SessionListItem : ObservableObject
{
    /// <summary>Fijada a en-US: la UI es inglés (con la del sistema, un Windows en español mezclaba los dos).</summary>
    internal static readonly CultureInfo DisplayCulture = CultureInfo.GetCultureInfo("en-US");

    private static readonly Dictionary<string, string> SourceLabels = new(StringComparer.OrdinalIgnoreCase)
    {
        ["desktop"] = "Desktop",
        ["android"] = "Phone",
        [SessionSource.Hotkey] = "Desktop (keyboard shortcut)",
        [SessionSource.Tray] = "Desktop (tray)",
        [SessionSource.Http] = "Desktop (HTTP endpoint)",
        [SessionSource.Window] = "Desktop (window)",
        [SessionSource.Import] = "Desktop (imported)",
        [SessionSource.Harness] = "Harness"
    };

    private long _reportCount;

    public SessionListItem(ApiSession session)
    {
        Session = session;
        _reportCount = session.ReportCount;
        StartedAtLocal = session.StartedAt.ToLocalTime();
        Cost = new CostAmount(session.TranscriptCostMicroUsd, session.HasTranscript && session.TranscriptCostMicroUsd is null ? 1 : 0)
            + new CostAmount(session.ReportsCostMicroUsd, session.ReportsCostUnknown);
        SourceLabel = SourceLabels.TryGetValue(session.Source, out string? label) ? label : session.Source;
    }

    public ApiSession Session { get; }

    public long SessionId => Session.IdSession;

    public DateTimeOffset StartedAtLocal { get; }

    public CostAmount Cost { get; }

    public bool HasTranscript => Session.HasTranscript;

    public string SourceLabel { get; }

    /// <summary>Hay audio archivado en el servidor para escuchar (DevLog 018).</summary>
    public bool HasArchivedAudio => Session.AudioExpiresAt is { } expires && expires > DateTimeOffset.UtcNow;

    /// <summary>El fragmento donde apareció lo buscado; sólo con una búsqueda activa.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSnippet))]
    private string? snippet;

    /// <summary>Llegó un reporte nuevo con la sesión abierta: la fila lo cuenta sin recargar la lista.</summary>
    public void SetReportCount(long count)
    {
        if (count == _reportCount) return;
        _reportCount = count;
        OnPropertyChanged(nameof(Subtitle));
    }

    public bool HasSnippet => !string.IsNullOrWhiteSpace(Snippet);

    public string Title => StartedAtLocal.ToString("dddd, d MMMM, HH:mm", DisplayCulture);

    /// <summary>Una sesión sin transcript se dice, no se disfraza. Un costo desconocido nunca se muestra como 0.</summary>
    public string Subtitle
    {
        get
        {
            var parts = new List<string> { SourceLabel };
            if (Session.DurationSeconds is { } seconds) parts.Add($"{seconds / 60:F0} min");
            parts.Add(!HasTranscript
                ? "no transcript"
                : _reportCount switch { 0 => "no reports", 1 => "1 report", _ => $"{_reportCount} reports" });
            if (!Cost.IsNothing) parts.Add(Cost.Text());
            if (HasArchivedAudio) parts.Add($"audio until {Session.AudioExpiresAt!.Value.ToLocalTime().ToString("d", DisplayCulture)}");
            return string.Join(" · ", parts);
        }
    }

    /// <summary>Lo que lee un lector de pantalla (sin esto, el nombre del tipo).</summary>
    public override string ToString() => HasSnippet ? $"{Title}. {Subtitle}. {Snippet}" : $"{Title}. {Subtitle}";
}

/// <summary>Un reporte de la sesión abierta, listo para mostrar.</summary>
/// <param name="promptName">El nombre del prompt en el catálogo; su id si el catálogo no lo tiene.</param>
public sealed class ReportListItem(ApiReport report, string promptName)
{
    public ApiReport Report { get; } = report;

    public string Title =>
        $"{promptName}{(Report.PromptVersion is null ? string.Empty : $" @{Report.PromptVersion}")} · " +
        Report.CreatedAt.ToLocalTime().ToString("MMM d, HH:mm", SessionListItem.DisplayCulture);

    public string Subtitle
    {
        get
        {
            var parts = new List<string> { Report.CreatedAt.ToLocalTime().ToString("dd/MM/yyyy HH:mm", SessionListItem.DisplayCulture) };
            if (Report.LlmModel is not null) parts.Add(Report.LlmModel);
            parts.Add(Report.CostMicroUsd is { } cost ? CostAmount.Usd(cost) : "unknown cost");
            if (Report.TokensOutput is { } tokens) parts.Add($"{tokens:N0} tokens");
            return string.Join(" · ", parts);
        }
    }

    public override string ToString() => $"{Title}. {Subtitle}";
}

/// <summary>Un prompt del desplegable «Process again». El nombre dice si esta reunión ya tiene un reporte con él.</summary>
public sealed record PromptChoice(PromptEntry Entry, bool AlreadyUsed)
{
    public string Label => Entry.DisplayName + (AlreadyUsed ? " (already used)" : string.Empty);

    public override string ToString() => Label;
}

/// <summary>
/// El historial por la API (paso B): las reuniones de todos mis dispositivos, su transcript y sus
/// reportes, búsqueda, escuchar el audio archivado, y re-extraer con otro prompt como un trabajo
/// del servidor (Jobs opción 2) que llega al vault por la cola.
/// </summary>
public partial class HistoryViewModel : ObservableObject
{
    /// <summary>Una página amplia: el corpus es de decenas de reuniones. La API acepta hasta 200.</summary>
    private const int PageSize = 200;

    private const int SearchLimit = 50;

    private static readonly TimeSpan SearchDebounce = TimeSpan.FromMilliseconds(350);

    private readonly MeetingHistoryService _history;
    private readonly PromptLibraryService _prompts;
    private readonly MeetingUploadQueue _queue;
    private readonly IReportStorage _reportStorage;
    private readonly DispatcherQueue _dispatcherQueue = DispatcherQueue.GetForCurrentThread();
    private readonly List<SessionListItem> _allSessions = [];
    private IReadOnlyList<PromptEntry> _catalog = [];
    private string? _promptsError;
    private bool _attached;
    private int _searchVersion;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsEmpty))]
    [NotifyPropertyChangedFor(nameof(CanDelete))]
    private bool isLoading;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanRegenerate))]
    [NotifyPropertyChangedFor(nameof(CanDelete))]
    [NotifyCanExecuteChangedFor(nameof(RegenerateReportCommand))]
    [NotifyCanExecuteChangedFor(nameof(ListenCommand))]
    private bool isBusy;

    [ObservableProperty]
    private string? statusMessage;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsEmpty))]
    private string? errorDetails;

    [ObservableProperty]
    private string searchText = string.Empty;

    [ObservableProperty]
    private string? searchSummary;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSelection))]
    [NotifyPropertyChangedFor(nameof(CanDelete))]
    [NotifyPropertyChangedFor(nameof(CanRegenerate))]
    [NotifyPropertyChangedFor(nameof(RegenerateHint))]
    [NotifyPropertyChangedFor(nameof(AudioHint))]
    [NotifyCanExecuteChangedFor(nameof(RegenerateReportCommand))]
    [NotifyCanExecuteChangedFor(nameof(ListenCommand))]
    private SessionListItem? selectedSession;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasTranscript))]
    [NotifyPropertyChangedFor(nameof(CanRegenerate))]
    [NotifyPropertyChangedFor(nameof(RegenerateHint))]
    [NotifyCanExecuteChangedFor(nameof(RegenerateReportCommand))]
    private string? transcript;

    [ObservableProperty]
    private string? transcriptDetails;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SelectedReportMarkdown))]
    [NotifyCanExecuteChangedFor(nameof(SaveToVaultCommand))]
    private ReportListItem? selectedReport;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SelectedPromptText))]
    [NotifyPropertyChangedFor(nameof(SelectedPromptDescription))]
    [NotifyPropertyChangedFor(nameof(CanRegenerate))]
    [NotifyCanExecuteChangedFor(nameof(RegenerateReportCommand))]
    private PromptChoice? selectedPrompt;

    /// <summary>Dónde está la re-extracción de la reunión abierta; null si no hay ninguna que contar.</summary>
    [ObservableProperty]
    private string? reextractStatus;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanRegenerate))]
    [NotifyPropertyChangedFor(nameof(RegenerateHint))]
    [NotifyCanExecuteChangedFor(nameof(RegenerateReportCommand))]
    private bool isSelectedPromptPending;

    [ObservableProperty]
    private bool isReextracting;

    /// <summary>El enlace de escucha de 15 minutos (una credencial: sólo va al reproductor, nunca al log).</summary>
    [ObservableProperty]
    private Uri? audioSource;

    public ObservableCollection<SessionListItem> Sessions { get; } = [];

    public ObservableCollection<ReportListItem> Reports { get; } = [];

    public ObservableCollection<PromptChoice> Prompts { get; } = [];

    public bool IsEmpty => !IsLoading && string.IsNullOrEmpty(ErrorDetails) && _allSessions.Count == 0;

    public bool HasSelection => SelectedSession is not null;

    public bool HasTranscript => !string.IsNullOrWhiteSpace(Transcript);

    public string? SelectedReportMarkdown => SelectedReport?.Report.Markdown;

    public bool CanRegenerate => SelectedSession is not null && HasTranscript && SelectedPrompt is not null && !IsBusy && !IsSelectedPromptPending;

    public bool CanDelete => SelectedSession is not null && !IsBusy && !IsLoading;

    public string SelectedPromptText => SelectedPrompt?.Entry.Text ?? string.Empty;

    public string SelectedPromptDescription => SelectedPrompt?.Entry.Catalog.Description ?? string.Empty;

    public string RegenerateHint
    {
        get
        {
            if (SelectedSession is null) return "Pick a meeting from the list.";
            if (!HasTranscript)
            {
                return "This meeting has no transcript on the server, so it cannot be extracted again. " +
                    "That usually means the recording failed before it was transcribed.";
            }

            if (_promptsError is not null) return $"{_promptsError} Use Refresh to try again.";
            if (IsSelectedPromptPending) return "A report with this prompt is already on its way.";
            return "Costs one LLM call (it counts toward the daily cap). Adds a report and its .md to the vault; the previous ones stay.";
        }
    }

    public string AudioHint => SelectedSession switch
    {
        null => string.Empty,
        { HasArchivedAudio: true } session =>
            $"The audio is kept on the server until {session.Session.AudioExpiresAt!.Value.ToLocalTime().ToString("d", SessionListItem.DisplayCulture)}.",
        _ => "There is no audio to play on the server (meetings from before the archive, imported from the old desktop, or expired)."
    };

    public HistoryViewModel(MeetingHistoryService history, PromptLibraryService prompts, MeetingUploadQueue queue, IReportStorage reportStorage)
    {
        _history = history;
        _prompts = prompts;
        _queue = queue;
        _reportStorage = reportStorage;
    }

    [RelayCommand]
    private async Task RefreshAsync()
    {
        IsLoading = true;
        ErrorDetails = null;
        StatusMessage = "Loading history...";
        long? previouslySelected = SelectedSession?.SessionId;

        try
        {
            IReadOnlyList<ApiSession> sessions = await _history.ListSessionsAsync(PageSize);
            _allSessions.Clear();
            foreach (ApiSession session in sessions) _allSessions.Add(new SessionListItem(session));

            StatusMessage = sessions.Count switch
            {
                0 => null,
                1 => "1 meeting on record.",
                PageSize => $"The {PageSize} most recent meetings.",
                _ => $"{sessions.Count} meetings on record."
            };

            // Los prompts primero, y aparte: sin ellos la lista de reuniones se ve igual.
            await LoadPromptsAsync();
            await ApplySearchAsync(++_searchVersion, previouslySelected);
        }
        catch (Exception exception)
        {
            // Sin la API no hay historial; grabar sigue funcionando (la cola espera).
            AppLog.Failure("HistoryViewModel.Refresh", exception);
            _allSessions.Clear();
            Sessions.Clear();
            SearchSummary = null;
            StatusMessage = "Could not read history from the server. Recording still works: what you record waits in the queue. " +
                (exception is ApiException api ? api.Error.Describe() : exception.Message);
            ErrorDetails = exception.ToString();
        }
        finally
        {
            IsLoading = false;
            OnPropertyChanged(nameof(IsEmpty));
        }
    }

    private async Task LoadPromptsAsync()
    {
        try
        {
            // Con los archivados: un reporte viejo conserva el nombre de su tipo. El desplegable no los ofrece.
            _catalog = await _prompts.LoadAsync(includeArchived: true);
            _promptsError = null;
        }
        catch (Exception exception)
        {
            AppLog.Failure("HistoryViewModel.LoadPrompts", exception);
            _promptsError = "Could not load the prompts: " + (exception is ApiException api ? api.Error.Describe() : exception.Message);
        }

        ShowPrompts(keepChosen: true);
        OnPropertyChanged(nameof(RegenerateHint));
    }

    private string PromptName(string promptId) =>
        _catalog.FirstOrDefault(entry => string.Equals(entry.PromptId, promptId, StringComparison.OrdinalIgnoreCase))?.DisplayName ?? promptId;

    /// <summary>
    /// Arma el desplegable para la reunión abierta: marca los prompts que ya usó y propone el primero que no.
    /// </summary>
    private void ShowPrompts(bool keepChosen)
    {
        string? chosen = keepChosen ? SelectedPrompt?.Entry.PromptId : null;
        var used = new HashSet<string>(Reports.Select(report => report.Report.PromptId), StringComparer.OrdinalIgnoreCase);
        Prompts.Clear();
        foreach (PromptEntry entry in _catalog.Where(entry => !entry.Catalog.IsArchived))
        {
            Prompts.Add(new PromptChoice(entry, used.Contains(entry.PromptId)));
        }

        SelectedPrompt = Prompts.FirstOrDefault(choice => string.Equals(choice.Entry.PromptId, chosen, StringComparison.OrdinalIgnoreCase))
            ?? Prompts.FirstOrDefault(choice => !choice.AlreadyUsed)
            ?? Prompts.FirstOrDefault();
    }

    partial void OnSelectedPromptChanged(PromptChoice? value) => UpdatePending();

    /// <summary>La página se ve: se sigue la cola (la re-extracción corre ahí).</summary>
    public void Attach()
    {
        if (_attached) return;
        _attached = true;
        _queue.Changed += OnQueueChanged;
    }

    public void Detach()
    {
        _attached = false;
        _queue.Changed -= OnQueueChanged;
    }

    /// <summary>Llega en el hilo de la cola.</summary>
    private void OnQueueChanged(object? sender, QueuedMeeting meeting)
    {
        if (meeting.Kind != QueuedMeetingKind.Reextract) return;
        _dispatcherQueue.TryEnqueue(() =>
        {
            if (!_attached || meeting.IdSession is not { } idSession || SelectedSession?.SessionId != idSession) return;
            UpdatePending();
            ShowReextract(meeting);
            if (meeting.Status == QueuedMeetingStatus.Ready) _ = LoadSessionDetailAsync(idSession, meeting.IdReport);
        });
    }

    private IEnumerable<QueuedMeeting> ReextractsOf(long idSession) =>
        _queue.Items.Where(item => item.Kind == QueuedMeetingKind.Reextract && item.IdSession == idSession);

    /// <summary>La misma reunión con el mismo prompt, sin terminar: no se encola (ni se cobra) dos veces.</summary>
    private void UpdatePending() =>
        IsSelectedPromptPending = SelectedSession is { } session && SelectedPrompt is { } prompt && ReextractsOf(session.SessionId)
            .Any(item => !item.IsFinished && string.Equals(item.PromptId, prompt.Entry.PromptId, StringComparison.OrdinalIgnoreCase));

    private void ShowReextract(QueuedMeeting meeting)
    {
        string name = PromptName(meeting.PromptId ?? string.Empty);
        IsReextracting = !meeting.IsFinished;
        ReextractStatus = meeting.Status switch
        {
            QueuedMeetingStatus.Ready => $"The report with \"{name}\" is ready, and its .md is in the vault.",
            QueuedMeetingStatus.Failed => $"\"{name}\" failed: {meeting.Error}",
            QueuedMeetingStatus.Processing => $"\"{name}\": the server is writing the report.",
            QueuedMeetingStatus.WritingReport => $"\"{name}\": saving the .md to the vault.",
            _ => $"\"{name}\": waiting to be sent."
        } + (string.IsNullOrWhiteSpace(meeting.Notice) ? string.Empty : $" {meeting.Notice}");
    }

    partial void OnSearchTextChanged(string value) => _ = SearchAfterPauseAsync();

    private async Task SearchAfterPauseAsync()
    {
        int version = ++_searchVersion;
        await Task.Delay(SearchDebounce);
        if (version != _searchVersion) return;
        await ApplySearchAsync(version, SelectedSession?.SessionId);
    }

    /// <summary>La búsqueda filtra y anota las mismas filas (por relevancia), en vez de reemplazarlas. No lanza.</summary>
    private async Task ApplySearchAsync(int version, long? sessionToKeepSelected)
    {
        string query = SearchText.Trim();
        if (query.Length == 0)
        {
            ShowSessions(_allSessions, snippets: null, sessionToKeepSelected);
            SearchSummary = null;
            return;
        }

        IReadOnlyList<ApiSearchHit> hits;
        try
        {
            hits = await _history.SearchAsync(query, SearchLimit + 1);
        }
        catch (Exception exception)
        {
            if (version != _searchVersion) return;
            AppLog.Failure("HistoryViewModel.Search", exception);
            ShowSessions(_allSessions, snippets: null, sessionToKeepSelected);
            SearchSummary = "Could not search the transcripts. The full list is shown, unfiltered.";
            ErrorDetails = exception.ToString();
            return;
        }

        if (version != _searchVersion) return;

        bool truncated = hits.Count > SearchLimit;
        int outsideLoadedPage = 0;
        var snippets = new Dictionary<long, string>();
        var matches = new List<SessionListItem>();
        foreach (ApiSearchHit hit in hits.Take(SearchLimit))
        {
            SessionListItem? session = _allSessions.FirstOrDefault(item => item.SessionId == hit.IdSession);
            if (session is null)
            {
                outsideLoadedPage++;
                continue;
            }

            snippets[hit.IdSession] = hit.Snippet;
            matches.Add(session);
        }

        ShowSessions(matches, snippets, sessionToKeepSelected);
        var parts = new List<string>
        {
            matches.Count switch
            {
                0 => $"No transcript mentions \"{query}\".",
                1 => $"1 meeting mentions \"{query}\".",
                _ => $"{matches.Count} meetings mention \"{query}\", ordered by relevance rather than date."
            }
        };
        if (truncated) parts.Add($"There are more: the first {SearchLimit} are shown.");
        if (outsideLoadedPage > 0) parts.Add($"{outsideLoadedPage} more match(es) are from meetings older than the {PageSize} loaded.");
        int withoutTranscript = _allSessions.Count(session => !session.HasTranscript);
        if (withoutTranscript > 0) parts.Add($"{withoutTranscript} of your {_allSessions.Count} meetings have no transcript and cannot be searched.");
        SearchSummary = string.Join(" ", parts);
    }

    private void ShowSessions(IReadOnlyList<SessionListItem> visible, IReadOnlyDictionary<long, string>? snippets, long? sessionToKeepSelected)
    {
        foreach (SessionListItem session in _allSessions)
        {
            session.Snippet = snippets is not null && snippets.TryGetValue(session.SessionId, out string? snippet) ? snippet : null;
        }

        if (!Sessions.SequenceEqual(visible))
        {
            Sessions.Clear();
            foreach (SessionListItem session in visible) Sessions.Add(session);
        }

        SelectedSession = sessionToKeepSelected is null ? null : Sessions.FirstOrDefault(session => session.SessionId == sessionToKeepSelected);
        OnPropertyChanged(nameof(IsEmpty));
    }

    partial void OnSelectedSessionChanged(SessionListItem? value)
    {
        Reports.Clear();
        SelectedReport = null;
        Transcript = null;
        TranscriptDetails = null;
        AudioSource = null;
        ReextractStatus = null;
        IsReextracting = false;
        if (value is null) return;

        // Lo que sigue en curso (o falló) se cuenta también al volver a abrir la reunión.
        if (ReextractsOf(value.SessionId).FirstOrDefault(item => item.Status != QueuedMeetingStatus.Ready) is { } pending) ShowReextract(pending);
        UpdatePending();
        _ = LoadSessionDetailAsync(value.SessionId, preferredReport: null);
    }

    private async Task LoadSessionDetailAsync(long sessionId, long? preferredReport)
    {
        try
        {
            ApiTranscript? storedTranscript = await _history.GetTranscriptAsync(sessionId);
            IReadOnlyList<ApiReport> reports = await _history.GetReportsAsync(sessionId);
            if (SelectedSession is not { } session || session.SessionId != sessionId) return;

            Transcript = storedTranscript?.Text;
            TranscriptDetails = storedTranscript is null
                ? "No transcript on the server."
                : $"{storedTranscript.Text.Length:N0} characters · {storedTranscript.Provider ?? "unknown provider"} · " +
                  (storedTranscript.CostMicroUsd is { } cost ? CostAmount.Usd(cost) : "unknown cost") + " · " +
                  storedTranscript.CreatedAt.ToLocalTime().ToString("dd/MM/yyyy HH:mm", SessionListItem.DisplayCulture);

            Reports.Clear();
            foreach (ApiReport report in reports.OrderByDescending(report => report.CreatedAt)) Reports.Add(new ReportListItem(report, PromptName(report.PromptId)));
            SelectedReport = Reports.FirstOrDefault(report => report.Report.IdReport == preferredReport) ?? Reports.FirstOrDefault();
            session.SetReportCount(reports.Count);
            ShowPrompts(keepChosen: preferredReport is not null);
        }
        catch (Exception exception)
        {
            AppLog.Failure("HistoryViewModel.LoadSessionDetail", exception);
            TranscriptDetails = "Could not read this meeting's detail.";
            ErrorDetails = exception.ToString();
        }
    }

    /// <summary>Re-extraer: un trabajo del servidor (Jobs opción 2) que la cola sigue y lleva al vault.</summary>
    [RelayCommand(CanExecute = nameof(CanRegenerate))]
    private void RegenerateReport()
    {
        if (SelectedSession is not { } session || SelectedPrompt is not { } prompt) return;

        QueuedMeeting queued = _queue.EnqueueReextract(session.SessionId, prompt.Entry.PromptId, SessionSource.Window);
        UpdatePending();
        ShowReextract(queued);
    }

    private bool CanListen() => SelectedSession?.HasArchivedAudio == true && !IsBusy;

    /// <summary>Pide el enlace de escucha (15 min) y lo pasa al reproductor de la página. No se guarda en ningún lado.</summary>
    [RelayCommand(CanExecute = nameof(CanListen))]
    private async Task ListenAsync()
    {
        if (SelectedSession is not { } session) return;
        IsBusy = true;
        try
        {
            AudioLink? link = await _history.GetAudioLinkAsync(session.SessionId);
            if (SelectedSession?.SessionId != session.SessionId) return;
            if (link is null)
            {
                StatusMessage = "The server no longer has this meeting's audio (expired or deleted).";
                return;
            }

            AudioSource = new Uri(link.Url);
            StatusMessage = $"Audio ready to play (the link lasts until {link.ExpiresAt.ToLocalTime():HH:mm}).";
        }
        catch (Exception exception)
        {
            AppLog.Failure("HistoryViewModel.Listen", exception);
            StatusMessage = $"Could not request the audio: {(exception is ApiException api ? api.Error.Describe() : exception.Message)}";
            ErrorDetails = exception.ToString();
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>
    /// Borra la reunión en el servidor, para siempre. Quien llama ya preguntó. El .md del vault y la
    /// grabación de esta máquina no se tocan.
    /// </summary>
    public async Task DeleteAsync(SessionListItem session)
    {
        if (_queue.HasPendingFor(session.SessionId))
        {
            StatusMessage = MeetingHistoryService.StillProcessing;
            return;
        }

        IsBusy = true;
        ErrorDetails = null;
        StatusMessage = "Deleting the meeting...";
        try
        {
            await _history.DeleteAsync(session.SessionId);
        }
        catch (Exception exception)
        {
            AppLog.Failure("HistoryViewModel.Delete", exception);
            StatusMessage = "Could not delete the meeting. " +
                (exception is ApiException api ? MeetingHistoryService.DescribeDeleteFailure(api.Error) : exception.Message);
            // Un 409 no es una falla que haya que diagnosticar: el mensaje alcanza.
            if (exception is not ApiException { Error: ApiError.Rejected { Code: 409 } }) ErrorDetails = exception.ToString();
            return;
        }
        finally
        {
            IsBusy = false;
        }

        // Se saca de la lista ya cargada; si mientras tanto se abrió otra reunión, sigue abierta.
        _allSessions.RemoveAll(item => item.SessionId == session.SessionId);
        long? open = SelectedSession?.SessionId;
        await ApplySearchAsync(++_searchVersion, open == session.SessionId ? null : open);
        StatusMessage = $"The meeting of {session.Title} was deleted.";
    }

    private bool CanSaveToVault() => SelectedReport is not null;

    /// <summary>Escribe en el vault el .md de un reporte del historial (p. ej. uno hecho en el teléfono).</summary>
    [RelayCommand(CanExecute = nameof(CanSaveToVault))]
    private async Task SaveToVaultAsync()
    {
        if (SelectedReport?.Report is not { } report) return;
        try
        {
            string path = await _reportStorage.SaveMarkdownAsync(report.Markdown, ReportFileMetadata.From(report));
            StatusMessage = $"Saved to the vault: {path}";
            Process.Start(new ProcessStartInfo { FileName = "explorer.exe", Arguments = $"/select,\"{path}\"", UseShellExecute = true });
        }
        catch (Exception exception)
        {
            AppLog.Failure("HistoryViewModel.SaveToVault", exception);
            StatusMessage = $"Could not write to the vault: {exception.Message}";
            ErrorDetails = exception.ToString();
        }
    }
}
