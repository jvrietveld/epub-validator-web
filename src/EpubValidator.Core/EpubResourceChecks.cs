using System.IO.Compression;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace EpubValidator;

/// <summary>
/// Controles en reparaties rond bronbestanden in een epub die Amazon (Send to Kindle)
/// en EPUBCheck afkeuren, maar die buiten de basisstructuur van de package vallen:
///  - url()-verwijzingen in CSS naar bestanden die niet in het archief staan,
///  - manifest-items waarvan het bestand op een andere plek staat,
///  - font-media-types die niet bij de bestandsextensie passen,
///  - ongeldige MARC-relatorcodes (rollen) bij makers,
///  - achtergebleven hulpbestanden (Calibre-bladwijzers, macOS-metadata),
///  - bestanden in het archief die niet in het manifest staan.
/// De validator gebruikt <see cref="Check"/>; de converter <see cref="Repair"/>.
/// </summary>
internal static class EpubResourceChecks
{
    /// <summary>Hulpbestanden die niet in een epub horen en veilig weg kunnen.</summary>
    private static bool IsLeftoverFile(string fullName)
    {
        var name = fullName.Split('/')[^1];
        return fullName == "META-INF/calibre_bookmarks.txt"
               || fullName.StartsWith("__MACOSX/", StringComparison.Ordinal)
               || name == ".DS_Store"
               || name == "Thumbs.db";
    }

    /// <summary>Toegestane media-types per font-extensie (EPUB 3.3 core media types).</summary>
    private static readonly Dictionary<string, (string Preferred, string[] Accepted)> FontTypes =
        new(StringComparer.OrdinalIgnoreCase)
        {
            [".ttf"] = ("font/ttf", ["font/ttf", "application/font-sfnt", "application/vnd.ms-opentype"]),
            [".otf"] = ("font/otf", ["font/otf", "application/font-sfnt", "application/vnd.ms-opentype"]),
            [".woff"] = ("font/woff", ["font/woff", "application/font-woff"]),
            [".woff2"] = ("font/woff2", ["font/woff2"]),
        };

