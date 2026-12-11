using System.IO.Compression;
using System.Text;
using System.Xml.Linq;

namespace EpubValidator;

/// <summary>
/// Zet een epub-bestand dat niet conform EPUB 3 is, om naar EPUB 3.
///
/// De converter voert de volgende stappen uit (voor zover van toepassing):
///  1. Zet package/@version op "3.0".
///  2. Voegt een <meta property="dcterms:modified"> toe als deze ontbreekt.
///  3. Herschrijft/schoont het manifest op (verwijder incomplete items).
///  4. Herschrijft/schoont de spine op (verwijder ongeldige idrefs).
///  5. Genereert, als er nog geen navigatiedocument is, een nav.xhtml op basis
///     van het bestaande NCX-bestand (indien aanwezig) en voegt dit toe aan
///     manifest en spine.
///  6. Zorgt dat unique-identifier correct verwijst naar een dc:identifier.
///  6b. Repareert bronbestanden (zie <see cref="EpubResourceChecks"/>): kapotte
///     url()-verwijzingen in CSS, verkeerd geplaatste bestanden, font-media-types,
///     ongeldige MARC-rollen en achtergebleven hulpbestanden zoals
///     META-INF/calibre_bookmarks.txt.
///  7. Herschrijft het archief met een correcte OCF-structuur
///     (mimetype als eerste, ongecomprimeerde entry).
///
/// Alles wat de converter niet automatisch kan repareren (bijvoorbeeld
/// ontbrekende content-bestanden) wordt gerapporteerd, maar blokkeert de
/// conversie niet.
/// </summary>
public static class EpubConverter
{
    /// <summary>
    /// Bovengrens voor de totale gedecomprimeerde grootte van het geconverteerde
    /// archief. Beschermt tegen "zip bombs" die bij het herschrijven naar schijf
    /// enorm uitpakken. 2 GiB is ruim voldoende voor normale (ook rijk
    /// geïllustreerde) epubs.
    /// </summary>
    private const long MaxTotalExtractedBytes = 2L * 1024 * 1024 * 1024;

    public static List<string> Convert(string inputPath, string outputPath, ValidationResult result)
    {
        var notes = new List<string>();

        if (!result.CanAttemptConversion || result.OpfPath == null)
        {
            throw new InvalidOperationException(L.T("CONV_TOO_BROKEN"));
        }

        using var sourceArchive = ZipFile.OpenRead(inputPath);

        var opfEntry = EpubXml.FindEntry(sourceArchive, result.OpfPath)
            ?? throw new InvalidOperationException(L.T("CONV_OPF_NOT_FOUND"));
        var opf = EpubXml.LoadXml(opfEntry);
        var package = opf.Root!;
        var opfDir = EpubXml.GetDirectory(result.OpfPath);

        // 1. Versie bijwerken.
        var oldVersion = (string?)package.Attribute("version") ?? "(onbekend)";
        if (oldVersion != "3.0")
        {
            package.SetAttributeValue("version", "3.0");
            notes.Add(L.T("NOTE_VERSION_CHANGED", oldVersion));
        }

        var metadata = package.Element(EpubXml.Opf + "metadata");
        if (metadata == null)
        {
            metadata = new XElement(EpubXml.Opf + "metadata");
            package.AddFirst(metadata);
            notes.Add(L.T("NOTE_METADATA_ADDED"));
        }

        // 2. dcterms:modified toevoegen indien nodig.
        if (!result.HasDcTermsModified)
        {
            var timestamp = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ");
            metadata.Add(new XElement(EpubXml.Opf + "meta",
                new XAttribute("property", "dcterms:modified"), timestamp));
            notes.Add(L.T("NOTE_DCTERMS_ADDED", timestamp));
        }

        // 3. Clean up incomplete manifest items and invalid spine references.
        CleanManifestAndSpine(package, notes);

        // 3b. Bronbestanden repareren: CSS-verwijzingen, verkeerd geplaatste bestanden,
        //     font-media-types, ongeldige rollen en achtergebleven hulpbestanden.
        var repairPlan = EpubResourceChecks.Repair(sourceArchive, result.OpfPath, package, notes);

        // 4. unique-identifier repareren indien nodig.
        EnsureUniqueIdentifier(package, metadata, notes);

        // 5. Navigatiedocument genereren indien nodig.
        string? navFileName = null;
        string? navContent = null;
        if (!result.HasNavDocument)
        {
            var title = metadata.Elements(EpubXml.Dc + "title").Select(e => e.Value).FirstOrDefault() ?? "Inhoudsopgave";
            var language = metadata.Elements(EpubXml.Dc + "language").Select(e => e.Value).FirstOrDefault() ?? "en";

            List<NavEntry> navEntries;
            if (result.NcxPath != null && EpubXml.FindEntry(sourceArchive, result.NcxPath) is { } ncxEntry)
            {
                navEntries = ParseNcxToNavEntries(ncxEntry, EpubXml.GetDirectory(result.NcxPath), opfDir);
                notes.Add(L.T("NOTE_NAV_FROM_NCX", result.NcxPath));
            }
            else
            {
                navEntries = new List<NavEntry>();
                notes.Add(L.T("NOTE_NAV_EMPTY"));
            }

            navFileName = FindFreeFileName(sourceArchive, opfDir, "nav.xhtml");
            navContent = BuildNavXhtml(title, language, navEntries);

            var navManifestId = FindFreeManifestId(package, "nav");
            var navHrefRelativeToOpf = opfDir.Length > 0 ? navFileName[(opfDir.Length + 1)..] : navFileName;
            var manifest = package.Element(EpubXml.Opf + "manifest")!;
            manifest.Add(new XElement(EpubXml.Opf + "item",
                new XAttribute("id", navManifestId),
                new XAttribute("href", navHrefRelativeToOpf),
                new XAttribute("media-type", "application/xhtml+xml"),
                new XAttribute("properties", "nav")));

            notes.Add(L.T("NOTE_NAV_MANIFEST_ADDED", navManifestId, navFileName));
        }

        // Nieuw archief samenstellen.
        WriteConvertedArchive(sourceArchive, outputPath, result.OpfPath, opf, navFileName, navContent, repairPlan);

        return notes;
    }

