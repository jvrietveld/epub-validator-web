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
            result.Add(Severity.Error, "FILE_NOT_FOUND", $"Bestand niet gevonden: {filePath}");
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
            result.Add(Severity.Error, "NOT_A_ZIP", $"Bestand is geen geldig zip/epub-archief: {ex.Message}");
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
            result.Add(Severity.Error, "EMPTY_ARCHIVE", "Het archief bevat geen bestanden.");
            return;
        }

        var firstEntry = archive.Entries[0];
        if (firstEntry.FullName != "mimetype")
        {
            result.Add(Severity.Error, "MIMETYPE_NOT_FIRST",
                "Het bestand 'mimetype' is niet de eerste entry in het archief (vereist volgens de OCF-specificatie).");
        }

        var mimetypeEntry = EpubXml.FindEntry(archive, "mimetype");
        if (mimetypeEntry == null)
        {
            result.Add(Severity.Error, "MIMETYPE_MISSING", "Het verplichte bestand 'mimetype' ontbreekt.");
            return;
        }

        if (mimetypeEntry.CompressedLength != mimetypeEntry.Length)
        {
            // Niet 100% waterdicht (compressie kan toevallig gelijk zijn), maar een goede indicator.
            result.Add(Severity.Warning, "MIMETYPE_COMPRESSED",
                "Het 'mimetype' bestand lijkt gecomprimeerd te zijn opgeslagen; dit moet ongecomprimeerd (Stored) zijn.");
        }

        var content = EpubXml.ReadAllText(mimetypeEntry);
        if (content != "application/epub+zip")
        {
            result.Add(Severity.Error, "MIMETYPE_CONTENT",
                $"De inhoud van 'mimetype' moet exact 'application/epub+zip' zijn, maar is: '{content.Trim()}'.");
        }
    }

    private static string? ValidateContainer(ZipArchive archive, ValidationResult result)
    {
        var entry = EpubXml.FindEntry(archive, "META-INF/container.xml");
        if (entry == null)
        {
            result.IsFatallyBroken = true;
            result.Add(Severity.Error, "CONTAINER_MISSING", "Verplicht bestand META-INF/container.xml ontbreekt.");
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
            result.Add(Severity.Error, "CONTAINER_INVALID_XML", $"META-INF/container.xml is geen geldige XML: {ex.Message}");
            return null;
        }

        var rootFile = doc.Descendants(EpubXml.Container + "rootfile")
            .FirstOrDefault(r => (string?)r.Attribute("media-type") == "application/oebps-package+xml");

        if (rootFile == null)
        {
            result.IsFatallyBroken = true;
            result.Add(Severity.Error, "ROOTFILE_MISSING",
                "container.xml bevat geen <rootfile> met media-type application/oebps-package+xml.");
            return null;
        }

        var fullPath = (string?)rootFile.Attribute("full-path");
        if (string.IsNullOrWhiteSpace(fullPath))
        {
            result.IsFatallyBroken = true;
            result.Add(Severity.Error, "ROOTFILE_NO_PATH", "Het <rootfile> element mist het verplichte full-path attribuut.");
            return null;
        }

        if (EpubXml.FindEntry(archive, fullPath) == null)
        {
            result.IsFatallyBroken = true;
            result.Add(Severity.Error, "OPF_NOT_FOUND", $"Het package-document '{fullPath}' bestaat niet in het archief.");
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
            result.Add(Severity.Error, "OPF_INVALID_XML", $"Package-document is geen geldige XML: {ex.Message}");
            return;
        }

        var package = opf.Root;
        if (package == null || package.Name.LocalName != "package")
        {
            result.IsFatallyBroken = true;
            result.Add(Severity.Error, "OPF_NO_PACKAGE_ROOT", "Package-document mist het root-element <package>.");
            return;
        }

        var version = (string?)package.Attribute("version");
        result.PackageVersion = version;
        if (string.IsNullOrWhiteSpace(version))
        {
            result.Add(Severity.Error, "OPF_NO_VERSION", "Het <package> element mist het verplichte 'version' attribuut.");
        }
        else if (!version.StartsWith("3"))
        {
            result.Add(Severity.Error, "NOT_EPUB3_VERSION",
                $"Package-versie is '{version}'; voor EPUB 3 conformiteit is versie '3.0' (of hoger) vereist.");
        }

        var metadata = package.Element(EpubXml.Opf + "metadata");
        if (metadata == null)
        {
            result.Add(Severity.Error, "OPF_NO_METADATA", "Package-document mist het verplichte <metadata> element.");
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
                result.Add(Severity.Error, "NO_DCTERMS_MODIFIED",
                    "Metadata mist een <meta property=\"dcterms:modified\"> element (verplicht in EPUB 3).");
            }

            // unique-identifier moet verwijzen naar een dc:identifier met dat id.
            var uniqueId = (string?)package.Attribute("unique-identifier");
            if (string.IsNullOrWhiteSpace(uniqueId))
            {
                result.Add(Severity.Warning, "NO_UNIQUE_IDENTIFIER_ATTR",
                    "Het <package> element mist het aanbevolen 'unique-identifier' attribuut.");
            }
            else
            {
                var matching = metadata.Elements(EpubXml.Dc + "identifier")
                    .Any(id => (string?)id.Attribute("id") == uniqueId);
                if (!matching)
                {
                    result.Add(Severity.Warning, "UNIQUE_IDENTIFIER_NOT_FOUND",
                        $"Geen dc:identifier gevonden met id=\"{uniqueId}\" die overeenkomt met unique-identifier.");
                }
            }

            ExtractNamingMetadata(metadata, result);
        }

        var manifest = package.Element(EpubXml.Opf + "manifest");
        var manifestIdsToHref = new Dictionary<string, string>();
        var opfDir = EpubXml.GetDirectory(opfPath);

        if (manifest == null)
        {
            result.Add(Severity.Error, "OPF_NO_MANIFEST", "Package-document mist het verplichte <manifest> element.");
        }
        else
        {
            var items = manifest.Elements(EpubXml.Opf + "item").ToList();
            if (items.Count == 0)
            {
                result.Add(Severity.Error, "MANIFEST_EMPTY", "Het <manifest> element bevat geen <item> entries.");
            }

            foreach (var item in items)
            {
                var id = (string?)item.Attribute("id");
                var href = (string?)item.Attribute("href");
                var mediaType = (string?)item.Attribute("media-type");

                if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(href) || string.IsNullOrWhiteSpace(mediaType))
                {
                    result.Add(Severity.Error, "MANIFEST_ITEM_INCOMPLETE",
                        "Een <item> in de manifest mist id, href of media-type.");
                    continue;
                }

                manifestIdsToHref[id] = href;

                // href is een URL: "%20" e.d. eerst decoderen naar de echte bestandsnaam.
                var resolved = EpubXml.ResolveRelativePath(opfDir, Uri.UnescapeDataString(href));
                if (EpubXml.FindEntry(archive, resolved) == null)
                {
                    // EPUBCheck meldt dit als fout (RSC-001) en Send to Kindle weigert zulke boeken.
                    result.Add(Severity.Error, "MANIFEST_FILE_MISSING",
                        $"Bestand '{resolved}' uit manifest-item '{id}' is niet aanwezig in het archief.");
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

                if (EpubResources.CorrectMediaType(href, mediaType) is { } expectedMediaType)
                {
                    result.Add(Severity.Warning, "MEDIA_TYPE_MISMATCH",
                        $"Manifest-item '{id}' ('{href}') heeft media-type '{mediaType}', maar verwacht is '{expectedMediaType}'.");
                }
            }

            CheckResourceReferences(archive, package, opfDir, result);

            if (!result.HasNavDocument)
            {
                result.Add(Severity.Error, "NO_NAV_DOCUMENT",
                    "Er is geen navigatiedocument gevonden (manifest-item met properties=\"nav\"), verplicht in EPUB 3.");
            }
        }

        var spine = package.Element(EpubXml.Opf + "spine");
        if (spine == null)
        {
            result.Add(Severity.Error, "OPF_NO_SPINE", "Package-document mist het verplichte <spine> element.");
        }
        else
        {
            var itemRefs = spine.Elements(EpubXml.Opf + "itemref").ToList();
            if (itemRefs.Count == 0)
            {
                result.Add(Severity.Error, "SPINE_EMPTY", "Het <spine> element bevat geen <itemref> entries.");
            }

            foreach (var itemRef in itemRefs)
            {
                var idref = (string?)itemRef.Attribute("idref");
                if (string.IsNullOrWhiteSpace(idref) || !manifestIdsToHref.ContainsKey(idref))
                {
                    result.Add(Severity.Error, "SPINE_IDREF_INVALID",
                        $"<itemref idref=\"{idref}\"> verwijst naar een onbekend manifest-item.");
                }
            }
        }
    }

    /// <summary>
    /// Controleert of alle verwijzingen in XHTML- en CSS-bestanden (afbeeldingen, fonts,
    /// stylesheets, links) naar een bestand wijzen dat in het archief staat. EPUBCheck
    /// meldt zulke verwijzingen als fout (RSC-007) en Amazon Send to Kindle weigert
    /// boeken met ontbrekende bestanden.
    /// </summary>
    private static void CheckResourceReferences(ZipArchive archive, XElement package, string opfDir, ValidationResult result)
    {
        foreach (var reference in EpubResources.FindMissingReferences(archive, package, opfDir))
        {
            result.Add(Severity.Error, "RESOURCE_MISSING",
                $"'{reference.SourcePath}' verwijst naar '{reference.RawValue}', maar '{reference.TargetPath}' " +
                "staat niet in het archief (EPUBCheck RSC-007; Send to Kindle weigert dit boek).");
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
                $"Verplicht metadata-element {label} ontbreekt of is leeg.");
        }
    }
}
