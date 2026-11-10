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
///  6b. Corrigeert media-types in het manifest die niet bij de extensie passen en
///     herstelt verwijzingen in XHTML/CSS naar ontbrekende bestanden (bv. fonts die
///     in een andere map staan). Beide laten Send to Kindle het boek weigeren.
///  7. Herschrijft het archief met een correcte OCF-structuur
///     (mimetype als eerste, ongecomprimeerde entry).
///
/// Alles wat de converter niet automatisch kan repareren (bijvoorbeeld
/// ontbrekende content-bestanden) wordt gerapporteerd, maar blokkeert de
/// conversie niet.
/// </summary>
public static class EpubConverter
{
    public static List<string> Convert(string inputPath, string outputPath, ValidationResult result)
    {
        var notes = new List<string>();

        if (!result.CanAttemptConversion || result.OpfPath == null)
        {
            throw new InvalidOperationException("Dit bestand is te ernstig beschadigd om automatisch te converteren.");
        }

        using var sourceArchive = ZipFile.OpenRead(inputPath);

        var opfEntry = EpubXml.FindEntry(sourceArchive, result.OpfPath)
            ?? throw new InvalidOperationException("Package-document niet gevonden tijdens conversie.");
        var opf = EpubXml.LoadXml(opfEntry);
        var package = opf.Root!;
        var opfDir = EpubXml.GetDirectory(result.OpfPath);

        // 1. Versie bijwerken.
        var oldVersion = (string?)package.Attribute("version") ?? "(onbekend)";
        if (!oldVersion.StartsWith('3'))
        {
            package.SetAttributeValue("version", "3.0");
            notes.Add($"Package-versie gewijzigd van '{oldVersion}' naar '3.0'.");
        }

        var metadata = package.Element(EpubXml.Opf + "metadata");
        if (metadata == null)
        {
            metadata = new XElement(EpubXml.Opf + "metadata");
            package.AddFirst(metadata);
            notes.Add("Ontbrekend <metadata> element toegevoegd.");
        }

        // 2. dcterms:modified toevoegen indien nodig.
        if (!result.HasDcTermsModified)
        {
            var timestamp = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ");
            metadata.Add(new XElement(EpubXml.Opf + "meta",
                new XAttribute("property", "dcterms:modified"), timestamp));
            notes.Add($"Ontbrekend <meta property=\"dcterms:modified\"> toegevoegd ({timestamp}).");
        }

        // 3. Clean up incomplete manifest items and invalid spine references.
        CleanManifestAndSpine(sourceArchive, package, opfDir, notes);

        // 4. unique-identifier repareren indien nodig.
        EnsureUniqueIdentifier(package, metadata, notes);

        // 4b. Verkeerde media-types en verwijzingen naar ontbrekende bestanden repareren
        //     (beide redenen waarom Send to Kindle een boek weigert).
        FixManifestMediaTypes(package, notes);
        var rewrittenEntries = RepairResourceReferences(sourceArchive, package, opfDir, notes);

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
                notes.Add($"Navigatiedocument gegenereerd op basis van bestaand NCX-bestand '{result.NcxPath}'.");
            }
            else
            {
                navEntries = new List<NavEntry>();
                notes.Add("Geen NCX-bestand gevonden; er is een leeg navigatiedocument aangemaakt. " +
                           "Controleer en vul dit handmatig aan.");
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

            notes.Add($"Manifest-item '{navManifestId}' toegevoegd voor het nieuwe navigatiedocument '{navFileName}'.");
        }

        // Nieuw archief samenstellen.
        WriteConvertedArchive(sourceArchive, outputPath, result.OpfPath, opf, rewrittenEntries, navFileName, navContent);

