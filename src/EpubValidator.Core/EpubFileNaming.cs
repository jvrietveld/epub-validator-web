using System.Text;

namespace EpubValidator;

/// <summary>
/// Bouwt de bestandsnaam voor het geconverteerde epub-bestand op uit de metadata
/// van de publicatie, volgens het patroon:
///
///     [Naam van de schrijver]-[Titel van het boek]-[jaartal]-[epub-versie].epub
///
/// Ontbrekende metadata leidt nooit tot een fout: voor elk onderdeel is een
/// terugvaloptie beschikbaar, zodat er altijd een bruikbare naam ontstaat.
/// </summary>
public static class EpubFileNaming
{
    /// <summary>Gebruikt als dc:creator ontbreekt.</summary>
    public const string UnknownAuthor = "Onbekende auteur";

    /// <summary>Gebruikt als er geen jaartal af te leiden is ("zonder jaar").</summary>
    public const string UnknownYear = "zj";

    /// <summary>
    /// Maximale lengte per naamonderdeel. Zo blijft het totale pad ruim binnen de
    /// klassieke Windows-padlimiet van 260 tekens, ook bij lange titels.
    /// </summary>
    private const int MaxSegmentLength = 60;

    /// <summary>
    /// Bepaalt het volledige pad voor het uitvoerbestand: dezelfde map als het
    /// origineel, met een naam die is opgebouwd uit de metadata. Bestaat die naam
    /// al, dan wordt er een volgnummer aan toegevoegd zodat er niets overschreven
    /// wordt.
    /// </summary>
    /// <param name="inputPath">Pad naar het oorspronkelijke epub-bestand.</param>
    /// <param name="result">Validatieresultaat met de uitgelezen metadata.</param>
    /// <param name="epubVersion">
    /// De versie die het resultaat heeft, bijvoorbeeld "3.0" na conversie. Null of
    /// leeg levert "epub" zonder versienummer op.
    /// </param>
    public static string BuildOutputPath(string inputPath, ValidationResult result, string? epubVersion)
    {
        var fileName = BuildFileName(inputPath, result, epubVersion);
        var dir = Path.GetDirectoryName(inputPath);
        var basePath = string.IsNullOrEmpty(dir) ? fileName : Path.Combine(dir, fileName);
        return MakeUnique(basePath);
    }

    /// <summary>
    /// Stelt alleen de bestandsnaam samen (inclusief .epub-extensie), zonder map.
    /// </summary>
    public static string BuildFileName(string inputPath, ValidationResult result, string? epubVersion)
    {
        var author = Sanitize(result.Creator) ?? UnknownAuthor;
        var title = Sanitize(result.Title) ?? Sanitize(Path.GetFileNameWithoutExtension(inputPath)) ?? "Zonder titel";
        var year = Sanitize(result.PublicationYear) ?? UnknownYear;
        var version = FormatVersion(epubVersion);

        return $"{author}-{title}-{year}-{version}.epub";
    }

    /// <summary>
    /// Zet een package-versie om naar het compacte label dat in de bestandsnaam komt:
    /// "3.0" wordt "epub3", "2.0.1" wordt "epub2". Een onbekende versie levert "epub".
    /// </summary>
    public static string FormatVersion(string? packageVersion)
    {
        if (string.IsNullOrWhiteSpace(packageVersion)) return "epub";

        // Alleen het hoofdversienummer is interessant; "3.0" en "3.0.1" zijn beide epub3.
        var major = packageVersion.Trim().Split('.')[0].Trim();
        var sanitized = Sanitize(major);

        return string.IsNullOrEmpty(sanitized) ? "epub" : $"epub{sanitized}";
    }

    /// <summary>
    /// Maakt één naamonderdeel geschikt voor gebruik in een bestandsnaam: ongeldige
    /// tekens verdwijnen, witruimte wordt genormaliseerd, en te lange waarden worden
    /// afgekapt. Geeft null terug als er niets bruikbaars overblijft.
    /// </summary>
    private static string? Sanitize(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;

        var invalid = new HashSet<char>(Path.GetInvalidFileNameChars());
        // Expliciet toevoegen: deze zijn niet op elk platform ongeldig, maar leveren
        // wel verwarrende of onhandelbare bestandsnamen op.
        invalid.UnionWith(new[] { ':', '/', '\\', '*', '?', '"', '<', '>', '|' });

        var builder = new StringBuilder(value.Length);
        var lastWasSpace = false;

        foreach (var ch in value)
        {
            if (invalid.Contains(ch) || char.IsControl(ch))
            {
                // Vervangen door een spatie in plaats van weglaten, zodat "A:B" leesbaar
                // "A B" wordt en niet het samengeklonterde "AB".
                if (!lastWasSpace) { builder.Append(' '); lastWasSpace = true; }
                continue;
            }

            if (char.IsWhiteSpace(ch))
            {
                if (!lastWasSpace) { builder.Append(' '); lastWasSpace = true; }
                continue;
            }

            builder.Append(ch);
            lastWasSpace = false;
        }

        var cleaned = builder.ToString().Trim();
        if (cleaned.Length > MaxSegmentLength)
        {
            cleaned = cleaned[..MaxSegmentLength].TrimEnd();
        }

        // Windows accepteert geen bestandsnamen die op een punt of spatie eindigen.
        cleaned = cleaned.TrimEnd('.', ' ');

        return cleaned.Length == 0 ? null : cleaned;
    }

    /// <summary>
    /// Voegt " (2)", " (3)", ... toe zolang het pad al bestaat, zodat een eerder
    /// geconverteerd bestand niet ongemerkt overschreven wordt.
    /// </summary>
    private static string MakeUnique(string path)
    {
        if (!File.Exists(path)) return path;

        var dir = Path.GetDirectoryName(path) ?? string.Empty;
        var name = Path.GetFileNameWithoutExtension(path);
        var extension = Path.GetExtension(path);

        for (var counter = 2; counter < int.MaxValue; counter++)
        {
            var candidate = $"{name} ({counter}){extension}";
            var full = string.IsNullOrEmpty(dir) ? candidate : Path.Combine(dir, candidate);
            if (!File.Exists(full)) return full;
        }

        return path;
    }
}
