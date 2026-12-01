using MeetingAssistant.Core.Abstractions;
using MeetingAssistant.Core.Models;

namespace MeetingAssistant.Core.Services;

/// <summary>El login no está abierto (nunca se pidió, venció o se cerró): hay que pedir la contraseña.</summary>
public sealed class LoginRequiredException() : InvalidOperationException("Enter your DevLog password to continue.");

public sealed record UnlockResult(bool Unlocked, string Message)
{
    public bool IsAdmin { get; init; }
}

/// <summary>
/// El login del usuario para lo que un token de dispositivo no puede hacer (tipos de conversación y
/// prompts compartidos). Se pide la contraseña cuando hace falta (decisión del dueño, 2026-11-30): el
/// token vive sólo en memoria, a lo sumo 15 minutos, y nunca llega a disco ni al log. Es aparte de la
/// sesión del dispositivo: un 401 aquí cierra este login, no la sesión de la máquina.
/// </summary>
public sealed class UserLoginService
{
    public static readonly TimeSpan MaxLifetime = TimeSpan.FromMinutes(15);

    private readonly IDevLogApi _api;
    private readonly DeviceAuthService _auth;
    private readonly TimeProvider _time;
    private readonly object _sync = new();
    private OpenLogin? _open;

    public UserLoginService(IDevLogApi api, DeviceAuthService auth, TimeProvider? time = null)
    {
        _api = api;
        _auth = auth;
        _time = time ?? TimeProvider.System;
        auth.SignedOut += (_, _) => Lock();
        auth.SignedIn += (_, _) => Lock();
    }

    public bool IsUnlocked => Valid() is not null;

    /// <summary>Sólo para mostrar u ocultar: quien decide es el servidor, en cada llamada.</summary>
    public bool IsAdmin => Valid()?.IsAdmin == true;

    /// <summary>Olvida el login.</summary>
    public void Lock()
    {
        lock (_sync) _open = null;
    }

    /// <summary>Login con el usuario de esta máquina. <paramref name="password"/> se borra (ceros) pase lo que pase.</summary>
    public async Task<UnlockResult> UnlockAsync(char[] password, CancellationToken cancellationToken = default)
    {
        try
        {
            if (_auth.Current is not { } session) return new UnlockResult(false, "This machine is not signed in on the server.");
            if (password.Length == 0) return new UnlockResult(false, "Enter your password.");

            switch (await _api.LoginAsync(session.Username, password, cancellationToken))
            {
                case ApiResult<LoginResult>.Success { Value: var login }:
                    // Otro usuario, o la sesión cambió mientras tanto: ese token no es de esta máquina.
                    if (login.User.IdUser != session.IdUser || _auth.Current != session)
                    {
                        return new UnlockResult(false, "That login is not the user of this machine.");
                    }

                    DateTimeOffset now = _time.GetUtcNow();
                    DateTimeOffset expires = now + MaxLifetime;
                    if (login.ExpiresAt is { } server && server < expires) expires = server;
                    bool admin = string.Equals(login.User.Role, "admin", StringComparison.OrdinalIgnoreCase);
                    lock (_sync) _open = new OpenLogin(login.Token, expires, admin);
                    return new UnlockResult(true, string.Empty) { IsAdmin = admin };

                case ApiResult<LoginResult>.Failure { Error: ApiError.Unauthorized }:
                    return new UnlockResult(false, "Wrong password.");
                case ApiResult<LoginResult>.Failure { Error: ApiError.RateLimited }:
                    return new UnlockResult(false, "Too many attempts. Wait a few minutes and try again.");
                case ApiResult<LoginResult>.Failure failure:
                    return new UnlockResult(false, failure.Error.Describe());
                default:
                    throw new InvalidOperationException();
            }
        }
        finally
        {
            Array.Clear(password);
        }
    }

    /// <summary>
    /// Una llamada con el token del login: el valor o <see cref="ApiException"/>. Sin login abierto, o
    /// con un 401, <see cref="LoginRequiredException"/> (y en el 401 se olvida el login).
    /// </summary>
    public async Task<T> CallAsync<T>(Func<string, Task<ApiResult<T>>> call)
    {
        OpenLogin login = Valid() ?? throw new LoginRequiredException();
        ApiResult<T> answer = await call(login.Token);
        if (answer is ApiResult<T>.Failure { Error: ApiError.Unauthorized })
        {
            Lock();
            throw new LoginRequiredException();
        }

        return answer.GetOrThrow();
    }

    private OpenLogin? Valid()
    {
        lock (_sync)
        {
            if (_open is not null && _time.GetUtcNow() >= _open.ExpiresAt) _open = null;
            return _open;
        }
    }

    private sealed record OpenLogin(string Token, DateTimeOffset ExpiresAt, bool IsAdmin)
    {
        public override string ToString() => $"OpenLogin(expiresAt={ExpiresAt:o}, admin={IsAdmin}, token=[redacted])";
    }
}

