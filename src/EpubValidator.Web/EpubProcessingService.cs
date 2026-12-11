using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;

namespace EpubValidator.Web;

/// <summary>Instellingen uit de sectie "EpubService" (appsettings.json of omgevingsvariabelen).</summary>
public sealed class EpubServiceOptions
{
    /// <summary>Map waarin uploads en resultaten tijdelijk worden bewaard.</summary>
    public string WorkDirectory { get; set; } = Path.Combine(Path.GetTempPath(), "epub-work");

    /// <summary>Maximale grootte van één upload in megabytes.</summary>
    public int MaxUploadMegabytes { get; set; } = 200;

    /// <summary>Hoe lang een resultaat downloadbaar blijft voordat het wordt opgeruimd.</summary>
    public int RetentionMinutes { get; set; } = 60;

    /// <summary>
    /// Maximaal aantal uploads dat tegelijk verwerkt wordt. Valideren en converteren
    /// is CPU- en schijfintensief; deze grens voorkomt dat een handvol gelijktijdige
    /// uploads de server plat legt. Verzoeken daarboven wachten kort in de wachtrij
    /// en krijgen anders HTTP 429.
    /// </summary>
    public int MaxConcurrentConversions { get; set; } = 4;
}

public sealed record IssueDto(string Severity, string Code, string Message);

public sealed record MetadataDto(string? Creator, string? Title, string? Year, string? SourceVersion);

/// <summary>Antwoord van POST /api/process.</summary>
public sealed record ProcessResponse(
    string JobId,
    string OriginalName,
    // compliant | converted | converted-with-issues | not-compliant | broken | error
    string Status,
    string Summary,
    bool WasCompliant,
    bool Converted,
    bool IsCompliantNow,
    string? OutputName,
    string? DownloadUrl,
    MetadataDto Metadata,
    IReadOnlyList<IssueDto> IssuesBefore,
    IReadOnlyList<string> ConversionNotes,
    IReadOnlyList<IssueDto> IssuesAfter)
{
    /// <summary>Naam van het zip-bestand met boek, cover en log.</summary>
    public string? PackageName { get; init; }

    /// <summary>Naam van de cover-afbeelding in de zip, of null als het boek geen cover heeft.</summary>
    public string? CoverName { get; init; }

    /// <summary>URL voor een voorvertoning van de cover.</summary>
    public string? CoverUrl { get; init; }

    /// <summary>Naam van het conversielog in de zip.</summary>
    public string? LogName { get; init; }

    /// <summary>Aantal eerdere resultaten met dezelfde zip-naam die zijn vervangen.</summary>
    public int ReplacedPrevious { get; init; }
}

/// <summary>
/// Webvariant van de oorspronkelijke Program.cs: valideert een geüpload bestand,
/// converteert het zo nodig naar EPUB 3 en geeft het de standaardnaam
/// [schrijver]-[titel]-[jaartal]-[epub-versie].epub. Het resultaat wordt als zip
/// aangeboden met daarin het boek, de cover-afbeelding en een log van de verwerking.
/// De engine zelf (EpubValidatorEngine / EpubConverter / EpubFileNaming) is ongewijzigd.
/// </summary>
public sealed partial class EpubProcessingService
{
    private const string InputFileName = "input.epub";
    private const string OutputDirName = "out";
    private const string JobInfoFileName = "job.json";

    public static readonly string AppVersion =
        (typeof(EpubProcessingService).Assembly
            .GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
            .OfType<System.Reflection.AssemblyInformationalVersionAttribute>()
            .FirstOrDefault()?.InformationalVersion ?? "0.0.0")
        .Split('+')[0];

    private readonly EpubServiceOptions _options;
    private readonly ILogger<EpubProcessingService> _logger;
    private readonly object _jobLock = new();

    public EpubProcessingService(IOptions<EpubServiceOptions> options, ILogger<EpubProcessingService> logger)
    {
        _options = options.Value;
        _logger = logger;
        Directory.CreateDirectory(_options.WorkDirectory);
    }

    public string WorkDirectory => _options.WorkDirectory;

