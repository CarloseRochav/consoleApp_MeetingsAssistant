using System.Globalization;
using MeetingAssistant.Core.Abstractions;
using MeetingAssistant.Core.Models;

namespace MeetingAssistant.Core.Services;

// Lo que la UI lee y escribe por la API (Fase 8, paso B): historial, búsqueda, costos, prompts y
// ajustes. Cada servicio compone IDevLogApi con la sesión del dispositivo (DeviceAuthService.CallAsync):
// devuelve el valor o lanza ApiException, y un 401 cierra la sesión antes de lanzar.

/// <summary>Historial, transcript, búsqueda, el enlace de escucha del audio archivado y el borrado.</summary>
public sealed class MeetingHistoryService(IDevLogApi api, DeviceAuthService auth)
{
    public Task<IReadOnlyList<ApiSession>> ListSessionsAsync(int limit, int offset = 0, CancellationToken cancellationToken = default) =>
        auth.CallAsync(token => api.GetSessionsAsync(token, Math.Clamp(limit, 1, 200), Math.Max(offset, 0), cancellationToken));

    /// <summary>Null si la reunión no tiene transcript.</summary>
    public async Task<ApiTranscript?> GetTranscriptAsync(long idSession, CancellationToken cancellationToken = default)
    {
        try
        {
            return await auth.CallAsync(token => api.GetTranscriptAsync(token, idSession, cancellationToken));
        }
        catch (ApiException exception) when (exception.Error is ApiError.NotFound)
        {
            return null;
        }
    }

    public Task<IReadOnlyList<ApiReport>> GetReportsAsync(long idSession, CancellationToken cancellationToken = default) =>
        auth.CallAsync(token => api.GetReportsAsync(token, idSession, cancellationToken));

    /// <summary>La consulta va cruda: la API la arma con <c>plainto_tsquery</c>, que no lanza por la sintaxis.</summary>
    public Task<IReadOnlyList<ApiSearchHit>> SearchAsync(string query, int limit, CancellationToken cancellationToken = default) =>
        auth.CallAsync(token => api.SearchAsync(token, query, Math.Clamp(limit, 1, 100), cancellationToken));

    /// <summary>Null si no hay audio que escuchar (no archivado, vencido, borrado, o importado del escritorio viejo).</summary>
    public async Task<AudioLink?> GetAudioLinkAsync(long idSession, CancellationToken cancellationToken = default)
    {
        try
        {
            return await auth.CallAsync(token => api.GetAudioLinkAsync(token, idSession, cancellationToken));
        }
        catch (ApiException exception) when (exception.Error is ApiError.NotFound)
        {
            return null;
        }
    }

    /// <summary>Borrada para siempre en el servidor. Que ya no esté cuenta como borrada.</summary>
    public async Task DeleteAsync(long idSession, CancellationToken cancellationToken = default)
    {
        try
        {
            await auth.CallAsync(token => api.DeleteSessionAsync(token, idSession, cancellationToken));
        }
        catch (ApiException exception) when (exception.Error is ApiError.NotFound)
        {
            // La borró otro cliente.
        }
    }

    public const string StillProcessing = "This meeting is still being processed. Try again when it finishes.";

    /// <summary>Por qué no se borró, en palabras para el usuario: un 409 es un trabajo en curso.</summary>
    public static string DescribeDeleteFailure(ApiError error) =>
        error is ApiError.Rejected { Code: 409 } ? StillProcessing : error.Describe();
}

/// <summary>
/// Un costo como lo da DevLog: <see cref="KnownMicroUsd"/> es la suma de los precios conocidos (null
/// si no conoce ninguno) y <see cref="UnknownCount"/> cuenta lo que no tiene precio. Lo desconocido
/// nunca se muestra como 0 (handoff del paso B).
/// </summary>
public sealed record CostAmount(long? KnownMicroUsd, long UnknownCount = 0)
{
    private static readonly CultureInfo Display = CultureInfo.GetCultureInfo("en-US");

    /// <summary>Nada que costear: ni transcripción ni reporte (no es un precio desconocido).</summary>
    public bool IsNothing => KnownMicroUsd is null && UnknownCount == 0;

    public bool IsPartlyUnknown => UnknownCount > 0;

    /// <summary>"US$1.23", "unknown", "US$1.23 + 2 unpriced", or "nothing".</summary>
    public string Text() => (KnownMicroUsd, UnknownCount) switch
    {
        (null, 0) => "nothing",
        (null, _) => UnknownCount == 1 ? "unknown (1 unpriced)" : $"unknown ({UnknownCount} unpriced)",
        ({ } known, > 0) => $"{Usd(known)} + {UnknownCount} unpriced",
        ({ } known, _) => Usd(known)
    };

