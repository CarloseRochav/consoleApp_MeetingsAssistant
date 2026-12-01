using System.Net;
using System.Text.Json;
using MeetingAssistant.Core.Abstractions;
using MeetingAssistant.Core.Models;
using MeetingAssistant.Core.Services;
using MeetingAssistant.Infrastructure.Api;

/// <summary>--verify-videos: la lista, los enlaces, la hoja de miniaturas y el borrado, sin red.</summary>
internal static class VideoSelfTest
{
    public static async Task<int> RunAsync()
    {
        Console.WriteLine("=== Videos (transporte falso) ===");
        var checks = new Checks("--verify-videos");

        // --- Las formas de la API
        var handler = new FakeHttpHandler();
        var client = new DevLogApiClient(new HttpClient(handler), "https://api.test");
        handler.Respond = (_, _) => FakeHttpHandler.Json(HttpStatusCode.OK,
            """[{"idVideo":16,"idDevice":7,"blob_name":"u1/x.mp4","status":"ready","name":"","quality":"720p","duration_seconds":114,"recorded_at":"2026-11-25T05:00:00Z","declared_bytes":50,"size_bytes":60,"created_at":"2026-11-25T05:02:00Z","upload_expires_at":"2026-11-25T08:02:00Z","thumbs_count":23},{"idVideo":17,"status":"awaiting_upload","name":"Demo","quality":"","duration_seconds":null,"recorded_at":null,"declared_bytes":50,"size_bytes":null,"created_at":"2026-11-25T05:02:00Z","upload_expires_at":"2026-11-25T08:02:00Z","thumbs_count":null}]""");
        ApiResult<IReadOnlyList<VideoRow>> listed = await client.GetVideosAsync("dlg_token", 200);
        using (JsonDocument body = JsonDocument.Parse(handler.Requests[^1].Body))
        {
            checks.Check("listar: POST a Videos/Select_Videos, option 0 y limit, con el token del dispositivo",
                handler.Requests[^1].Url.EndsWith("/Videos/Select_Videos") && body.RootElement.GetProperty("option").GetInt32() == 0 &&
                body.RootElement.GetProperty("limit").GetInt32() == 200 && handler.Requests[^1].Headers.GetValueOrDefault("Authorization") == "Bearer dlg_token");
        }

        IReadOnlyList<VideoRow> rows = listed is ApiResult<IReadOnlyList<VideoRow>>.Success ok ? ok.Value : [];
        checks.Check("se leen los dos: listo con hoja, y subiendo sin hoja",
            rows.Count == 2 && rows[0] is { IsReady: true, HasThumbs: true, Bytes: 60 } && rows[1] is { IsReady: false, HasThumbs: false, Bytes: 50 });
        checks.Check("sin nombre, el título es la fecha; con nombre, el nombre",
            rows.Count == 2 && VideoText.Title(rows[0]).StartsWith("Video of ") && VideoText.Title(rows[1]) == "Demo");

        handler.Respond = (_, _) => FakeHttpHandler.Json(HttpStatusCode.OK, """{"v_id":16}""");
        await client.DeleteVideoAsync("dlg_token", 16);
        using (JsonDocument body = JsonDocument.Parse(handler.Requests[^1].Body))
        {
            checks.Check("borrar: InsertUpdate_Videos option 2 con ese idVideo",
                handler.Requests[^1].Url.EndsWith("/Videos/InsertUpdate_Videos") && body.RootElement.GetProperty("option").GetInt32() == 2 &&
                body.RootElement.GetProperty("idVideo").GetInt64() == 16);
        }

        var videoLink = new VideoLink(16, "https://s/v.mp4?sig=SECRET", DateTimeOffset.UtcNow);
        var thumbsLink = new VideoThumbsLink(16, "https://s/t.jpg?sig=SECRET", DateTimeOffset.UtcNow, 10, 5, 160, 90, 10, 23);
        checks.Check("los ToString no muestran los enlaces", !videoLink.ToString().Contains("SECRET") && !thumbsLink.ToString().Contains("SECRET"));

        // --- El servicio
        var api = new FakeDevLogApi();
        var store = new MemoryDeviceSessionStore { Stored = new DeviceSession(FakeDevLogApi.GoodToken, 7, 1, "carlos", "PC") };
        var auth = new DeviceAuthService(api, store, "PC");
        auth.Restore();
        var videos = new VideoLibraryService(api, auth);
        api.VideoLinkAnswer = new ApiError.NotFound();
        checks.Check("un video que ya no está → enlace null", await videos.GetLinkAsync(16) is null);
        api.VideoThumbsAnswer = new ApiError.NotFound();
        checks.Check("sin hoja → null, no un error", await videos.GetThumbsAsync(16) is null);
        api.VideoDeleteAnswer = new ApiError.NotFound();
        bool deletedTwice = true;
        try
        {
            await videos.DeleteAsync(16);
        }
        catch (ApiException)
        {
            deletedTwice = false;
        }

        checks.Check("borrar uno ya borrado no es un error", deletedTwice);
        api.VideoDeleteAnswer = new ApiError.Network("x");
        bool failed = false;
        try
        {
            await videos.DeleteAsync(16);
        }
        catch (ApiException)
        {
            failed = true;
        }

        checks.Check("borrar sin red sí lo es", failed);

        // --- La cuadrícula
        VideoThumbGrid? grid = VideoThumbGrid.From(thumbsLink);
        checks.Check("segundo 0 → cuadro 0; 4,9 → 0; 5 → 1",
            grid is not null && grid.IndexAt(TimeSpan.Zero) == 0 && grid.IndexAt(TimeSpan.FromSeconds(4.9)) == 0 && grid.IndexAt(TimeSpan.FromSeconds(5)) == 1);
        checks.Check("más allá del final → el último; negativo → el primero",
            grid is not null && grid.IndexAt(TimeSpan.FromHours(9)) == 22 && grid.IndexAt(TimeSpan.FromSeconds(-3)) == 0);
        checks.Check("el cuadro 12 está en la columna 2 de la segunda fila", grid?.OriginOf(12) == (320, 90));
        checks.Check("una cuadrícula imposible (columnas 0) → null", VideoThumbGrid.From(thumbsLink with { Columns = 0 }) is null);

        // --- La renovación del enlace
        DateTimeOffset now = DateTimeOffset.UtcNow;
        checks.Check("se renueva un minuto antes de vencer", MediaLinkSchedule.RenewIn(now.AddMinutes(15), now) == TimeSpan.FromMinutes(14));
        checks.Check("ya vencido: espera 5 s, no un bucle", MediaLinkSchedule.RenewIn(now.AddMinutes(-3), now) == TimeSpan.FromSeconds(5));
        checks.Check("un error a los 3 s no renueva; a los 11 sí",
            !MediaLinkSchedule.MayRenewAfterError(now, now.AddSeconds(3)) && MediaLinkSchedule.MayRenewAfterError(now, now.AddSeconds(11)));
        checks.Check("tras una suspensión el enlace está vencido", MediaLinkSchedule.IsStale(now, now.AddHours(1)) && !MediaLinkSchedule.IsStale(now.AddMinutes(5), now));

        // --- La descarga de la hoja
        var downloader = new SignedDownloader(new HttpClient(handler));
        handler.Respond = (_, _) => new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(new byte[1000]) };
        checks.Check("baja la hoja entera", (await downloader.DownloadAsync("https://s/t.jpg?sig=x", 1000))?.Length == 1000);
        checks.Check("más grande que el límite → null", await downloader.DownloadAsync("https://s/t.jpg?sig=x", 999) is null);
        int before = handler.Requests.Count;
        checks.Check("http:// se rechaza sin pedir nada", await downloader.DownloadAsync("http://s/t.jpg?sig=x", 1000) is null && handler.Requests.Count == before);
        handler.Respond = (_, _) => throw new HttpRequestException("https://s/t.jpg?sig=SECRET");
        checks.Check("sin red → null, sin lanzar (la excepción llevaría el enlace)", await downloader.DownloadAsync("https://s/t.jpg?sig=x", 1000) is null);

        // --- Textos
        checks.Check("tamaños: 512 B, 57.0 MB, 1.8 GB",
            VideoText.Bytes(512) == "512 B" && VideoText.Bytes(57L << 20) == "57.0 MB" && VideoText.Bytes((long)(1.8 * (1L << 30))) == "1.8 GB");
        checks.Check("duraciones: 4:07 y 1:02:09",
            VideoText.Duration(TimeSpan.FromSeconds(247)) == "4:07" && VideoText.Duration(new TimeSpan(1, 2, 9)) == "1:02:09");

        return checks.Finish();
    }
}
