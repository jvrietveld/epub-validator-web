using System.IO.Compression;
using System.Net;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace EpubValidator;

/// <summary>
/// Eén verwijzing naar een ander bestand in het boek, gevonden in een XHTML- of CSS-bestand
/// (bv. <c>&lt;img src="..."&gt;</c>, <c>&lt;link href="..."&gt;</c> of <c>url(...)</c>).
/// </summary>
/// <param name="SourcePath">Pad (binnen de zip) van het bestand waarin de verwijzing staat.</param>
/// <param name="ValueIndex">Positie van de ruwe waarde in de tekst van het bronbestand.</param>
/// <param name="ValueLength">Lengte van de ruwe waarde.</param>
/// <param name="MatchIndex">Positie van de complete constructie (bv. <c>url(...)</c>).</param>
/// <param name="MatchLength">Lengte van de complete constructie.</param>
/// <param name="RawValue">De waarde zoals die in het bestand staat.</param>
/// <param name="TargetPath">Het opgeloste pad binnen de zip waar de verwijzing naar wijst.</param>
/// <param name="Suffix">Een eventueel fragment of query ("#id", "?x") dat bij herschrijven behouden blijft.</param>
/// <param name="IsCss">True als de verwijzing in een CSS-bestand staat.</param>
internal sealed record ResourceReference(
    string SourcePath,
    int ValueIndex,
    int ValueLength,
    int MatchIndex,
    int MatchLength,
    string RawValue,
    string TargetPath,
    string Suffix,
    bool IsCss);

/// <summary>
/// Zoekt verwijzingen naar andere bestanden in XHTML- en CSS-bestanden van het boek.
///
/// Verwijzingen naar bestanden die niet in het archief staan, zijn een bekende reden
/// waarom Amazon (Send to Kindle) een epub weigert, ook als het boek verder netjes
/// EPUB 3 is. EPUBCheck meldt ze als RSC-007.
///
/// Bewust tekstgebaseerd (regex) in plaats van via een XML-parser: zo kunnen we een
/// verwijzing precies op zijn plek herschrijven zonder de rest van het bestand
/// (doctype, entities, opmaak) opnieuw te serialiseren.
/// </summary>
internal static partial class EpubResources
{
    [GeneratedRegex(@"url\(\s*(?:""(?<v>[^""]*)""|'(?<v>[^']*)'|(?<v>[^)\s'""]*))\s*\)", RegexOptions.IgnoreCase)]
    private static partial Regex CssUrlRegex();

    [GeneratedRegex(@"@import\s+(?:""(?<v>[^""]*)""|'(?<v>[^']*)')", RegexOptions.IgnoreCase)]
    private static partial Regex CssImportRegex();

    [GeneratedRegex(@"\s(?:src|href|xlink:href)\s*=\s*(?:""(?<v>[^""]*)""|'(?<v>[^']*)')", RegexOptions.IgnoreCase)]
    private static partial Regex XhtmlAttributeRegex();

    [GeneratedRegex(@"^[a-zA-Z][a-zA-Z0-9+.\-]*:")]
    private static partial Regex UriSchemeRegex();

    /// <summary>
    /// De XHTML- en CSS-bestanden uit het manifest, als pad binnen de zip.
    /// </summary>
    public static IEnumerable<(string Path, bool IsCss)> ContentFiles(XElement package, string opfDir)
    {
        var manifest = package.Element(EpubXml.Opf + "manifest");
        if (manifest == null) yield break;

        foreach (var item in manifest.Elements(EpubXml.Opf + "item"))
        {
            var href = (string?)item.Attribute("href");
            var mediaType = ((string?)item.Attribute("media-type"))?.Trim().ToLowerInvariant();
            if (string.IsNullOrWhiteSpace(href)) continue;

            if (mediaType is "application/xhtml+xml" or "text/css")
            {
                yield return (EpubXml.ResolveRelativePath(opfDir, Uri.UnescapeDataString(href)), mediaType == "text/css");
            }
        }
    }