    public static CostAmount operator +(CostAmount a, CostAmount b) => new(
        a.KnownMicroUsd is null && b.KnownMicroUsd is null ? null : (a.KnownMicroUsd ?? 0) + (b.KnownMicroUsd ?? 0),
        a.UnknownCount + b.UnknownCount);

    /// <summary>Centavos desde un dólar; cuatro decimales por debajo (una reunión cuesta unos centavos).</summary>
    public static string Usd(long micro)
    {
        decimal dollars = micro / 1_000_000m;
        return micro >= 1_000_000 || micro == 0
            ? "US$" + dollars.ToString("N2", Display)
            : "US$" + dollars.ToString("0.0000", Display);
    }
}

/// <summary>Un período (todo, o un mes UTC), con lo desconocido aparte.</summary>
public sealed record CostPeriod(DateTimeOffset? Month, long Sessions, CostAmount Transcripts, CostAmount Reports, long? TokensInput, long? TokensOutput)
{
    public CostAmount Total => Transcripts + Reports;

    public static CostPeriod From(ApiCostRow row) => new(
        row.Month,
        row.Sessions,
        new CostAmount(row.TranscriptsCostMicroUsd, row.TranscriptsCostUnknown),
        new CostAmount(row.ReportsCostMicroUsd, row.ReportsCostUnknown),
        row.TokensInput,
        row.TokensOutput);
}

public sealed record CostOverview(CostPeriod Totals, IReadOnlyList<CostPeriod> Months);

/// <summary>Lo que costaron mis reuniones (Meetings/Select_Costs): totales y por mes.</summary>
public sealed class MeetingCostsService(IDevLogApi api, DeviceAuthService auth)
{
    public async Task<CostOverview> LoadAsync(CancellationToken cancellationToken = default)
    {
        IReadOnlyList<ApiCostRow> totals = await auth.CallAsync(token => api.GetCostsAsync(token, 0, cancellationToken));
        IReadOnlyList<ApiCostRow> months = await auth.CallAsync(token => api.GetCostsAsync(token, 1, cancellationToken));

        // El servidor siempre manda una fila de totales; vacío = nada registrado todavía.
        CostPeriod total = totals.Count > 0
            ? CostPeriod.From(totals[0])
            : new CostPeriod(null, 0, new CostAmount(null), new CostAmount(null), null, null);
        return new CostOverview(total, months.Select(CostPeriod.From).OrderByDescending(period => period.Month).ToList());
    }
}

/// <summary>
/// Un prompt del catálogo con lo que vale para este usuario y sus ediciones propias (la más nueva
/// primero). <see cref="InEffect"/> null = el texto del catálogo (el original).
/// </summary>
public sealed record PromptEntry(CatalogPrompt Catalog, PromptVersionRow? InEffect, bool BuiltInChosen, IReadOnlyList<PromptVersionRow> Own)
{
    public string PromptId => Catalog.PromptId;

    public string DisplayName => string.IsNullOrWhiteSpace(Catalog.Name) ? Catalog.PromptId : Catalog.Name;

    /// <summary>El texto que corre el worker para este usuario.</summary>
    public string Text => InEffect?.SystemPrompt ?? Catalog.SystemPrompt;

    public string Version => InEffect?.Version ?? Catalog.Version;

    /// <summary>Volver al original sólo tiene sentido mientras una edición está en efecto.</summary>
    public bool CanUseBuiltIn => InEffect is not null;

    /// <summary>
    /// Un nombre para la próxima edición propia, p. ej. "v1-mine-3". El mismo esquema que el
    /// teléfono, que escribe en la misma capa: así no chocan por nombre.
    /// </summary>
    public string SuggestedVersion(bool shared = false) => $"{Catalog.Version}-{(shared ? "shared" : "mine")}-{Own.Count(row => !row.IsRevert) + 1}";

    /// <summary>Hecha sobre un original más viejo: el worker ya no la usa. Para usarla, se carga y se guarda de nuevo.</summary>
    public bool IsOutdated(PromptVersionRow row) => !string.Equals(row.BaseVersion, Catalog.Version, StringComparison.Ordinal);

    public override string ToString() => $"PromptEntry(promptId={PromptId}, version={Version})";
}

public sealed record PromptSaveResult(bool Saved, string Message);