public sealed record PromptTypeResult(bool Saved, string Message, CatalogPrompt? Prompt = null);

/// <summary>
/// Lo que sólo hace un admin con su login (DevLog 019): crear, renombrar, archivar y restaurar tipos de
/// conversación, y editar el texto compartido de un prompt. Cambia lo que ven todos los usuarios.
/// </summary>
public sealed class PromptAdminService(IDevLogApi api, UserLoginService login)
{
    /// <summary>Los límites del servidor (migración 019).</summary>
    public const int NameMax = 100;
    public const int DescriptionMax = 1000;
    public const int TextMax = 20_000;

    private const int CreateOption = 0;
    private const int RenameOption = 1;
    private const int ArchiveOption = 2;
    private const int RestoreOption = 3;

    /// <summary>Null si se puede guardar; si no, por qué. <paramref name="text"/> null = renombrar (el texto no cambia).</summary>
    public static string? Validate(string name, string description, string? text, bool creating)
    {
        if (string.IsNullOrWhiteSpace(name)) return "Give it a name.";
        if (name.Trim().Length > NameMax) return $"The name can have at most {NameMax} characters.";
        if (description.Trim().Length > DescriptionMax) return $"The description can have at most {DescriptionMax} characters.";
        if (!creating) return null;
        if (string.IsNullOrWhiteSpace(text)) return "Write the instructions for the AI.";
        return text.Length > TextMax ? $"The instructions can have at most {TextMax:N0} characters." : null;
    }

    public Task<PromptTypeResult> CreateAsync(string name, string description, string text, CancellationToken cancellationToken = default) =>
        Validate(name, description, text, creating: true) is { } problem
            ? Task.FromResult(new PromptTypeResult(false, problem))
            : WriteAsync(CreateOption, null, name.Trim(), description.Trim(), text, row => $"\"{row.Name}\" was created. Everyone can pick it.", cancellationToken);

    public Task<PromptTypeResult> RenameAsync(string promptId, string name, string description, CancellationToken cancellationToken = default) =>
        Validate(name, description, null, creating: false) is { } problem
            ? Task.FromResult(new PromptTypeResult(false, problem))
            : WriteAsync(RenameOption, promptId, name.Trim(), description.Trim(), null, row => $"Saved as \"{row.Name}\".", cancellationToken);

    public Task<PromptTypeResult> ArchiveAsync(string promptId, CancellationToken cancellationToken = default) =>
        WriteAsync(ArchiveOption, promptId, null, null, null, row => $"\"{row.Name}\" is archived: nobody can pick it. Its old reports stay.", cancellationToken);

    public Task<PromptTypeResult> RestoreAsync(string promptId, CancellationToken cancellationToken = default) =>
        WriteAsync(RestoreOption, promptId, null, null, null, row => $"\"{row.Name}\" can be picked again.", cancellationToken);

    public async Task<PromptSaveResult> SaveSharedAsync(PromptEntry entry, string version, string text, string? note, CancellationToken cancellationToken = default)
    {
        string name = version.Trim();
        if (name.Length == 0) return new PromptSaveResult(false, "Give this version a name.");
        if (string.IsNullOrWhiteSpace(text)) return new PromptSaveResult(false, "The prompt cannot be empty.");
        return await PromptLibraryService.SaveOfAsync(
            () => login.CallAsync(token => api.InsertPromptVersionAsync(
                token, entry.PromptId, entry.Catalog.Version, name, text, string.IsNullOrWhiteSpace(note) ? null : note.Trim(), shared: true, cancellationToken)),
            $"Saved as {name} for everyone who has no version of their own.");
    }

    public Task<PromptSaveResult> UseBuiltInSharedAsync(PromptEntry entry, CancellationToken cancellationToken = default) =>
        PromptLibraryService.SaveOfAsync(
            () => login.CallAsync(token => api.InsertPromptVersionAsync(token, entry.PromptId, entry.Catalog.Version, null, null, null, shared: true, cancellationToken)),
            $"The original ({entry.Catalog.Version}) is the shared text again.");

    private async Task<PromptTypeResult> WriteAsync(
        int option, string? promptId, string? name, string? description, string? text, Func<CatalogPrompt, string> done, CancellationToken cancellationToken)
    {
        try
        {
            CatalogPrompt row = await login.CallAsync(token => api.WritePromptTypeAsync(token, option, promptId, name, description, text, cancellationToken));
            return new PromptTypeResult(true, done(row), row);
        }
        catch (ApiException exception)
        {
            return new PromptTypeResult(false, exception.Error switch
            {
                ApiError.Forbidden => "Only an admin can manage conversation types.",
                ApiError.NotFound => "That conversation type no longer exists.",
                ApiError.Rejected { Message: { Length: > 0 } message } => message.Trim().Trim('"'),
                ApiError.Network => "Could not reach the server. It may or may not have been saved: refresh before trying again.",
                var error => error.Describe()
            });
        }
    }
}
