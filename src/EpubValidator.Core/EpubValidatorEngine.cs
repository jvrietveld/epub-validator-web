using System.IO.Compression;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace EpubValidator;

/// <summary>
/// Valideert een epub-bestand tegen de belangrijkste structurele eisen van de
/// EPUB 3 standaard (OCF-container, package document, metadata en navigatiedocument).
///
/// Let op: dit is een pragmatische validator gericht op de meest voorkomende
/// eisen uit de EPUB 3 specificatie (OCF 3.x en Publications 3.x). Het is geen
/// vervanging voor een volledige, officiële validator zoals EPUBCheck, maar
/// dekt de checks die nodig zijn om te bepalen of, en hoe, een bestand naar
/// EPUB 3 geconverteerd moet worden.
/// </summary>
public static class EpubValidatorEngine
{
    public static ValidationResult Validate(string filePath)
    {
        var result = new ValidationResult(filePath);

        if (!File.Exists(filePath))
        {
            result.IsFatallyBroken = true;
            result.Add(Severity.Error, "FILE_NOT_FOUND", L.T("FILE_NOT_FOUND", filePath));
            return result;
        }

        ZipArchive archive;
        try
        {
            archive = ZipFile.OpenRead(filePath);
        }
        catch (Exception ex)
        {
            result.IsFatallyBroken = true;
            result.Add(Severity.Error, "NOT_A_ZIP", L.T("NOT_A_ZIP", ex.Message));
            return result;
        }

        using (archive)
        {
            ValidateMimetype(archive, result);
            var opfPath = ValidateContainer(archive, result);
            if (opfPath == null)
            {
                // Zonder container.xml/opf-locatie kunnen we niet verder valideren.
                return result;
            }

            result.OpfPath = opfPath;
            ValidatePackageDocument(archive, opfPath, result);
        }

        return result;
    }

    private static void ValidateMimetype(ZipArchive archive, ValidationResult result)
    {
        if (archive.Entries.Count == 0)
        {
            result.Add(Severity.Error, "EMPTY_ARCHIVE", L.T("EMPTY_ARCHIVE"));
            return;
        }

        var firstEntry = archive.Entries[0];
        if (firstEntry.FullName != "mimetype")
        {
            result.Add(Severity.Error, "MIMETYPE_NOT_FIRST", L.T("MIMETYPE_NOT_FIRST"));
        }

        var mimetypeEntry = EpubXml.FindEntry(archive, "mimetype");
        if (mimetypeEntry == null)
        {
            result.Add(Severity.Error, "MIMETYPE_MISSING", L.T("MIMETYPE_MISSING"));
            return;
        }

        if (mimetypeEntry.CompressedLength != mimetypeEntry.Length)
        {
            // Niet 100% waterdicht (compressie kan toevallig gelijk zijn), maar een goede indicator.
            result.Add(Severity.Warning, "MIMETYPE_COMPRESSED", L.T("MIMETYPE_COMPRESSED"));
        }

        var content = EpubXml.ReadAllText(mimetypeEntry);
        if (content != "application/epub+zip")
        {
            result.Add(Severity.Error, "MIMETYPE_CONTENT", L.T("MIMETYPE_CONTENT", content.Trim()));
        }
    }

    private static string? ValidateContainer(ZipArchive archive, ValidationResult result)
    {
        var entry = EpubXml.FindEntry(archive, "META-INF/container.xml");
        if (entry == null)
        {
            result.IsFatallyBroken = true;
            result.Add(Severity.Error, "CONTAINER_MISSING", L.T("CONTAINER_MISSING"));
            return null;
        }

        XDocument doc;
        try
        {
            doc = EpubXml.LoadXml(entry);
        }
        catch (Exception ex)
        {
            result.IsFatallyBroken = true;
            result.Add(Severity.Error, "CONTAINER_INVALID_XML", L.T("CONTAINER_INVALID_XML", ex.Message));
            return null;
        }

        var rootFile = doc.Descendants(EpubXml.Container + "rootfile")
            .FirstOrDefault(r => (string?)r.Attribute("media-type") == "application/oebps-package+xml");

        if (rootFile == null)
        {
            result.IsFatallyBroken = true;
            result.Add(Severity.Error, "ROOTFILE_MISSING", L.T("ROOTFILE_MISSING"));
            return null;
        }

        var fullPath = (string?)rootFile.Attribute("full-path");
        if (string.IsNullOrWhiteSpace(fullPath))
        {
            result.IsFatallyBroken = true;
            result.Add(Severity.Error, "ROOTFILE_NO_PATH", L.T("ROOTFILE_NO_PATH"));
            return null;
        }

        if (EpubXml.FindEntry(archive, fullPath) == null)
        {
            result.IsFatallyBroken = true;
            result.Add(Severity.Error, "OPF_NOT_FOUND", L.T("OPF_NOT_FOUND", fullPath));
            return null;
        }

        return fullPath;
    }