/// <summary>
/// Los prompts del código (Meetings/Select_Prompt_Catalog, los publica el worker) y las ediciones
/// propias (Select_Prompt_Versions, Insert_Prompt_Versions). Este servicio escribe sólo la capa del
/// usuario, con el token del dispositivo; la compartida la escribe un admin por <see cref="PromptAdminService"/>.
/// </summary>
public sealed class PromptLibraryService(IDevLogApi api, DeviceAuthService auth)
{
    private const int Shared = 0;
    private const int Effective = 2;
    private const int Mine = 3;
    private const int LiveCatalog = 0;
    private const int WholeCatalog = 2;

    /// <summary>Lo que vale para mí. Con <paramref name="includeArchived"/>, también los tipos archivados.</summary>
    public async Task<IReadOnlyList<PromptEntry>> LoadAsync(bool includeArchived = false, CancellationToken cancellationToken = default)
    {
        IReadOnlyList<CatalogPrompt> catalog = await LoadCatalogAsync(includeArchived, cancellationToken);
        IReadOnlyList<PromptVersionRow> effective = await auth.CallAsync(token => api.GetPromptVersionsAsync(token, Effective, cancellationToken));
        IReadOnlyList<PromptVersionRow> own = await auth.CallAsync(token => api.GetPromptVersionsAsync(token, Mine, cancellationToken));

        return Entries(catalog, effective, own);
    }

    /// <summary>La capa compartida sola: lo que vale para quien no tiene ediciones propias.</summary>
    public async Task<IReadOnlyList<PromptEntry>> LoadSharedAsync(bool includeArchived = false, CancellationToken cancellationToken = default)
    {
        IReadOnlyList<CatalogPrompt> catalog = await LoadCatalogAsync(includeArchived, cancellationToken);
        IReadOnlyList<PromptVersionRow> shared = await auth.CallAsync(token => api.GetPromptVersionsAsync(token, Shared, cancellationToken));
        return Entries(catalog, shared, shared);
    }

    private Task<IReadOnlyList<CatalogPrompt>> LoadCatalogAsync(bool includeArchived, CancellationToken cancellationToken) =>
        auth.CallAsync(token => api.GetPromptCatalogAsync(token, includeArchived ? WholeCatalog : LiveCatalog, cancellationToken));

    /// <summary>Los del código primero, después los tipos de conversación; cada grupo por nombre.</summary>
    private static List<PromptEntry> Entries(IReadOnlyList<CatalogPrompt> catalog, IReadOnlyList<PromptVersionRow> effective, IReadOnlyList<PromptVersionRow> own) =>
        catalog
            .OrderBy(prompt => prompt.IsCustom)
            .ThenBy(prompt => (string.IsNullOrWhiteSpace(prompt.Name) ? prompt.PromptId : prompt.Name).ToLowerInvariant())
            .Select(prompt => EntryOf(prompt, effective, own))
            .ToList();

    public async Task<PromptSaveResult> SaveAsync(PromptEntry entry, string version, string text, string? note, CancellationToken cancellationToken = default)
    {
        string name = version.Trim();
        if (name.Length == 0) return new PromptSaveResult(false, "Give this version a name.");
        if (string.IsNullOrWhiteSpace(text)) return new PromptSaveResult(false, "The prompt cannot be empty.");

        return await SaveOfAsync(() => auth.CallAsync(token => api.InsertPromptVersionAsync(
            token, entry.PromptId, entry.Catalog.Version, name, text, string.IsNullOrWhiteSpace(note) ? null : note.Trim(), shared: false, cancellationToken)),
            $"Saved as {name}. New reports (including the phone's) use it.");
    }

    /// <summary>Vuelta al original en mi capa (nunca choca en el servidor).</summary>
    public Task<PromptSaveResult> UseBuiltInAsync(PromptEntry entry, CancellationToken cancellationToken = default) =>
        SaveOfAsync(() => auth.CallAsync(token => api.InsertPromptVersionAsync(token, entry.PromptId, entry.Catalog.Version, null, null, null, shared: false, cancellationToken)),
            $"The original ({entry.Catalog.Version}) is in effect again. Your edits stay in the list.");

