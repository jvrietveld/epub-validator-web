using EpubValidator.Web;
using Microsoft.AspNetCore.Http.Features;

// ---------------------------------------------------------------------------
// EpubValidator.Web - webservice rond de bestaande EpubValidator-engine.
//   GET  /                     uploadpagina (wwwroot/index.html)
//   POST /api/process          multipart: file=<epub>, mode=convert|validate
//   GET  /api/download/{id}    zip met het (geconverteerde/hernoemde) boek, de cover en het log
//   GET  /api/cover/{id}       voorvertoning van de cover-afbeelding
//   GET  /health               eenvoudige health check
// ---------------------------------------------------------------------------

var builder = WebApplication.CreateBuilder(args);

builder.Services.Configure<EpubServiceOptions>(builder.Configuration.GetSection("EpubService"));
var options = builder.Configuration.GetSection("EpubService").Get<EpubServiceOptions>() ?? new EpubServiceOptions();
var maxBytes = (long)options.MaxUploadMegabytes * 1024 * 1024;

builder.WebHost.ConfigureKestrel(k => k.Limits.MaxRequestBodySize = maxBytes + 1024 * 1024);
builder.Services.Configure<FormOptions>(f => f.MultipartBodyLengthLimit = maxBytes);

builder.Services.AddSingleton<EpubProcessingService>();
builder.Services.AddHostedService<CleanupService>();

var app = builder.Build();

app.UseDefaultFiles();
app.UseStaticFiles();

app.MapGet("/health", () => Results.Ok(new { status = "ok" }));

app.MapGet("/api/config", () => Results.Ok(new
{
    maxUploadMegabytes = options.MaxUploadMegabytes,
    retentionMinutes = options.RetentionMinutes,
    version = EpubProcessingService.AppVersion
}));

app.MapPost("/api/process", async (HttpRequest request, EpubProcessingService service, ILogger<Program> logger, CancellationToken ct) =>
{
    if (!request.HasFormContentType)
        return Results.BadRequest(new { error = "Verwacht een multipart/form-data upload." });

    IFormCollection form;
    try
    {
        form = await request.ReadFormAsync(ct);
    }
    catch (Exception ex) when (ex is InvalidDataException or BadHttpRequestException)
    {
        return Results.Problem(
            $"Upload te groot of ongeldig (maximaal {options.MaxUploadMegabytes} MB).",
            statusCode: StatusCodes.Status413PayloadTooLarge);
    }

    var file = form.Files.GetFile("file");
    if (file is null || file.Length == 0)
        return Results.BadRequest(new { error = "Geen bestand ontvangen." });

    if (!file.FileName.EndsWith(".epub", StringComparison.OrdinalIgnoreCase))
        return Results.BadRequest(new { error = "Alleen .epub-bestanden worden geaccepteerd." });

    var convert = !string.Equals(form["mode"], "validate", StringComparison.OrdinalIgnoreCase);

    try
    {
        await using var stream = file.OpenReadStream();
        var response = await service.ProcessAsync(stream, file.FileName, convert, ct);
        logger.LogInformation("{File}: {Status} -> {Output}", file.FileName, response.Status, response.OutputName);
        return Results.Ok(response);
    }
    catch (Exception ex)
    {
        logger.LogError(ex, "Verwerken van {File} mislukt", file.FileName);
        return Results.Problem("Er ging iets onverwachts mis bij het verwerken van het bestand.");
    }
});

app.MapGet("/api/download/{jobId}", (string jobId, EpubProcessingService service) =>
{
    var download = service.GetDownload(jobId);
    return download is { } d
        ? Results.File(d.Path, "application/zip", d.FileName)
        : Results.NotFound(new { error = "Bestand niet (meer) beschikbaar." });
});

app.MapGet("/api/cover/{jobId}", (string jobId, EpubProcessingService service, HttpContext http) =>
{
    if (service.GetCover(jobId) is not { } c || CoverExtractor.MediaTypeFor(c.FileName) is not { } mediaType)
        return Results.NotFound();

    // De afbeelding komt uit een onbekend boek; een SVG mag nooit scripts uitvoeren op dit domein.
    http.Response.Headers.ContentSecurityPolicy = "default-src 'none'; style-src 'unsafe-inline'; sandbox";
    http.Response.Headers.XContentTypeOptions = "nosniff";
    return Results.File(c.Path, mediaType);
});

app.Run();