        return notes;
    }

    private static void FixManifestMediaTypes(XElement package, List<string> notes)
    {
        var manifest = package.Element(EpubXml.Opf + "manifest");
        if (manifest == null) return;

        foreach (var item in manifest.Elements(EpubXml.Opf + "item"))
        {
            var href = (string?)item.Attribute("href");
            var mediaType = (string?)item.Attribute("media-type");
            if (string.IsNullOrWhiteSpace(href)) continue;

            if (EpubResources.CorrectMediaType(href, mediaType) is { } correct)
            {
                item.SetAttributeValue("media-type", correct);
                notes.Add($"Media-type van '{href}' gecorrigeerd van '{mediaType}' naar '{correct}'.");
            }
        }
    }

    /// <summary>
    /// Herstelt verwijzingen in XHTML- en CSS-bestanden naar bestanden die niet in het archief staan.
    ///
    /// Staat er precies één bestand met dezelfde naam elders in het boek (bv. een font dat in
    /// "Misc/" staat terwijl de CSS naar "Fonts/" verwijst), dan wordt de verwijzing daarheen
    /// omgezet. Lukt dat niet en is de verwijzing één van meerdere alternatieven in een CSS-lijst
    /// (zoals <c>src: url(a.ttf), url(a.woff2)</c> in een @font-face), dan wordt dat alternatief
    /// verwijderd. Wat overblijft, wordt gemeld.
    /// </summary>
    /// <returns>Nieuwe inhoud per gewijzigd bestand (pad binnen de zip).</returns>
    private static Dictionary<string, string> RepairResourceReferences(
        ZipArchive archive, XElement package, string opfDir, List<string> notes)
    {
        var rewritten = new Dictionary<string, string>();

        var entriesByFileName = archive.Entries
            .Where(e => !e.FullName.EndsWith('/') && e.FullName != "mimetype"
                        && !e.FullName.StartsWith("META-INF/", StringComparison.OrdinalIgnoreCase))
            .GroupBy(e => Path.GetFileName(e.FullName), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Select(e => e.FullName).ToList(), StringComparer.OrdinalIgnoreCase);

        foreach (var (path, isCss) in EpubResources.ContentFiles(package, opfDir))
        {
            var entry = EpubXml.FindEntry(archive, path);
            if (entry == null) continue;

            var text = EpubXml.ReadAllText(entry);
            var missing = EpubResources.FindReferences(path, text, isCss)
                .Where(r => EpubXml.FindEntry(archive, r.TargetPath) == null)
                .ToList();
            if (missing.Count == 0) continue;

            // Van achter naar voren, zodat posities van eerdere verwijzingen geldig blijven.
            foreach (var reference in missing.OrderByDescending(r => r.MatchIndex))
            {
                var fileName = Path.GetFileName(reference.TargetPath);
                if (entriesByFileName.TryGetValue(fileName, out var candidates) && candidates.Count == 1)
                {
                    var target = candidates[0];
                    var newValue = EscapeReference(MakeRelative(EpubXml.GetDirectory(path), target) + reference.Suffix, isCss);
                    text = text[..reference.ValueIndex] + newValue + text[(reference.ValueIndex + reference.ValueLength)..];
                    EnsureInManifest(package, opfDir, target, notes);
                    notes.Add($"Verwijzing in '{path}' naar ontbrekend '{reference.RawValue}' omgezet naar '{newValue}'.");
                }
                else if (isCss && TryRemoveFromCssList(ref text, reference))
                {
                    notes.Add($"Verwijzing in '{path}' naar ontbrekend '{reference.RawValue}' verwijderd " +
                              "(er blijven andere alternatieven over).");
                }
                else
                {
                    notes.Add($"Verwijzing in '{path}' naar ontbrekend '{reference.RawValue}' kon niet automatisch " +
                              "worden hersteld; voeg het bestand toe of pas de verwijzing handmatig aan.");
                }
            }

            rewritten[path] = text;
        }

        return rewritten;
    }

    private static string EscapeReference(string value, bool isCss)
    {
        value = value.Replace(" ", "%20");
        return isCss ? value : value.Replace("&", "&amp;").Replace("\"", "&quot;").Replace("'", "&#39;");
    }

    /// <summary>
    /// Verwijdert <c>url(...) format(...)</c> uit een kommagescheiden CSS-lijst, inclusief
    /// het bijbehorende scheidingsteken. Geeft false als het het enige item is.
    /// </summary>
    private static bool TryRemoveFromCssList(ref string text, ResourceReference reference)
    {
        var start = reference.MatchIndex;
        var end = start + reference.MatchLength;

        var format = System.Text.RegularExpressions.Regex.Match(text[end..], @"^\s*format\([^)]*\)");
        if (format.Success) end += format.Length;

        var before = start - 1;
        while (before >= 0 && char.IsWhiteSpace(text[before])) before--;
        if (before >= 0 && text[before] == ',')
        {
            text = text[..before] + text[end..];
            return true;
        }

        var after = end;
        while (after < text.Length && char.IsWhiteSpace(text[after])) after++;
        if (after < text.Length && text[after] == ',')
        {
            after++;
            while (after < text.Length && char.IsWhiteSpace(text[after])) after++;
            text = text[..start] + text[after..];
            return true;
        }

        return false;
    }

    private static void EnsureInManifest(XElement package, string opfDir, string fullPath, List<string> notes)
    {
        var manifest = package.Element(EpubXml.Opf + "manifest");
        if (manifest == null) return;

        var listed = manifest.Elements(EpubXml.Opf + "item").Any(i =>
            (string?)i.Attribute("href") is { } href
            && EpubXml.ResolveRelativePath(opfDir, Uri.UnescapeDataString(href)) == fullPath);
        if (listed) return;

        var id = FindFreeManifestId(package, "res");
        var hrefRelativeToOpf = MakeRelative(opfDir, fullPath);
        var mediaType = EpubResources.MediaTypeForNewItem(fullPath);
        manifest.Add(new XElement(EpubXml.Opf + "item",
            new XAttribute("id", id),
            new XAttribute("href", hrefRelativeToOpf),
            new XAttribute("media-type", mediaType)));
        notes.Add($"Manifest-item '{id}' toegevoegd voor '{fullPath}' ({mediaType}).");
    }

    private static void CleanManifestAndSpine(ZipArchive archive, XElement package, string opfDir, List<string> notes)
    {
        var manifest = package.Element(EpubXml.Opf + "manifest");
        var validIds = new HashSet<string>();

        if (manifest != null)
        {
            var itemsToRemove = new List<XElement>();
            // ToList(): hieronder worden items direct verwijderd tijdens het doorlopen.
            foreach (var item in manifest.Elements(EpubXml.Opf + "item").ToList())
            {
                var id = (string?)item.Attribute("id");
                var href = (string?)item.Attribute("href");
                var mediaType = (string?)item.Attribute("media-type");

                if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(href) || string.IsNullOrWhiteSpace(mediaType))
                {
                    itemsToRemove.Add(item);
                }
                else if (EpubXml.FindEntry(archive, EpubXml.ResolveRelativePath(opfDir, Uri.UnescapeDataString(href))) == null
                         && !(((string?)item.Attribute("properties"))?.Split(' ').Contains("nav") ?? false))
                {
                    // Een manifest-item zonder bestand (EPUBCheck RSC-001) laat Send to Kindle
                    // het boek weigeren. Het navigatiedocument laten we staan: dat is verplicht.
                    item.Remove();
                    notes.Add($"Manifest-item '{id}' verwijderd: het bestand '{href}' staat niet in het archief.");
                }
                else
                {
                    validIds.Add(id);
                }
            }

            var toc = (string?)package.Element(EpubXml.Opf + "spine")?.Attribute("toc");
            if (toc != null && !validIds.Contains(toc))
            {
                package.Element(EpubXml.Opf + "spine")!.Attribute("toc")!.Remove();
                notes.Add($"spine/@toc verwees naar het verwijderde of onbekende item '{toc}' en is verwijderd.");
            }

            foreach (var item in itemsToRemove)
            {
                item.Remove();
            }

            if (itemsToRemove.Count > 0)
            {
                notes.Add($"{itemsToRemove.Count} incompleet/ongeldig manifest-item(s) verwijderd.");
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
                notes.Add($"{itemRefsToRemove.Count} ongeldige spine-itemref(s) (met ontbrekende of lege idref) verwijderd.");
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
            notes.Add("Geen dc:identifier gevonden; een nieuwe (willekeurige UUID) is toegevoegd.");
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
            notes.Add($"package/@unique-identifier hersteld en gekoppeld aan dc:identifier id=\"{idValue}\".");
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
                var relativeToOpf = MakeRelative(opfDir, absolute);

                var children = ParsePoints(np.Elements(EpubXml.Ncx + "navPoint"));
                result.Add(new NavEntry(label, relativeToOpf, children));
            }
            return result;
        }

        return ParsePoints(navMap.Elements(EpubXml.Ncx + "navPoint"));
    }

    private static string MakeRelative(string baseDir, string targetPath)
    {
        if (string.IsNullOrEmpty(baseDir)) return targetPath;
        var baseParts = baseDir.Split('/');
        var targetParts = targetPath.Split('/');

        var common = 0;
        while (common < baseParts.Length && common < targetParts.Length - 1 && baseParts[common] == targetParts[common])
        {
            common++;
        }

        var ups = baseParts.Length - common;
        var relParts = new List<string>();
        for (var i = 0; i < ups; i++) relParts.Add("..");
        for (var i = common; i < targetParts.Length; i++) relParts.Add(targetParts[i]);

        return relParts.Count == 0 ? targetPath : string.Join("/", relParts);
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
        IReadOnlyDictionary<string, string> rewrittenEntries,
        string? navFileFullPath,
        string? navContent)
    {
        if (File.Exists(outputPath)) File.Delete(outputPath);

        using var outputStream = new FileStream(outputPath, FileMode.CreateNew);
        using var destArchive = new ZipArchive(outputStream, ZipArchiveMode.Create);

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

            if (entry.FullName == opfPath)
            {
                var newEntry = destArchive.CreateEntry(entry.FullName, CompressionLevel.Optimal);
                using var entryStream = newEntry.Open();
                using var writer = new StreamWriter(entryStream, new UTF8Encoding(false));
                updatedOpf.Save(writer);
                continue;
            }

            if (rewrittenEntries.TryGetValue(entry.FullName, out var newContent))
            {
                var newEntry = destArchive.CreateEntry(entry.FullName, CompressionLevel.Optimal);
                using var entryStream = newEntry.Open();
                using var writer = new StreamWriter(entryStream, new UTF8Encoding(false));
                writer.Write(newContent);
                continue;
            }

            var copiedEntry = destArchive.CreateEntry(entry.FullName, CompressionLevel.Optimal);
            using var sourceStream = entry.Open();
            using var destStream = copiedEntry.Open();
            sourceStream.CopyTo(destStream);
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
}