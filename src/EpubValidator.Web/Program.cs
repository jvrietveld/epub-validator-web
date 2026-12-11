using System.Threading.RateLimiting;
using EpubValidator;
using EpubValidator.Web;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.RateLimiting;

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

// Begrens het aantal gelijktijdige (CPU-/schijfintensieve) verwerkingen. Dit is de
// belangrijkste rem tegen overbelasting, ook op een intern netwerk.
builder.Services.AddRateLimiter(rl =>
{
    rl.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    rl.AddConcurrencyLimiter("process", c =>
    {
        c.PermitLimit = Math.Max(1, options.MaxConcurrentConversions);
        c.QueueLimit = Math.Max(1, options.MaxConcurrentConversions) * 2;
        c.QueueProcessingOrder = QueueProcessingOrder.OldestFirst;
    });
});

var app = builder.Build();

app.UseRateLimiter();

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
    var lang = request.Query["lang"].ToString();
    L.Lang = lang;

    if (!request.HasFormContentType)
        return Results.BadRequest(new { error = L.T("ERR_EXPECT_MULTIPART") });

    IFormCollection form;
    try
    {
        form = await request.ReadFormAsync(ct);
    }
    catch (Exception ex) when (ex is InvalidDataException or BadHttpRequestException)
    {
        return Results.Problem(
            L.T("ERR_UPLOAD_TOO_LARGE", options.MaxUploadMegabytes),
            statusCode: StatusCodes.Status413PayloadTooLarge);
    }

    var file = form.Files.GetFile("file");
    if (file is null || file.Length == 0)
        return Results.BadRequest(new { error = L.T("ERR_NO_FILE") });

    if (!file.FileName.EndsWith(".epub", StringComparison.OrdinalIgnoreCase))
        return Results.BadRequest(new { error = L.T("ERR_NOT_EPUB") });

    var convert = !string.Equals(form["mode"], "validate", StringComparison.OrdinalIgnoreCase);

    try
    {
        await using var stream = file.OpenReadStream();
        var response = await service.ProcessAsync(stream, file.FileName, convert, lang, ct);
        logger.LogInformation("{File}: {Status} -> {Output}", file.FileName, response.Status, response.OutputName);
        return Results.Ok(response);
    }
    catch (Exception ex)
    {
        logger.LogError(ex, "Verwerken van {File} mislukt", file.FileName);
        return Results.Problem(L.T("ERR_PROCESS_FAILED"));
    }
}).RequireRateLimiting("process");

app.MapGet("/api/download/{jobId}", (string jobId, EpubProcessingService service, HttpRequest request) =>
{
    L.Lang = request.Query["lang"].ToString();
    var download = service.GetDownload(jobId);
    return download is { } d
        ? Results.File(d.Path, "application/zip", d.FileName)
        : Results.NotFound(new { error = L.T("ERR_DOWNLOAD_GONE") });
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