    private static void ValidatePackageDocument(ZipArchive archive, string opfPath, ValidationResult result)
    {
        var opfEntry = EpubXml.FindEntry(archive, opfPath)!;
        XDocument opf;
        try
        {
            opf = EpubXml.LoadXml(opfEntry);
        }
        catch (Exception ex)
        {
            result.IsFatallyBroken = true;
            result.Add(Severity.Error, "OPF_INVALID_XML", L.T("OPF_INVALID_XML", ex.Message));
            return;
        }

        var package = opf.Root;
        if (package == null || package.Name.LocalName != "package")
        {
            result.IsFatallyBroken = true;
            result.Add(Severity.Error, "OPF_NO_PACKAGE_ROOT", L.T("OPF_NO_PACKAGE_ROOT"));
            return;
        }

        var version = (string?)package.Attribute("version");
        result.PackageVersion = version;
        if (string.IsNullOrWhiteSpace(version))
        {
            result.Add(Severity.Error, "OPF_NO_VERSION", L.T("OPF_NO_VERSION"));
        }
        else if (!version.StartsWith("3"))
        {
            result.Add(Severity.Error, "NOT_EPUB3_VERSION", L.T("NOT_EPUB3_VERSION", version));
        }

        var metadata = package.Element(EpubXml.Opf + "metadata");
        if (metadata == null)
        {
            result.Add(Severity.Error, "OPF_NO_METADATA", L.T("OPF_NO_METADATA"));
        }
        else
        {
            CheckRequiredElement(metadata, EpubXml.Dc + "identifier", "dc:identifier", result);
            CheckRequiredElement(metadata, EpubXml.Dc + "title", "dc:title", result);
            CheckRequiredElement(metadata, EpubXml.Dc + "language", "dc:language", result);

            var hasModified = metadata.Elements(EpubXml.Opf + "meta")
                .Any(m => (string?)m.Attribute("property") == "dcterms:modified" && !string.IsNullOrWhiteSpace(m.Value));
            result.HasDcTermsModified = hasModified;
            if (!hasModified)
            {
                result.Add(Severity.Error, "NO_DCTERMS_MODIFIED", L.T("NO_DCTERMS_MODIFIED"));
            }

            // unique-identifier moet verwijzen naar een dc:identifier met dat id.
            var uniqueId = (string?)package.Attribute("unique-identifier");
            if (string.IsNullOrWhiteSpace(uniqueId))
            {
                result.Add(Severity.Warning, "NO_UNIQUE_IDENTIFIER_ATTR", L.T("NO_UNIQUE_IDENTIFIER_ATTR"));
            }
            else
            {
                var matching = metadata.Elements(EpubXml.Dc + "identifier")
                    .Any(id => (string?)id.Attribute("id") == uniqueId);
                if (!matching)
                {
                    result.Add(Severity.Warning, "UNIQUE_IDENTIFIER_NOT_FOUND", L.T("UNIQUE_IDENTIFIER_NOT_FOUND", uniqueId));
                }
            }

            ExtractNamingMetadata(metadata, result);
        }

        var manifest = package.Element(EpubXml.Opf + "manifest");
        var manifestIdsToHref = new Dictionary<string, string>();
        var opfDir = EpubXml.GetDirectory(opfPath);

        if (manifest == null)
        {
            result.Add(Severity.Error, "OPF_NO_MANIFEST", L.T("OPF_NO_MANIFEST"));
        }
        else
        {
            var items = manifest.Elements(EpubXml.Opf + "item").ToList();
            if (items.Count == 0)
            {
                result.Add(Severity.Error, "MANIFEST_EMPTY", L.T("MANIFEST_EMPTY"));
            }

            foreach (var item in items)
            {
                var id = (string?)item.Attribute("id");
                var href = (string?)item.Attribute("href");
                var mediaType = (string?)item.Attribute("media-type");

                if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(href) || string.IsNullOrWhiteSpace(mediaType))
                {
                    result.Add(Severity.Error, "MANIFEST_ITEM_INCOMPLETE", L.T("MANIFEST_ITEM_INCOMPLETE"));
                    continue;
                }

                manifestIdsToHref[id] = href;

                var resolved = EpubXml.ResolveRelativePath(opfDir, href);
                if (EpubXml.FindEntry(archive, resolved) == null)
                {
                    result.Add(Severity.Warning, "MANIFEST_FILE_MISSING", L.T("MANIFEST_FILE_MISSING", resolved, id));
                }

                var properties = (string?)item.Attribute("properties");
                if (properties != null && properties.Split(' ').Contains("nav"))
                {
                    result.HasNavDocument = true;
                }

                if (mediaType == "application/x-dtbncx+xml")
                {
                    result.NcxPath = resolved;
                }
            }

            if (!result.HasNavDocument)
            {
                result.Add(Severity.Error, "NO_NAV_DOCUMENT", L.T("NO_NAV_DOCUMENT"));
            }
        }

