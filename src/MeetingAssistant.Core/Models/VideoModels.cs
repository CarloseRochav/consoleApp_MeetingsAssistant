using System.Text.Json.Serialization;

namespace MeetingAssistant.Core.Models;

// Los videos que graba el teléfono (DevLog migraciones 015 y 020): el escritorio los lista, los
// reproduce y los borra; no sube ninguno. Los enlaces son credenciales: nunca en un ToString ni en
// el log.

/// <summary>Una fila de Videos/Select_Videos.</summary>
public sealed record VideoRow(
    [property: JsonPropertyName("idVideo")] long IdVideo,
    [property: JsonPropertyName("status")] string Status,
    [property: JsonPropertyName("name")] string? Name,
    [property: JsonPropertyName("quality")] string? Quality,
    [property: JsonPropertyName("duration_seconds")] int? DurationSeconds,
    [property: JsonPropertyName("recorded_at")] DateTimeOffset? RecordedAt,
    [property: JsonPropertyName("declared_bytes")] long DeclaredBytes,
    [property: JsonPropertyName("size_bytes")] long? SizeBytes,
    [property: JsonPropertyName("created_at")] DateTimeOffset CreatedAt,
    [property: JsonPropertyName("upload_expires_at")] DateTimeOffset UploadExpiresAt,
    [property: JsonPropertyName("thumbs_count")] int? ThumbsCount)
{
    public bool IsReady => string.Equals(Status, "ready", StringComparison.OrdinalIgnoreCase);

    public bool HasThumbs => ThumbsCount > 0;

    /// <summary>El tamaño real una vez confirmado; mientras sube, el que declaró el teléfono.</summary>
    public long Bytes => SizeBytes ?? DeclaredBytes;

    public DateTimeOffset When => RecordedAt ?? CreatedAt;
}

/// <summary>Videos/Select_Video_Usage.</summary>
public sealed record VideoUsage(
    [property: JsonPropertyName("used_bytes")] long UsedBytes,
    [property: JsonPropertyName("reserved_bytes")] long ReservedBytes,
    [property: JsonPropertyName("quota_bytes")] long QuotaBytes,
    [property: JsonPropertyName("has_own_quota")] bool HasOwnQuota,
    [property: JsonPropertyName("video_count")] int VideoCount,
    [property: JsonPropertyName("free_bytes")] long FreeBytes,
    [property: JsonPropertyName("warn")] bool Warn);

/// <summary>Videos/Select_Video_Link: un enlace de sólo lectura, 15 minutos. Es una credencial.</summary>
public sealed record VideoLink(
    [property: JsonPropertyName("idVideo")] long IdVideo,
    [property: JsonPropertyName("url")] string Url,
    [property: JsonPropertyName("expiresAt")] DateTimeOffset ExpiresAt)
{
    public override string ToString() => $"VideoLink(idVideo={IdVideo}, expiresAt={ExpiresAt:o}, url=[redacted])";
}

/// <summary>
/// Videos/Select_Video_Thumbs_Link: un JPEG con los cuadros en filas de <see cref="Columns"/>, de
/// izquierda a derecha y de arriba abajo; el cuadro i es el segundo i × <see cref="IntervalSeconds"/>.
/// El enlace es una credencial.
/// </summary>
public sealed record VideoThumbsLink(
    [property: JsonPropertyName("idVideo")] long IdVideo,
    [property: JsonPropertyName("url")] string Url,
    [property: JsonPropertyName("expiresAt")] DateTimeOffset ExpiresAt,
    [property: JsonPropertyName("sizeBytes")] long SizeBytes,
    [property: JsonPropertyName("intervalSeconds")] int IntervalSeconds,
    [property: JsonPropertyName("frameWidth")] int FrameWidth,
    [property: JsonPropertyName("frameHeight")] int FrameHeight,
    [property: JsonPropertyName("columns")] int Columns,
    [property: JsonPropertyName("count")] int Count)
{
    public override string ToString() => $"VideoThumbsLink(idVideo={IdVideo}, count={Count}, url=[redacted])";
}