    internal static async Task<PromptSaveResult> SaveOfAsync(Func<Task<long>> call, string success)
    {
        try
        {
            await call();
            return new PromptSaveResult(true, success);
        }
        catch (ApiException exception) when (exception.Error is ApiError.Rejected { Code: 409 })
        {
            return new PromptSaveResult(false, "There is already a version with that name. Choose another.");
        }
        catch (ApiException exception) when (exception.Error is ApiError.Forbidden)
        {
            return new PromptSaveResult(false, "Only an admin can change the shared text.");
        }
        catch (ApiException exception) when (exception.Error is ApiError.Rejected { Code: 400 } rejected)
        {
            return new PromptSaveResult(false, string.IsNullOrWhiteSpace(rejected.Message) ? "The server rejected this prompt." : rejected.Message.Trim().Trim('"'));
        }
    }

    /// <summary>
    /// Lo que vale para un prompt: la más nueva de las filas que la opción 2 devolvió para él (las
    /// mías si tengo, si no las de la base, como ya eligió el servidor) <b>hechas sobre la versión del
    /// original que el catálogo tiene hoy</b>: es la regla del worker (EditablePromptCatalog), que
    /// ignora las de un original más viejo. Una vuelta al original, o ninguna fila, = el texto del
    /// catálogo. Los ids se comparan sin mayúsculas, y el orden es el de la base (por id).
    /// </summary>
    public static PromptEntry EntryOf(CatalogPrompt prompt, IReadOnlyList<PromptVersionRow> effective, IReadOnlyList<PromptVersionRow> own)
    {
        IEnumerable<PromptVersionRow> Of(IEnumerable<PromptVersionRow> rows) => rows
            .Where(row => string.Equals(row.PromptId, prompt.PromptId, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(row => row.IdPromptVersion);

        PromptVersionRow? newest = Of(effective).FirstOrDefault(row => string.Equals(row.BaseVersion, prompt.Version, StringComparison.Ordinal));
        return newest switch
        {
            null => new PromptEntry(prompt, null, false, Of(own).ToList()),
            { IsRevert: true } => new PromptEntry(prompt, null, true, Of(own).ToList()),
            _ => new PromptEntry(prompt, newest, false, Of(own).ToList())
        };
    }
}

/// <summary>Un ajuste del servidor: el valor de la base y el mío (que manda si existe).</summary>
public sealed record ServerSetting(string Key, string Label, string Hint, string? BaseValue, string? OwnValue)
{
    public string? Effective => OwnValue ?? BaseValue;
}

/// <summary>
/// Mis ajustes en el servidor (migración 014): proveedor, modelo, términos clave, retención del
/// audio. Sólo la capa propia: <b>nunca un secreto, nunca Pricing</b> (los precios son de la base y
/// sólo los toca un admin). El servidor también lo rechaza; aquí ni se ofrece.
/// </summary>
public sealed class ServerSettingsService(IDevLogApi api, DeviceAuthService auth)
{
    /// <summary>Los que el escritorio deja editar, en este orden.</summary>
    public static IReadOnlyList<(string Key, string Label, string Hint)> Editable { get; } =
    [
        ("Llm:Provider", "LLM provider", "Gemini or AzureFoundry. The server only accepts a model the shared settings already price."),
        ("Gemini:Model", "Gemini model", "Used when the provider is Gemini."),
        ("AzureFoundry:Deployment", "Azure AI Foundry deployment", "Used when the provider is AzureFoundry."),
        ("Deepgram:Keyterms", "Deepgram key terms", "Separated by ';'. Up to 100. With at least one, Deepgram charges an extra per minute."),
        ("Audio:RetentionDays", "Days the audio is kept in the cloud", "An integer from 0 to 365. With no value, 30. Applies to meetings that finish from now on.")
    ];

    /// <summary>Lo que se puede escribir en mi capa: ni secretos, ni precios, ni un Endpoint.</summary>
    public static bool IsAllowed(string key) =>
        !string.IsNullOrWhiteSpace(key) &&
        !SettingKeyPolicy.IsSecret(key) &&
        !key.StartsWith("Pricing:", StringComparison.OrdinalIgnoreCase) &&
        !key.EndsWith(":Endpoint", StringComparison.OrdinalIgnoreCase);

    public async Task<IReadOnlyList<ServerSetting>> LoadAsync(CancellationToken cancellationToken = default)
    {
        IReadOnlyList<ApiSetting> shared = await auth.CallAsync(token => api.GetSettingsAsync(token, 0, cancellationToken));
        IReadOnlyList<ApiSetting> mine = await auth.CallAsync(token => api.GetSettingsAsync(token, 1, cancellationToken));

        string? Find(IEnumerable<ApiSetting> rows, string key) =>
            rows.FirstOrDefault(row => string.Equals(row.Key, key, StringComparison.OrdinalIgnoreCase))?.Value;

        var result = Editable.Select(item => new ServerSetting(item.Key, item.Label, item.Hint, Find(shared, item.Key), Find(mine, item.Key))).ToList();

        // Lo propio que el escritorio no conoce (lo escribió el teléfono, o una versión más nueva)
        // también se muestra, para poder verlo y borrarlo.
        foreach (ApiSetting extra in mine.Where(row => IsAllowed(row.Key) && result.All(item => !string.Equals(item.Key, row.Key, StringComparison.OrdinalIgnoreCase))))
        {
            result.Add(new ServerSetting(extra.Key, extra.Key, "Written from another client.", Find(shared, extra.Key), extra.Value));
        }

        return result;
    }

    /// <summary>
    /// Guarda (o borra, con <paramref name="value"/> vacío) mi valor. Null si salió bien; si no, el
    /// motivo del servidor (400) en palabras.
    /// </summary>
    public async Task<string?> SaveAsync(string key, string? value, string? previousOwnValue, CancellationToken cancellationToken = default)
    {
        if (!IsAllowed(key)) return $"{key} cannot be saved from here (it is a secret, a price, or an endpoint).";

        string? trimmed = string.IsNullOrWhiteSpace(value) ? null : value.Trim();
        if (trimmed is null && previousOwnValue is null) return null;
        if (string.Equals(trimmed, previousOwnValue, StringComparison.Ordinal)) return null;

        try
        {
            await auth.CallAsync(token => api.SetSettingAsync(token, key, trimmed, cancellationToken));
            return null;
        }
        catch (ApiException exception) when (exception.Error is ApiError.NotFound && trimmed is null)
        {
            return null;
        }
        catch (ApiException exception) when (exception.Error is ApiError.Rejected rejected)
        {
            return $"{key}: {(string.IsNullOrWhiteSpace(rejected.Message) ? "the server rejected it." : rejected.Message.Trim().Trim('"'))}";
        }
    }
}

/// <summary>Una opción del selector de tipo de conversación. <see cref="PromptId"/> null = el de por defecto.</summary>
public sealed record ConversationTypeOption(string? PromptId, string Label)
{
    public override string ToString() => Label;
}

/// <summary>
/// Los tipos de conversación que se pueden elegir al grabar (Spec A, migración 019): el catálogo vivo
/// (los del código y los que crea un admin, sin los archivados) en el orden del servidor, precedidos
/// por "Default", que no manda <c>prompt_id</c> y deja que el servidor use
/// <c>Meetings:DefaultPromptId</c> del usuario (o el del worker).
/// </summary>
public sealed class ConversationTypesService(IDevLogApi api, DeviceAuthService auth)
{
    public const string DefaultSettingKey = "Meetings:DefaultPromptId";
    private const int EffectiveSettings = 2;

    public async Task<IReadOnlyList<ConversationTypeOption>> LoadAsync(CancellationToken cancellationToken = default)
    {
        IReadOnlyList<CatalogPrompt> catalog = await auth.CallAsync(token => api.GetPromptCatalogAsync(token, option: 0, cancellationToken));
        IReadOnlyList<ApiSetting> effective = await auth.CallAsync(token => api.GetSettingsAsync(token, EffectiveSettings, cancellationToken));
        string? defaultId = effective.FirstOrDefault(row => string.Equals(row.Key, DefaultSettingKey, StringComparison.OrdinalIgnoreCase))?.Value;
        return Build(catalog, defaultId);
    }

    /// <summary>Pura, para probarla sin red.</summary>
    public static IReadOnlyList<ConversationTypeOption> Build(IReadOnlyList<CatalogPrompt> catalog, string? defaultPromptId)
    {
        CatalogPrompt? chosenDefault = string.IsNullOrWhiteSpace(defaultPromptId)
            ? null
            : catalog.FirstOrDefault(prompt => string.Equals(prompt.PromptId, defaultPromptId.Trim(), StringComparison.OrdinalIgnoreCase));
        var options = new List<ConversationTypeOption>
        {
            // Un default archivado después de guardarlo cuenta como ninguno (así lo trata el servidor).
            new(null, chosenDefault is null ? "Default (the server's)" : $"Default ({NameOf(chosenDefault)})")
        };
        options.AddRange(catalog.Select(prompt => new ConversationTypeOption(prompt.PromptId, NameOf(prompt))));
        return options;
    }

    private static string NameOf(CatalogPrompt prompt) => string.IsNullOrWhiteSpace(prompt.Name) ? prompt.PromptId : prompt.Name;
}
