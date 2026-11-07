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
    IReadOnlyList<IssueDto> IssuesAfter);

/// <summary>
/// Webvariant van de oorspronkelijke Program.cs: valideert een geüpload bestand,
/// converteert het zo nodig naar EPUB 3 en geeft het de standaardnaam
/// [schrijver]-[titel]-[jaartal]-[epub-versie].epub. De engine zelf
/// (EpubValidatorEngine / EpubConverter / EpubFileNaming) is ongewijzigd.
/// </summary>
public sealed partial class EpubProcessingService
{
    private const string InputFileName = "input.epub";
    private const string OutputDirName = "out";
    private const string JobInfoFileName = "job.json";

    private readonly EpubServiceOptions _options;
    private readonly ILogger<EpubProcessingService> _logger;

    public EpubProcessingService(IOptions<EpubServiceOptions> options, ILogger<EpubProcessingService> logger)
    {
        _options = options.Value;
        _logger = logger;
        Directory.CreateDirectory(_options.WorkDirectory);
    }

    public string WorkDirectory => _options.WorkDirectory;

    public async Task<ProcessResponse> ProcessAsync(Stream upload, string originalFileName, bool convert, CancellationToken ct)
    {
        var jobId = Guid.NewGuid().ToString("N");
        var jobDir = Path.Combine(_options.WorkDirectory, jobId);
        var outDir = Path.Combine(jobDir, OutputDirName);
        Directory.CreateDirectory(outDir);

        var inputPath = Path.Combine(jobDir, InputFileName);
        await using (var fs = File.Create(inputPath))
        {
            await upload.CopyToAsync(fs, ct);
        }

        // EpubFileNaming gebruikt de bestandsnaam van de invoer als terugval voor de
        // titel; daarom geven we de oorspronkelijke uploadnaam mee, niet "input.epub".
        var namingSource = Path.Combine(outDir, SafeOriginalName(originalFileName));

        try
        {
            var result = EpubValidatorEngine.Validate(inputPath);
            var before = ToDtos(result);
            var metadata = new MetadataDto(result.Creator, result.Title, result.PublicationYear, result.PackageVersion);

            if (result.IsEpub3Compliant)
            {
                // Al conform: alleen hernoemen naar de standaardnaam.
                var name = EpubFileNaming.BuildFileName(namingSource, result, result.PackageVersion ?? "3.0");
                File.Move(inputPath, Path.Combine(outDir, name));
                SaveJobInfo(jobDir, name);
                return new ProcessResponse(jobId, originalFileName, "compliant",
                    "Het bestand is al conform EPUB 3 en is hernoemd naar de standaardnaam.",
                    true, false, true, name, DownloadUrl(jobId), metadata, before, [], []);
            }

            if (!convert)
            {
                DeleteQuietly(jobDir);
                return new ProcessResponse(jobId, originalFileName, "not-compliant",
                    "Het bestand is niet (volledig) conform EPUB 3. Conversie is overgeslagen (alleen valideren).",
                    false, false, false, null, null, metadata, before, [], []);
            }

            if (!result.CanAttemptConversion)
            {
                DeleteQuietly(jobDir);
                return new ProcessResponse(jobId, originalFileName, "broken",
                    "Automatische conversie is niet mogelijk: het bestand is te ernstig beschadigd " +
                    "(bijvoorbeeld een ontbrekende of onleesbare container.xml of package-document).",
                    false, false, false, null, null, metadata, before, [], []);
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
                DeleteQuietly(jobDir);
                return new ProcessResponse(jobId, originalFileName, "error",
                    $"Conversie mislukt: {ex.Message}",
                    false, false, false, null, null, metadata, before, [], []);
            }

            File.Delete(inputPath);
            var revalidated = EpubValidatorEngine.Validate(outputPath);
            var after = ToDtos(revalidated);
            SaveJobInfo(jobDir, outputName);

            return revalidated.IsEpub3Compliant
                ? new ProcessResponse(jobId, originalFileName, "converted",
                    "Het bestand is geconverteerd en is nu conform EPUB 3.",
                    false, true, true, outputName, DownloadUrl(jobId), metadata, before, notes, after)
                : new ProcessResponse(jobId, originalFileName, "converted-with-issues",
                    "Het bestand is geconverteerd, maar er resteren problemen die niet automatisch opgelost konden worden.",
                    false, true, false, outputName, DownloadUrl(jobId), metadata, before, notes, after);
        }
        catch
        {
            DeleteQuietly(jobDir);
            throw;
        }
    }

    /// <summary>Geeft het pad en de downloadnaam van een resultaat, of null als het niet (meer) bestaat.</summary>
    public (string Path, string FileName)? GetDownload(string jobId)
    {
        if (!JobIdRegex().IsMatch(jobId)) return null;

        var jobDir = Path.Combine(_options.WorkDirectory, jobId);
        var infoPath = Path.Combine(jobDir, JobInfoFileName);
        if (!File.Exists(infoPath)) return null;

        var info = JsonSerializer.Deserialize<JobInfo>(File.ReadAllText(infoPath));
        if (info?.OutputName is null) return null;

        // De naam komt uit ons eigen job.json, maar we laten nooit iets buiten de jobmap toe.
        var path = Path.Combine(jobDir, OutputDirName, Path.GetFileName(info.OutputName));
        return File.Exists(path) ? (path, info.OutputName) : null;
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

    private static void SaveJobInfo(string jobDir, string outputName) =>
        File.WriteAllText(Path.Combine(jobDir, JobInfoFileName), JsonSerializer.Serialize(new JobInfo(outputName)));

    private void DeleteQuietly(string dir)
    {
        try { Directory.Delete(dir, recursive: true); }
        catch (Exception ex) { _logger.LogDebug(ex, "Kon {Dir} niet verwijderen", dir); }
    }

    private sealed record JobInfo(string OutputName);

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