        EpubResourceChecks.Check(archive, opfPath, package, result);

        var spine = package.Element(EpubXml.Opf + "spine");
        if (spine == null)
        {
            result.Add(Severity.Error, "OPF_NO_SPINE", L.T("OPF_NO_SPINE"));
        }
        else
        {
            var itemRefs = spine.Elements(EpubXml.Opf + "itemref").ToList();
            if (itemRefs.Count == 0)
            {
                result.Add(Severity.Error, "SPINE_EMPTY", L.T("SPINE_EMPTY"));
            }

            foreach (var itemRef in itemRefs)
            {
                var idref = (string?)itemRef.Attribute("idref");
                if (string.IsNullOrWhiteSpace(idref) || !manifestIdsToHref.ContainsKey(idref))
                {
                    result.Add(Severity.Error, "SPINE_IDREF_INVALID", L.T("SPINE_IDREF_INVALID", idref));
                }
            }
        }
    }

    /// <summary>
    /// Leest de beschrijvende metadata (titel, schrijver, publicatiejaar) die nodig is om
    /// een sprekende bestandsnaam voor het geconverteerde bestand samen te stellen.
    /// Deze gegevens zijn optioneel: ontbreken ze, dan blijft de property null en zorgt
    /// <see cref="EpubFileNaming"/> voor een passende terugvaloptie.
    /// </summary>
    private static void ExtractNamingMetadata(XElement metadata, ValidationResult result)
    {
        result.Title = FirstNonEmptyValue(metadata.Elements(EpubXml.Dc + "title"));
        result.Creator = NormalizePersonName(FirstNonEmptyValue(metadata.Elements(EpubXml.Dc + "creator")));

        // Bij voorkeur het echte publicatiejaar uit dc:date; ontbreekt dat, dan is het
        // jaar uit dcterms:modified de beste benadering die we hebben.
        var modified = metadata.Elements(EpubXml.Opf + "meta")
            .Where(m => (string?)m.Attribute("property") == "dcterms:modified")
            .Select(m => m.Value)
            .FirstOrDefault(v => !string.IsNullOrWhiteSpace(v));

        result.PublicationYear =
            ExtractYear(FirstNonEmptyValue(metadata.Elements(EpubXml.Dc + "date")))
            ?? ExtractYear(modified);
    }

    private static string? FirstNonEmptyValue(IEnumerable<XElement> elements)
    {
        var value = elements.Select(e => e.Value.Trim())
            .FirstOrDefault(v => !string.IsNullOrWhiteSpace(v));
        return string.IsNullOrWhiteSpace(value) ? null : value;
    }

    /// <summary>
    /// Zet een naam in bibliotheekvolgorde ("Dekker, Eduard Douwes") om naar de normale
    /// leesvolgorde ("Eduard Douwes Dekker"). Namen zonder komma blijven ongewijzigd.
    /// Bij meer dan één komma laten we de naam met rust, omdat dan niet betrouwbaar te
    /// bepalen is wat de voor- en achternaam is.
    /// </summary>
    private static string? NormalizePersonName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;

        var parts = name.Split(',');
        if (parts.Length != 2) return name.Trim();

        var last = parts[0].Trim();
        var first = parts[1].Trim();
        if (last.Length == 0 || first.Length == 0) return name.Trim();

        return $"{first} {last}";
    }

    /// <summary>
    /// Haalt het eerste viercijferige jaartal uit een datumnotatie. Epub-bestanden
    /// bevatten in de praktijk van alles: "1860", "1860-01-01", "2004-03-12T00:00:00Z"
    /// of zelfs vrije tekst; zoeken naar vier cijfers dekt die varianten af.
    /// </summary>
    private static string? ExtractYear(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var match = Regex.Match(value, "[0-9]{4}");
        return match.Success ? match.Value : null;
    }

    private static void CheckRequiredElement(XElement metadata, XName name, string label, ValidationResult result)
    {
        var hasValue = metadata.Elements(name).Any(e => !string.IsNullOrWhiteSpace(e.Value));
        if (!hasValue)
        {
            result.Add(Severity.Error, "MISSING_" + label.Replace(":", "_").ToUpperInvariant(),
                L.T("MISSING_ELEMENT", label));
        }
    }
}