    public async Task<ProcessResponse> ProcessAsync(Stream upload, string originalFileName, bool convert, string lang, CancellationToken ct)
    {
        L.Lang = lang;
        var jobId = Guid.NewGuid().ToString("N");
        var jobDir = Path.Combine(_options.WorkDirectory, jobId);
        var outDir = Path.Combine(jobDir, OutputDirName);
        Directory.CreateDirectory(outDir);

        var inputPath = Path.Combine(jobDir, InputFileName);
        await using (var fs = File.Create(inputPath))
        {
            await upload.CopyToAsync(fs, ct);
        }

        try
        {
            var (response, bookPath) = Evaluate(jobId, inputPath, outDir, originalFileName, convert);
            if (bookPath is null)
            {
                DeleteQuietly(jobDir);
                return response;
            }
            return Package(jobId, jobDir, bookPath, response);
        }
        catch
        {
            DeleteQuietly(jobDir);
            throw;
        }
    }

    /// <summary>Valideren, zo nodig converteren en hernoemen. Geeft het pad van het resulterende boek, of null.</summary>
    private (ProcessResponse Response, string? BookPath) Evaluate(
        string jobId, string inputPath, string outDir, string originalFileName, bool convert)
    {
        // EpubFileNaming gebruikt de bestandsnaam van de invoer als terugval voor de
        // titel; daarom geven we de oorspronkelijke uploadnaam mee, niet "input.epub".
        var namingSource = Path.Combine(outDir, SafeOriginalName(originalFileName));

        var result = EpubValidatorEngine.Validate(inputPath);
        var before = ToDtos(result);
        var metadata = new MetadataDto(result.Creator, result.Title, result.PublicationYear, result.PackageVersion);

        // Al conform en niets automatisch te repareren (of alleen valideren): alleen hernoemen.
        if (result.IsEpub3Compliant && (!result.NeedsConversion || !convert))
        {
            var name = EpubFileNaming.BuildFileName(namingSource, result, result.PackageVersion ?? "3.0");
            var path = Path.Combine(outDir, name);
            File.Move(inputPath, path);
            return (new ProcessResponse(jobId, originalFileName, "compliant",
                L.T("SUM_COMPLIANT"),
                true, false, true, name, null, metadata, before, [], []), path);
        }

        if (!convert)
        {
            return (new ProcessResponse(jobId, originalFileName, "not-compliant",
                L.T("SUM_NOT_COMPLIANT"),
                false, false, false, null, null, metadata, before, [], []), null);
        }

        if (!result.CanAttemptConversion)
        {
            return (new ProcessResponse(jobId, originalFileName, "broken",
                L.T("SUM_BROKEN"),
                false, false, false, null, null, metadata, before, [], []), null);
        }

        // Het resultaat van de conversie is per definitie EPUB 3.
        var outputName = EpubFileNaming.BuildFileName(namingSource, result, "3.0");
        var outputPath = Path.Combine(outDir, outputName);

        List<string> notes;
        try
        {
            notes = EpubConverter.Convert(inputPath, outputPath, result);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Conversie mislukt voor {File}", originalFileName);
            return (new ProcessResponse(jobId, originalFileName, "error",
                L.T("SUM_CONVERT_FAILED", StripPaths(ex.Message)),
                false, false, false, null, null, metadata, before, [], []), null);
        }

        File.Delete(inputPath);
        var revalidated = EpubValidatorEngine.Validate(outputPath);
        var after = ToDtos(revalidated);

        var response = revalidated.IsEpub3Compliant
            ? new ProcessResponse(jobId, originalFileName, "converted",
                result.IsEpub3Compliant
                    ? L.T("SUM_REPAIRED")
                    : L.T("SUM_CONVERTED"),
                false, true, true, outputName, null, metadata, before, notes, after)
            : new ProcessResponse(jobId, originalFileName, "converted-with-issues",
                L.T("SUM_CONVERTED_WITH_ISSUES"),
                false, true, false, outputName, null, metadata, before, notes, after);
        return (response, outputPath);
    }