    private static void CleanManifestAndSpine(XElement package, List<string> notes)
    {
        var manifest = package.Element(EpubXml.Opf + "manifest");
        var validIds = new HashSet<string>();

        if (manifest != null)
        {
            var itemsToRemove = new List<XElement>();
            foreach (var item in manifest.Elements(EpubXml.Opf + "item"))
            {
                var id = (string?)item.Attribute("id");
                var href = (string?)item.Attribute("href");
                var mediaType = (string?)item.Attribute("media-type");

                if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(href) || string.IsNullOrWhiteSpace(mediaType))
                {
                    itemsToRemove.Add(item);
                }
                else
                {
                    validIds.Add(id);
                }
            }

            foreach (var item in itemsToRemove)
            {
                item.Remove();
            }

            if (itemsToRemove.Count > 0)
            {
                notes.Add(L.T("NOTE_MANIFEST_REMOVED", itemsToRemove.Count));
            }
        }

        var spine = package.Element(EpubXml.Opf + "spine");
        if (spine != null)
        {
            var itemRefsToRemove = new List<XElement>();
            foreach (var itemRef in spine.Elements(EpubXml.Opf + "itemref"))
            {
                var idref = (string?)itemRef.Attribute("idref");
                if (string.IsNullOrWhiteSpace(idref) || !validIds.Contains(idref))
                {
                    itemRefsToRemove.Add(itemRef);
                }
            }

            foreach (var itemRef in itemRefsToRemove)
            {
                itemRef.Remove();
            }

            if (itemRefsToRemove.Count > 0)
            {
                notes.Add(L.T("NOTE_SPINE_REMOVED", itemRefsToRemove.Count));
            }
        }
    }

    private static void EnsureUniqueIdentifier(XElement package, XElement metadata, List<string> notes)
    {
        var uniqueId = (string?)package.Attribute("unique-identifier");
        var identifiers = metadata.Elements(EpubXml.Dc + "identifier").ToList();

        if (identifiers.Count == 0)
        {
            // Geen enkele identifier: voeg een gegenereerde toe zodat het bestand tenminste geldig is.
            var newId = "pub-id";
            metadata.Add(new XElement(EpubXml.Dc + "identifier",
                new XAttribute("id", newId), Guid.NewGuid().ToString()));
            package.SetAttributeValue("unique-identifier", newId);
            notes.Add(L.T("NOTE_IDENTIFIER_ADDED"));
            return;
        }

        if (string.IsNullOrWhiteSpace(uniqueId) || identifiers.All(id => (string?)id.Attribute("id") != uniqueId))
        {
            var first = identifiers[0];
            var idValue = (string?)first.Attribute("id");
            if (string.IsNullOrWhiteSpace(idValue))
            {
                idValue = "pub-id";
                first.SetAttributeValue("id", idValue);
            }
            package.SetAttributeValue("unique-identifier", idValue);
            notes.Add(L.T("NOTE_UNIQUEID_FIXED", idValue));
        }
    }

    private sealed record NavEntry(string Label, string Href, List<NavEntry> Children);

    private static List<NavEntry> ParseNcxToNavEntries(ZipArchiveEntry ncxEntry, string ncxDir, string opfDir)
    {
        var doc = EpubXml.LoadXml(ncxEntry);
        var navMap = doc.Descendants(EpubXml.Ncx + "navMap").FirstOrDefault();
        if (navMap == null) return new List<NavEntry>();

        List<NavEntry> ParsePoints(IEnumerable<XElement> navPoints)
        {
            var result = new List<NavEntry>();
            foreach (var np in navPoints)
            {
                var label = np.Element(EpubXml.Ncx + "navLabel")?.Element(EpubXml.Ncx + "text")?.Value?.Trim()
                            ?? "(zonder titel)";
                var src = np.Element(EpubXml.Ncx + "content")?.Attribute("src")?.Value ?? "";

                // Pad herschrijven: relatief t.o.v. de map van het NCX-bestand,
                // vervolgens relatief t.o.v. de map van het nieuwe nav-bestand (= opf-map).
                var absolute = EpubXml.ResolveRelativePath(ncxDir, src);
                var relativeToOpf = EpubXml.MakeRelative(opfDir, absolute);

                var children = ParsePoints(np.Elements(EpubXml.Ncx + "navPoint"));
                result.Add(new NavEntry(label, relativeToOpf, children));
            }
            return result;
        }

        return ParsePoints(navMap.Elements(EpubXml.Ncx + "navPoint"));
    }

    private static string BuildNavXhtml(string title, string language, List<NavEntry> entries)
    {
        XElement BuildList(List<NavEntry> items)
        {
            var ol = new XElement(EpubXml.Xhtml + "ol");
            foreach (var item in items)
            {
                var li = new XElement(EpubXml.Xhtml + "li",
                    new XElement(EpubXml.Xhtml + "a", new XAttribute("href", item.Href), item.Label));
                if (item.Children.Count > 0)
                {
                    li.Add(BuildList(item.Children));
                }
                ol.Add(li);
            }
            return ol;
        }

        var navElement = new XElement(EpubXml.Xhtml + "nav",
            new XAttribute(EpubXml.EpubOps + "type", "toc"),
            new XAttribute("id", "toc"),
            new XElement(EpubXml.Xhtml + "h1", title),
            entries.Count > 0
                ? BuildList(entries)
                : new XElement(EpubXml.Xhtml + "p", "Inhoudsopgave niet automatisch beschikbaar."));

        var html = new XElement(EpubXml.Xhtml + "html",
            // Expliciet het "epub" voorvoegsel koppelen aan de ops-namespace, zodat
            // epub:type als "epub:type" wordt geserialiseerd i.p.v. een automatisch
            // gegenereerd voorvoegsel zoals "p3".
            new XAttribute(XNamespace.Xmlns + "epub", EpubXml.EpubOps),
            new XAttribute(XNamespace.Xml + "lang", language),
            new XAttribute("lang", language),
            new XElement(EpubXml.Xhtml + "head",
                new XElement(EpubXml.Xhtml + "title", title),
                new XElement(EpubXml.Xhtml + "meta", new XAttribute("charset", "utf-8"))),
            new XElement(EpubXml.Xhtml + "body", navElement));

        var doc = new XDocument(new XDeclaration("1.0", "UTF-8", null), html);

        using var writer = new Utf8StringWriter();
        doc.Save(writer);
        return writer.ToString();
    }

    /// <summary>
    /// StringWriter die zich voordoet als UTF-8, zodat de XML-declaration die XDocument
    /// schrijft ("encoding=...") overeenkomt met de encoding waarmee we het bestand
    /// straks daadwerkelijk als bytes wegschrijven (UTF8Encoding zonder BOM).
    /// </summary>
    private sealed class Utf8StringWriter : StringWriter
    {
        public override Encoding Encoding => new UTF8Encoding(false);
    }

    private static string FindFreeFileName(ZipArchive archive, string dir, string preferredName)
    {
        var candidate = string.IsNullOrEmpty(dir) ? preferredName : $"{dir}/{preferredName}";
        var counter = 1;
        while (EpubXml.FindEntry(archive, candidate) != null)
        {
            var name = $"nav-{counter}.xhtml";
            candidate = string.IsNullOrEmpty(dir) ? name : $"{dir}/{name}";
            counter++;
        }
        return candidate;
    }

    private static string FindFreeManifestId(XElement package, string preferredId)
    {
        var manifest = package.Element(EpubXml.Opf + "manifest");
        var existingIds = manifest?.Elements(EpubXml.Opf + "item")
            .Select(i => (string?)i.Attribute("id")).Where(id => id != null).ToHashSet() ?? new HashSet<string?>();

        if (!existingIds.Contains(preferredId)) return preferredId;
        var counter = 1;
        while (existingIds.Contains($"{preferredId}-{counter}")) counter++;
        return $"{preferredId}-{counter}";
    }

    private static void WriteConvertedArchive(
        ZipArchive sourceArchive,
        string outputPath,
        string opfPath,
        XDocument updatedOpf,
        string? navFileFullPath,
        string? navContent,
        EpubResourceChecks.RepairPlan repairPlan)
    {
        if (File.Exists(outputPath)) File.Delete(outputPath);

        using var outputStream = new FileStream(outputPath, FileMode.CreateNew);
        using var destArchive = new ZipArchive(outputStream, ZipArchiveMode.Create);

        // Loopt op met elke gekopieerde (gedecomprimeerde) byte; begrenst de totale
        // omvang van het resultaat zodat een zip bomb de schijf niet kan vullen.
        long totalExtracted = 0;

        // 1. mimetype: altijd eerst en ongecomprimeerd, ongeacht de bron.
        var mimetypeEntry = destArchive.CreateEntry("mimetype", CompressionLevel.NoCompression);
        using (var mimetypeStream = mimetypeEntry.Open())
        using (var mimetypeWriter = new StreamWriter(mimetypeStream, new UTF8Encoding(false)))
        {
            mimetypeWriter.Write("application/epub+zip");
        }

        // 2. Alle overige entries uit het bronarchief kopiëren (behalve de oude mimetype),
        //    waarbij het opf-bestand wordt vervangen door de bijgewerkte versie.
        foreach (var entry in sourceArchive.Entries)
        {
            if (entry.FullName == "mimetype") continue;
            if (entry.FullName.EndsWith('/')) continue; // mappen zijn geen bestanden
            if (repairPlan.RemovedEntries.Contains(entry.FullName)) continue;

            if (repairPlan.ReplacedText.TryGetValue(entry.FullName, out var replacedText))
            {
                var textEntry = destArchive.CreateEntry(entry.FullName, CompressionLevel.Optimal);
                using var textStream = textEntry.Open();
                using var textWriter = new StreamWriter(textStream, new UTF8Encoding(false));
                textWriter.Write(replacedText);
                continue;
            }

            if (entry.FullName == opfPath)
            {
                var newEntry = destArchive.CreateEntry(entry.FullName, CompressionLevel.Optimal);
                using var entryStream = newEntry.Open();
                using var writer = new StreamWriter(entryStream, new UTF8Encoding(false));
                updatedOpf.Save(writer);
                continue;
            }

            var copiedEntry = destArchive.CreateEntry(entry.FullName, CompressionLevel.Optimal);
            using var sourceStream = entry.Open();
            using var destStream = copiedEntry.Open();
            totalExtracted += CopyBounded(sourceStream, destStream, MaxTotalExtractedBytes - totalExtracted);
        }

        // 3. Eventueel nieuw navigatiedocument toevoegen.
        if (navFileFullPath != null && navContent != null)
        {
            var navEntry = destArchive.CreateEntry(navFileFullPath, CompressionLevel.Optimal);
            using var navStream = navEntry.Open();
            using var navWriter = new StreamWriter(navStream, new UTF8Encoding(false));
            navWriter.Write(navContent);
        }
    }

    /// <summary>
    /// Kopieert <paramref name="source"/> naar <paramref name="dest"/>, maar niet meer dan
    /// <paramref name="remaining"/> bytes; bij overschrijding volgt een
    /// <see cref="InvalidDataException"/>. Geeft het aantal gekopieerde bytes terug.
    /// </summary>
    private static long CopyBounded(Stream source, Stream dest, long remaining)
    {
        var buffer = new byte[81920];
        long copied = 0;
        int n;
        while ((n = source.Read(buffer, 0, buffer.Length)) > 0)
        {
            if (n > remaining)
                throw new InvalidDataException(L.T("CONV_TOO_LARGE"));
            dest.Write(buffer, 0, n);
            copied += n;
            remaining -= n;
        }
        return copied;
    }
}