    // url(...) met of zonder aanhalingstekens.
    private static readonly Regex CssUrl = new(
        @"url\(\s*(?:'(?<u>[^']*)'|""(?<u>[^""]*)""|(?<u>[^)'""\s]*))\s*\)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex FontFaceSrc = new(
        @"(?<pre>@font-face\s*\{[^}]*?\bsrc\s*:)(?<val>[^;}]*)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex MarcRelator = new("^[a-z]{3}$", RegexOptions.Compiled);

    private sealed record ManifestItem(XElement Element, string Id, string Href, string MediaType, string FullPath);

    private static List<ManifestItem> ReadManifest(XElement package, string opfDir)
    {
        var manifest = package.Element(EpubXml.Opf + "manifest");
        if (manifest == null) return new();
        return manifest.Elements(EpubXml.Opf + "item")
            .Select(i => (El: i, Id: (string?)i.Attribute("id"), Href: (string?)i.Attribute("href"),
                Type: (string?)i.Attribute("media-type")))
            .Where(t => !string.IsNullOrWhiteSpace(t.Id) && !string.IsNullOrWhiteSpace(t.Href)
                        && !string.IsNullOrWhiteSpace(t.Type))
            .Select(t => new ManifestItem(t.El, t.Id!, t.Href!, t.Type!,
                EpubXml.ResolveRelativePath(opfDir, Uri.UnescapeDataString(t.Href!))))
            .ToList();
    }

    private static bool IsLocalReference(string url)
        => !string.IsNullOrWhiteSpace(url)
           && !url.StartsWith('#')
           && !Regex.IsMatch(url, "^[a-zA-Z][a-zA-Z0-9+.-]*:"); // data:, http:, https:, ...

    private static string StripQueryAndFragment(string url)
        => url.Split('#')[0].Split('?')[0];

    /// <summary>
    /// Zoekt een bestand met dezelfde naam (hoofdletterongevoelig) elders in het archief.
    /// Geeft alleen een resultaat als er precies één kandidaat is, om niet te gokken.
    /// </summary>
    private static string? FindUniqueCandidate(ZipArchive archive, string missingPath)
    {
        var fileName = missingPath.Split('/')[^1];
        var candidates = archive.Entries
            .Where(e => !e.FullName.EndsWith('/')
                        && string.Equals(e.FullName.Split('/')[^1], fileName, StringComparison.OrdinalIgnoreCase))
            .Select(e => e.FullName)
            .ToList();
        return candidates.Count == 1 ? candidates[0] : null;
    }

    private static bool Exists(ZipArchive archive, string fullPath) => EpubXml.FindEntry(archive, fullPath) != null;

    // ------------------------------------------------------------------ validatie

    public static void Check(ZipArchive archive, string opfPath, XElement package, ValidationResult result)
    {
        var opfDir = EpubXml.GetDirectory(opfPath);
        var items = ReadManifest(package, opfDir);

        // Manifest-items waarvan het bestand ontbreekt, maar elders wel te vinden is.
        foreach (var item in items.Where(i => !Exists(archive, i.FullPath)))
        {
            var candidate = FindUniqueCandidate(archive, item.FullPath);
            if (candidate != null)
            {
                result.Add(Severity.Warning, "MANIFEST_FILE_MISPLACED",
                    $"Manifest-item '{item.Id}' verwijst naar '{item.FullPath}', maar het bestand staat op '{candidate}'.",
                    autoFixable: true);
            }
        }

        // Verwijzingen in CSS.
        foreach (var css in items.Where(i => i.MediaType == "text/css"))
        {
            var entry = EpubXml.FindEntry(archive, css.FullPath);
            if (entry == null) continue;
            var cssDir = EpubXml.GetDirectory(css.FullPath);
            var text = EpubXml.ReadAllText(entry);

            foreach (Match m in CssUrl.Matches(text))
            {
                var url = m.Groups["u"].Value.Trim();
                if (!IsLocalReference(url)) continue;
                var target = EpubXml.ResolveRelativePath(cssDir, Uri.UnescapeDataString(StripQueryAndFragment(url)));
                if (Exists(archive, target)) continue;

                var candidate = FindUniqueCandidate(archive, target);
                var fixable = candidate != null || IsRemovableFontSource(text, m.Index);
                result.Add(Severity.Error, "CSS_REFERENCE_MISSING",
                    $"CSS-bestand '{css.FullPath}' verwijst naar '{url}' ({target}), maar dat bestand bestaat niet" +
                    (candidate != null ? $"; het staat wel op '{candidate}'." : "."),
                    autoFixable: fixable);
            }
        }

        // Font-media-types.
        foreach (var item in items)
        {
            if (!FontTypes.TryGetValue(Path.GetExtension(item.FullPath), out var ft)) continue;
            if (ft.Accepted.Contains(item.MediaType)) continue;
            result.Add(Severity.Warning, "FONT_MEDIA_TYPE",
                $"Font '{item.FullPath}' heeft media-type '{item.MediaType}'; verwacht wordt '{ft.Preferred}'.",
                autoFixable: true);
        }

        // MARC-relatorcodes.
        var metadata = package.Element(EpubXml.Opf + "metadata");
        if (metadata != null)
        {
            foreach (var (_, value, label) in FindInvalidRoles(metadata))
            {
                result.Add(Severity.Error, "INVALID_MARC_ROLE",
                    $"Ongeldige rol '{value}' bij {label}; dit moet een MARC-relatorcode zijn (bijv. 'aut' voor auteur).",
                    autoFixable: true);
            }
        }

        // Achtergebleven hulpbestanden en bestanden buiten het manifest.
        var manifestPaths = items.Select(i => i.FullPath).ToHashSet(StringComparer.Ordinal);
        foreach (var entry in archive.Entries)
        {
            var name = entry.FullName;
            if (name.EndsWith('/') || name == "mimetype" || name == opfPath) continue;

            if (IsLeftoverFile(name))
            {
                result.Add(Severity.Warning, "LEFTOVER_FILE",
                    $"Het bestand '{name}' hoort niet in een epub (achtergebleven door een programma) en kan weg.",
                    autoFixable: true);
                continue;
            }

            if (name.StartsWith("META-INF/", StringComparison.Ordinal)) continue;
            if (manifestPaths.Contains(name)) continue;
            // Wordt dit bestand gerepareerd via een verkeerd geplaatst manifest-item, dan niet dubbel melden.
            if (items.Any(i => !Exists(archive, i.FullPath) && FindUniqueCandidate(archive, i.FullPath) == name)) continue;

            result.Add(Severity.Warning, "FILE_NOT_IN_MANIFEST",
                $"Het bestand '{name}' staat in het archief maar niet in het manifest.");
        }
    }

    /// <summary>
    /// Een url() in een @font-face src-lijst met meerdere alternatieven kan veilig weg:
    /// de lezer valt dan terug op een van de andere bronnen.
    /// </summary>
    private static bool IsRemovableFontSource(string css, int urlIndex)
    {
        foreach (Match m in FontFaceSrc.Matches(css))
        {
            var val = m.Groups["val"];
            if (urlIndex < val.Index || urlIndex >= val.Index + val.Length) continue;
            return SplitTopLevel(val.Value).Count > 1;
        }
        return false;
    }

    private static IEnumerable<(XElement Owner, string Value, string Label)> FindInvalidRoles(XElement metadata)
    {
        // EPUB 3: <meta property="role" refines="#id" scheme="marc:relators">
        foreach (var meta in metadata.Elements(EpubXml.Opf + "meta")
                     .Where(m => (string?)m.Attribute("property") == "role"))
        {
            var scheme = (string?)meta.Attribute("scheme");
            if (scheme != null && scheme != "marc:relators") continue;
            var value = meta.Value.Trim();
            if (MarcRelator.IsMatch(value)) continue;
            var refines = ((string?)meta.Attribute("refines") ?? "").TrimStart('#');
            yield return (meta, value, refines.Length > 0 ? $"'#{refines}'" : "een maker");
        }

        // EPUB 2: <dc:creator opf:role="...">
        foreach (var el in metadata.Elements()
                     .Where(e => e.Name == EpubXml.Dc + "creator" || e.Name == EpubXml.Dc + "contributor"))
        {
            var attr = el.Attribute(EpubXml.Opf + "role");
            if (attr == null || MarcRelator.IsMatch(attr.Value.Trim())) continue;
            yield return (el, attr.Value, $"{el.Name.LocalName} '{el.Value.Trim()}'");
        }
    }

    // ------------------------------------------------------------------ reparatie

    /// <summary>Resultaat van <see cref="Repair"/>: aangepaste tekstbestanden en weg te laten entries.</summary>
    public sealed class RepairPlan
    {
        public Dictionary<string, string> ReplacedText { get; } = new(StringComparer.Ordinal);
        public HashSet<string> RemovedEntries { get; } = new(StringComparer.Ordinal);
    }

    public static RepairPlan Repair(ZipArchive archive, string opfPath, XElement package, List<string> notes)
    {
        var plan = new RepairPlan();
        var opfDir = EpubXml.GetDirectory(opfPath);
        var items = ReadManifest(package, opfDir);

        // 1. Manifest-items naar de werkelijke plek van het bestand laten wijzen.
        foreach (var item in items.Where(i => !Exists(archive, i.FullPath)))
        {
            var candidate = FindUniqueCandidate(archive, item.FullPath);
            if (candidate == null) continue;
            var newHref = EpubXml.MakeRelative(opfDir, candidate);
            item.Element.SetAttributeValue("href", newHref);
            notes.Add($"Manifest-item '{item.Id}' verwijst nu naar '{newHref}' (stond op '{item.Href}', bestand ontbrak daar).");
        }

        // 2. CSS-verwijzingen naar ontbrekende bestanden repareren.
        foreach (var css in items.Where(i => i.MediaType == "text/css"))
        {
            var entry = EpubXml.FindEntry(archive, css.FullPath);
            if (entry == null) continue;
            var cssDir = EpubXml.GetDirectory(css.FullPath);
            var original = EpubXml.ReadAllText(entry);
            var cssNotes = new List<string>();

            // 2a. Verwijzing omzetten naar de plek waar het bestand echt staat.
            var text = CssUrl.Replace(original, m =>
            {
                var url = m.Groups["u"].Value.Trim();
                if (!IsLocalReference(url)) return m.Value;
                var target = EpubXml.ResolveRelativePath(cssDir, Uri.UnescapeDataString(StripQueryAndFragment(url)));
                if (Exists(archive, target)) return m.Value;
                var candidate = FindUniqueCandidate(archive, target);
                if (candidate == null) return m.Value;
                var newUrl = EpubXml.MakeRelative(cssDir, candidate);
                cssNotes.Add($"'{url}' → '{newUrl}'");
                return $"url('{newUrl}')";
            });

            // 2b. Nog steeds onvindbare bronnen uit @font-face src-lijsten halen (als er alternatieven zijn).
            text = FontFaceSrc.Replace(text, m =>
            {
                var parts = SplitTopLevel(m.Groups["val"].Value);
                if (parts.Count < 2) return m.Value;
                var kept = parts.Where(p =>
                {
                    var u = CssUrl.Match(p);
                    if (!u.Success) return true;
                    var url = u.Groups["u"].Value.Trim();
                    if (!IsLocalReference(url)) return true;
                    var target = EpubXml.ResolveRelativePath(cssDir, Uri.UnescapeDataString(StripQueryAndFragment(url)));
                    if (Exists(archive, target)) return true;
                    cssNotes.Add($"'{url}' verwijderd uit @font-face (bestand bestaat niet)");
                    return false;
                }).ToList();
                if (kept.Count == parts.Count || kept.Count == 0) return m.Value;
                return m.Groups["pre"].Value + " " + string.Join(",", kept.Select(p => p.Trim()));
            });

            if (text != original)
            {
                plan.ReplacedText[css.FullPath] = text;
                notes.Add($"CSS '{css.FullPath}' gerepareerd: {string.Join("; ", cssNotes)}.");
            }
        }

        // 3. Font-media-types corrigeren.
        foreach (var item in ReadManifest(package, opfDir))
        {
            if (!FontTypes.TryGetValue(Path.GetExtension(item.FullPath), out var ft)) continue;
            if (ft.Accepted.Contains(item.MediaType)) continue;
            item.Element.SetAttributeValue("media-type", ft.Preferred);
            notes.Add($"Media-type van '{item.Href}' gewijzigd van '{item.MediaType}' naar '{ft.Preferred}'.");
        }

        // 4. Ongeldige rollen herstellen.
        var metadata = package.Element(EpubXml.Opf + "metadata");
        if (metadata != null)
        {
            foreach (var (owner, value, label) in FindInvalidRoles(metadata).ToList())
            {
                if (owner.Name == EpubXml.Opf + "meta")
                {
                    var refines = ((string?)owner.Attribute("refines") ?? "").TrimStart('#');
                    var target = metadata.Elements().FirstOrDefault(e => (string?)e.Attribute("id") == refines);
                    if (target?.Name == EpubXml.Dc + "creator")
                    {
                        owner.Value = "aut";
                        owner.SetAttributeValue("scheme", "marc:relators");
                        notes.Add($"Ongeldige rol '{value}' bij {label} vervangen door 'aut' (auteur).");
                    }
                    else
                    {
                        owner.Remove();
                        notes.Add($"Ongeldige rol '{value}' bij {label} verwijderd.");
                    }
                }
                else if (owner.Name == EpubXml.Dc + "creator")
                {
                    owner.SetAttributeValue(EpubXml.Opf + "role", "aut");
                    notes.Add($"Ongeldige rol '{value}' bij {label} vervangen door 'aut' (auteur).");
                }
                else
                {
                    owner.Attribute(EpubXml.Opf + "role")?.Remove();
                    notes.Add($"Ongeldige rol '{value}' bij {label} verwijderd.");
                }
            }
        }

        // 5. Achtergebleven hulpbestanden weglaten.
        foreach (var entry in archive.Entries.Where(e => IsLeftoverFile(e.FullName)))
        {
            plan.RemovedEntries.Add(entry.FullName);
            notes.Add($"Overbodig bestand '{entry.FullName}' verwijderd.");
        }

        return plan;
    }

    /// <summary>Splitst een CSS-waarde op komma's die niet binnen haakjes of aanhalingstekens staan.</summary>
    private static List<string> SplitTopLevel(string value)
    {
        var parts = new List<string>();
        var depth = 0;
        char? quote = null;
        var start = 0;
        for (var i = 0; i < value.Length; i++)
        {
            var c = value[i];
            if (quote != null) { if (c == quote) quote = null; continue; }
            if (c is '\'' or '"') quote = c;
            else if (c == '(') depth++;
            else if (c == ')') depth = Math.Max(0, depth - 1);
            else if (c == ',' && depth == 0)
            {
                parts.Add(value[start..i]);
                start = i + 1;
            }
        }
        parts.Add(value[start..]);
        return parts.Where(p => !string.IsNullOrWhiteSpace(p)).ToList();
    }
}