    /// <summary>Alle lokale verwijzingen in de tekst van een XHTML- of CSS-bestand.</summary>
    public static List<ResourceReference> FindReferences(string sourcePath, string text, bool isCss)
    {
        var sourceDir = EpubXml.GetDirectory(sourcePath);
        var references = new List<ResourceReference>();

        IEnumerable<Match> matches = isCss
            ? CssUrlRegex().Matches(text).Concat(CssImportRegex().Matches(text))
            : XhtmlAttributeRegex().Matches(text);

        foreach (var match in matches)
        {
            var group = match.Groups["v"];
            var raw = group.Value;
            var value = isCss ? raw.Trim() : WebUtility.HtmlDecode(raw).Trim();
            if (!IsLocalReference(value)) continue;

            var cut = value.IndexOfAny(['#', '?']);
            var pathPart = cut < 0 ? value : value[..cut];
            var suffix = cut < 0 ? "" : value[cut..];
            if (pathPart.Length == 0) continue;

            string decoded;
            try { decoded = Uri.UnescapeDataString(pathPart); }
            catch (UriFormatException) { decoded = pathPart; }

            references.Add(new ResourceReference(
                sourcePath, group.Index, group.Length, match.Index, match.Length,
                raw, EpubXml.ResolveRelativePath(sourceDir, decoded), suffix, isCss));
        }

        return references;
    }

    /// <summary>
    /// Alle verwijzingen in de XHTML- en CSS-bestanden van het boek naar bestanden
    /// die niet in het archief staan.
    /// </summary>
    public static List<ResourceReference> FindMissingReferences(ZipArchive archive, XElement package, string opfDir)
    {
        var missing = new List<ResourceReference>();
        foreach (var (path, isCss) in ContentFiles(package, opfDir))
        {
            var entry = EpubXml.FindEntry(archive, path);
            if (entry == null) continue; // ontbrekend manifest-bestand wordt elders al gemeld

            string text;
            try { text = EpubXml.ReadAllText(entry); }
            catch (InvalidDataException) { continue; }

            missing.AddRange(FindReferences(path, text, isCss)
                .Where(r => EpubXml.FindEntry(archive, r.TargetPath) == null));
        }
        return missing;
    }

    private static bool IsLocalReference(string value) =>
        value.Length > 0
        && !value.StartsWith('#')
        && !value.StartsWith('/')
        && !UriSchemeRegex().IsMatch(value);

    // ---- media-types ------------------------------------------------------------

    /// <summary>
    /// Toegestane media-types per extensie (EPUB 3.3 core media types), met de
    /// voorkeurswaarde als eerste. Alleen extensies waarvoor een verkeerd media-type
    /// in de praktijk voorkomt en problemen geeft (o.a. bij Send to Kindle).
    /// </summary>
    private static readonly Dictionary<string, string[]> MediaTypesByExtension = new(StringComparer.OrdinalIgnoreCase)
    {
        [".woff2"] = ["font/woff2"],
        [".woff"] = ["font/woff", "application/font-woff"],
        [".ttf"] = ["font/ttf", "application/font-sfnt", "application/vnd.ms-opentype"],
        [".otf"] = ["font/otf", "application/font-sfnt", "application/vnd.ms-opentype"],
        [".jpg"] = ["image/jpeg"],
        [".jpeg"] = ["image/jpeg"],
        [".png"] = ["image/png"],
        [".gif"] = ["image/gif"],
        [".svg"] = ["image/svg+xml"],
        [".webp"] = ["image/webp"],
        [".css"] = ["text/css"],
    };

    /// <summary>
    /// Het juiste media-type voor een bestand als het opgegeven media-type niet past bij
    /// de extensie, anders null.
    /// </summary>
    public static string? CorrectMediaType(string href, string? declaredMediaType)
    {
        if (!MediaTypesByExtension.TryGetValue(Path.GetExtension(href), out var allowed)) return null;
        var declared = declaredMediaType?.Trim().ToLowerInvariant();
        return declared != null && allowed.Contains(declared) ? null : allowed[0];
    }

    /// <summary>Media-type op basis van de extensie, voor nieuw toe te voegen manifest-items.</summary>
    public static string MediaTypeForNewItem(string path) =>
        MediaTypesByExtension.TryGetValue(Path.GetExtension(path), out var allowed)
            ? allowed[0]
            : Path.GetExtension(path).ToLowerInvariant() switch
            {
                ".xhtml" or ".html" or ".htm" => "application/xhtml+xml",
                ".js" => "application/javascript",
                ".mp3" => "audio/mpeg",
                ".mp4" or ".m4a" => "audio/mp4",
                _ => "application/octet-stream",
            };
}
