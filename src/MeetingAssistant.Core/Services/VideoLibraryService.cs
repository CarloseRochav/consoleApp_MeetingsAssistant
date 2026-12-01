using System.Globalization;
using MeetingAssistant.Core.Abstractions;
using MeetingAssistant.Core.Models;

namespace MeetingAssistant.Core.Services;

/// <summary>Mis videos en la nube y el espacio que ocupan.</summary>
public sealed record VideoLibrary(IReadOnlyList<VideoRow> Videos, VideoUsage Usage);

/// <summary>Los videos del teléfono, por la API (DevLog 015 y 020): listar, ver y borrar.</summary>
public sealed class VideoLibraryService(IDevLogApi api, DeviceAuthService auth)
{
    public const int ListLimit = 200;

    public async Task<VideoLibrary> LoadAsync(CancellationToken cancellationToken = default)
    {
        IReadOnlyList<VideoRow> videos = await auth.CallAsync(token => api.GetVideosAsync(token, ListLimit, cancellationToken));
        VideoUsage usage = await auth.CallAsync(token => api.GetVideoUsageAsync(token, cancellationToken));
        return new VideoLibrary(videos, usage);
    }

    /// <summary>Null si el video ya no está.</summary>
    public async Task<VideoLink?> GetLinkAsync(long idVideo, CancellationToken cancellationToken = default)
    {
        try
        {
            return await auth.CallAsync(token => api.GetVideoLinkAsync(token, idVideo, cancellationToken));
        }
        catch (ApiException exception) when (exception.Error is ApiError.NotFound)
        {
            return null;
        }
    }

    /// <summary>Null si el video no tiene hoja de miniaturas: la línea de tiempo funciona sin ella.</summary>
    public async Task<VideoThumbsLink?> GetThumbsAsync(long idVideo, CancellationToken cancellationToken = default)
    {
        try
        {
            return await auth.CallAsync(token => api.GetVideoThumbsLinkAsync(token, idVideo, cancellationToken));
        }
        catch (ApiException exception) when (exception.Error is ApiError.NotFound)
        {
            return null;
        }
    }

    /// <summary>Borrado para siempre. Que ya no esté cuenta como borrado.</summary>
    public async Task DeleteAsync(long idVideo, CancellationToken cancellationToken = default)
    {
        try
        {
            await auth.CallAsync(token => api.DeleteVideoAsync(token, idVideo, cancellationToken));
        }
        catch (ApiException exception) when (exception.Error is ApiError.NotFound)
        {
            // Lo borró otro cliente.
        }
    }
}

/// <summary>Cómo se escriben los datos de un video en la UI.</summary>
public static class VideoText
{
    private static readonly CultureInfo Display = CultureInfo.GetCultureInfo("en-US");

    public static string Title(VideoRow video) => string.IsNullOrWhiteSpace(video.Name)
        ? $"Video of {video.When.ToLocalTime().ToString("MMM d, yyyy, HH:mm", Display)}"
        : video.Name.Trim();

    public static string Bytes(long bytes)
    {
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        double value = Math.Max(0, bytes);
        int unit = 0;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }

        return value.ToString(unit < 2 ? "0" : "0.0", Display) + " " + units[unit];
    }

    /// <summary>"4:07" o "1:02:09".</summary>
    public static string Duration(TimeSpan time)
    {
        if (time < TimeSpan.Zero) time = TimeSpan.Zero;
        return time.TotalHours >= 1
            ? $"{(int)time.TotalHours}:{time.Minutes:00}:{time.Seconds:00}"
            : $"{time.Minutes}:{time.Seconds:00}";
    }
}

/// <summary>La cuadrícula de una hoja de miniaturas: qué cuadro toca a cada segundo y dónde está.</summary>
public sealed record VideoThumbGrid(int IntervalSeconds, int FrameWidth, int FrameHeight, int Columns, int Count)
{
    /// <summary>Null si el servidor mandó una cuadrícula que no se puede usar.</summary>
    public static VideoThumbGrid? From(VideoThumbsLink link) =>
        link.IntervalSeconds > 0 && link.FrameWidth > 0 && link.FrameHeight > 0 && link.Columns > 0 && link.Count > 0
            ? new VideoThumbGrid(link.IntervalSeconds, link.FrameWidth, link.FrameHeight, link.Columns, link.Count)
            : null;

    public int IndexAt(TimeSpan position) =>
        (int)Math.Clamp(Math.Floor(Math.Max(0, position.TotalSeconds) / IntervalSeconds), 0, Count - 1);

    public (int X, int Y) OriginOf(int index) => (index % Columns * FrameWidth, index / Columns * FrameHeight);
}

/// <summary>Cuándo pedir otro enlace de reproducción (las mismas reglas que la web).</summary>
public static class MediaLinkSchedule
{
    /// <summary>Se renueva un minuto antes de vencer; nunca en menos de 5 s (un reloj corrido no hace un bucle).</summary>
    public static TimeSpan RenewIn(DateTimeOffset expiresAt, DateTimeOffset now)
    {
        TimeSpan delay = expiresAt - now - TimeSpan.FromMinutes(1);
        return delay < TimeSpan.FromSeconds(5) ? TimeSpan.FromSeconds(5) : delay;
    }

    /// <summary>Un error muy cerca de la última renovación es del archivo, no del enlace: no se reintenta.</summary>
    public static bool MayRenewAfterError(DateTimeOffset lastRenewal, DateTimeOffset now) => now - lastRenewal >= TimeSpan.FromSeconds(10);

    /// <summary>Al volver de una suspensión con el enlace vencido (o por vencer).</summary>
    public static bool IsStale(DateTimeOffset expiresAt, DateTimeOffset now) => now > expiresAt - TimeSpan.FromSeconds(5);
}