    /// <summary>
    /// Haalt de cover uit het boek, schrijft het log en verpakt alles in één zip.
    /// Een eerder resultaat met dezelfde zip-naam wordt verwijderd, zodat er geen dubbele ontstaan.
    /// </summary>
    private ProcessResponse Package(string jobId, string jobDir, string bookPath, ProcessResponse response)
    {
        var outDir = Path.GetDirectoryName(bookPath)!;
        var bookName = Path.GetFileName(bookPath);
        var baseName = Path.GetFileNameWithoutExtension(bookName);

        string? coverName = null;
        var cover = CoverExtractor.Extract(bookPath);
        if (cover is not null)
        {
            coverName = baseName + cover.Extension;
            File.WriteAllBytes(Path.Combine(outDir, coverName), cover.Data);
        }

        var logName = baseName + "-log.txt";
        var packageName = baseName + ".zip";
        var packagePath = Path.Combine(outDir, packageName);

        using (var zip = ZipFile.Open(packagePath, ZipArchiveMode.Create))
        {
            // Bewust overal deflate: Archiefhulpprogramma op macOS blijft hangen op grotere
            // ongecomprimeerde ("stored") entries, ook al is de zip technisch correct.
            zip.CreateEntryFromFile(bookPath, bookName, CompressionLevel.Optimal);
            if (coverName is not null)
                zip.CreateEntryFromFile(Path.Combine(outDir, coverName), coverName, CompressionLevel.Optimal);

            var entry = zip.CreateEntry(logName, CompressionLevel.Optimal);
            using var writer = new StreamWriter(entry.Open(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
            writer.Write(BuildLog(response, bookName, coverName));
        }

        // Het losse boek is nu overbodig; de cover blijft staan voor de voorvertoning.
        File.Delete(bookPath);

        int replaced;
        lock (_jobLock)
        {
            replaced = RemoveJobsWithPackage(packageName, exceptJobId: jobId);
            SaveJobInfo(jobDir, new JobInfo(packageName, coverName));
        }
        if (replaced > 0)
            _logger.LogInformation("{Count} eerder resultaat/resultaten voor {Package} vervangen", replaced, packageName);

        return response with
        {
            DownloadUrl = DownloadUrl(jobId),
            PackageName = packageName,
            CoverName = coverName,
            CoverUrl = coverName is null ? null : $"api/cover/{jobId}",
            LogName = logName,
            ReplacedPrevious = replaced,
        };
    }

    private int RemoveJobsWithPackage(string packageName, string exceptJobId)
    {
        var removed = 0;
        foreach (var dir in Directory.EnumerateDirectories(_options.WorkDirectory))
        {
            if (Path.GetFileName(dir) == exceptJobId) continue;
            var info = LoadJobInfo(dir);
            if (info is not null && string.Equals(info.OutputName, packageName, StringComparison.OrdinalIgnoreCase))
            {
                DeleteQuietly(dir);
                removed++;
            }
        }
        return removed;
    }

    private static string BuildLog(ProcessResponse r, string bookName, string? coverName)
    {
        var sb = new StringBuilder();
        void Line(string text = "") => sb.Append(text).Append("\r\n");
        void Field(string label, string value) => Line($"{label}: {value}");
        void Issues(string title, IReadOnlyList<IssueDto> issues)
        {
            Line(title);
            if (issues.Count == 0) Line("  " + L.T("LOG_NO_FINDINGS"));
            foreach (var i in issues) Line($"  [{L.T("SEV_" + i.Severity)}] {i.Code}: {i.Message}");
            Line();
        }

        Line(L.T("LOG_TITLE", AppVersion));
        Line(new string('=', 60));
        Field(L.T("LOG_DATETIME"), $"{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss zzz}");
        Field(L.T("LOG_ORIGINAL"), r.OriginalName);
        Field(L.T("LOG_RESULT"), bookName);
        Field(L.T("LOG_COVER"), coverName ?? L.T("LOG_NO_COVER"));
        Field(L.T("LOG_STATUS"), r.Status);
        Field(L.T("LOG_SUMMARY"), r.Summary);
        Line();
        Line(L.T("LOG_METADATA"));
        Field("  " + L.T("LOG_CREATOR"), r.Metadata.Creator ?? "-");
        Field("  " + L.T("LOG_TITLE_META"), r.Metadata.Title ?? "-");
        Field("  " + L.T("LOG_YEAR"), r.Metadata.Year ?? "-");
        Field("  " + L.T("LOG_SOURCEVERSION"), r.Metadata.SourceVersion is { } v ? "EPUB " + v : "-");
        Line();
        Issues(L.T("LOG_FINDINGS_BEFORE"), r.IssuesBefore);
        if (r.Converted)
        {
            Line(L.T("LOG_CONVERSION_STEPS"));
            if (r.ConversionNotes.Count == 0) Line("  " + L.T("LOG_NONE"));
            foreach (var n in r.ConversionNotes) Line($"  - {n}");
            Line();
            Issues(L.T("LOG_FINDINGS_AFTER"), r.IssuesAfter);
        }
        return sb.ToString();
    }

    /// <summary>Geeft het pad en de downloadnaam van de zip, of null als die niet (meer) bestaat.</summary>
    public (string Path, string FileName)? GetDownload(string jobId) =>
        GetJobFile(jobId, info => info.OutputName);

    /// <summary>Geeft het pad en de naam van de cover-afbeelding, of null.</summary>
    public (string Path, string FileName)? GetCover(string jobId) =>
        GetJobFile(jobId, info => info.CoverName);

    private (string Path, string FileName)? GetJobFile(string jobId, Func<JobInfo, string?> select)
    {
        if (!JobIdRegex().IsMatch(jobId)) return null;

        var jobDir = Path.Combine(_options.WorkDirectory, jobId);
        var name = LoadJobInfo(jobDir) is { } info ? select(info) : null;
        if (name is null) return null;

        // De naam komt uit ons eigen job.json, maar we laten nooit iets buiten de jobmap toe.
        var path = Path.Combine(jobDir, OutputDirName, Path.GetFileName(name));
        return File.Exists(path) ? (path, name) : null;
    }

    /// <summary>Verwijdert jobmappen die ouder zijn dan de bewaartermijn.</summary>
    public int CleanupExpired()
    {
        var cutoff = DateTime.UtcNow.AddMinutes(-_options.RetentionMinutes);
        var removed = 0;
        foreach (var dir in Directory.EnumerateDirectories(_options.WorkDirectory))
        {
            if (Directory.GetCreationTimeUtc(dir) < cutoff)
            {
                DeleteQuietly(dir);
                removed++;
            }
        }
        return removed;
    }

    private static string DownloadUrl(string jobId) => $"api/download/{jobId}";

    private static string SafeOriginalName(string name)
    {
        var fileName = Path.GetFileName(name.Replace('\\', '/'));
        return string.IsNullOrWhiteSpace(fileName) ? "onbekend.epub" : fileName;
    }

    private List<IssueDto> ToDtos(ValidationResult result) =>
        result.Issues
            .OrderByDescending(i => i.Severity)
            .Select(i => new IssueDto(i.Severity.ToString().ToLowerInvariant(), i.Code, StripPaths(i.Message)))
            .ToList();

    /// <summary>Interne serverpaden horen niet in de uitvoer naar de browser.</summary>
    private string StripPaths(string message) =>
        message.Replace(_options.WorkDirectory, "…");

    private static void SaveJobInfo(string jobDir, JobInfo info) =>
        File.WriteAllText(Path.Combine(jobDir, JobInfoFileName), JsonSerializer.Serialize(info));

    private static JobInfo? LoadJobInfo(string jobDir)
    {
        try
        {
            var path = Path.Combine(jobDir, JobInfoFileName);
            return File.Exists(path) ? JsonSerializer.Deserialize<JobInfo>(File.ReadAllText(path)) : null;
        }
        catch (Exception ex) when (ex is IOException or JsonException)
        {
            return null;
        }
    }

    private void DeleteQuietly(string dir)
    {
        try { Directory.Delete(dir, recursive: true); }
        catch (Exception ex) { _logger.LogDebug(ex, "Kon {Dir} niet verwijderen", dir); }
    }

    /// <summary>OutputName is de naam van de zip; CoverName die van de losse cover-afbeelding.</summary>
    private sealed record JobInfo(string OutputName, string? CoverName = null);

    [GeneratedRegex("^[0-9a-f]{32}$")]
    private static partial Regex JobIdRegex();
}

/// <summary>Ruimt periodiek verlopen resultaten op.</summary>
public sealed class CleanupService(EpubProcessingService service, ILogger<CleanupService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(5));
        do
        {
            try
            {
                var removed = service.CleanupExpired();
                if (removed > 0) logger.LogInformation("{Count} verlopen resultaat/resultaten opgeruimd", removed);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Opruimen mislukt");
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
