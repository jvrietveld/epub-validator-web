using System.IO.Compression;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace EpubValidator.Web;

/// <summary>
/// Zoekt de cover-afbeelding in een epub. Volgorde van zoeken:
///  1. EPUB 3: manifest-item met properties="cover-image"
///  2. EPUB 2: &lt;meta name="cover" content="[id]"/&gt;
///  3. &lt;guide&gt;&lt;reference type="cover"&gt; of een xhtml-item met "cover" in id/href:
///     de eerste afbeelding op die pagina
///  4. een afbeelding met "cover" in id of href
/// </summary>
public static partial class CoverExtractor
{
    public sealed record Cover(byte[] Data, string Extension, string MediaType);

    private static readonly Dictionary<string, string> MediaTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        [".jpg"] = "image/jpeg",
        [".jpeg"] = "image/jpeg",
        [".png"] = "image/png",
        [".gif"] = "image/gif",
        [".webp"] = "image/webp",
        [".svg"] = "image/svg+xml",
    };

    public static string? MediaTypeFor(string fileName) =>
        MediaTypes.TryGetValue(Path.GetExtension(fileName), out var mt) ? mt : null;

    /// <summary>Geeft de cover terug, of null als er geen (bruikbare) cover in het boek zit.</summary>
    public static Cover? Extract(string epubPath)
    {
        try
        {
            using var zip = ZipFile.OpenRead(epubPath);
            var opfPath = FindOpfPath(zip);
            if (opfPath is null) return null;

            var opfEntry = Find(zip, opfPath);
            if (opfEntry is null) return null;

            XDocument opf;
            using (var s = opfEntry.Open()) opf = XDocument.Load(s);

            var opfDir = Dir(opfPath);
            var items = opf.Descendants().Where(e => e.Name.LocalName == "item")
                .Select(e => new Item(
                    (string?)e.Attribute("id") ?? "",
                    Uri.UnescapeDataString((string?)e.Attribute("href") ?? ""),
                    (string?)e.Attribute("media-type") ?? "",
                    (string?)e.Attribute("properties") ?? ""))
                .Where(i => i.Href.Length > 0)
                .ToList();

            Cover? FromItem(Item? item) =>
                item is not null && IsImage(item) ? Load(zip, Resolve(opfDir, item.Href)) : null;

            // 1. EPUB 3
            var cover = FromItem(items.FirstOrDefault(i =>
                i.Properties.Split(' ', StringSplitOptions.RemoveEmptyEntries).Contains("cover-image")));
            if (cover is not null) return cover;

            // 2. EPUB 2 <meta name="cover">
            var coverId = opf.Descendants()
                .Where(e => e.Name.LocalName == "meta" && (string?)e.Attribute("name") == "cover")
                .Select(e => (string?)e.Attribute("content"))
                .FirstOrDefault();
            if (coverId is not null)
            {
                cover = FromItem(items.FirstOrDefault(i => i.Id == coverId))
                        // Sommige boeken zetten hier het href in plaats van het id.
                        ?? FromItem(items.FirstOrDefault(i => i.Href == coverId));
                if (cover is not null) return cover;
            }

            // 3. Coverpagina (guide of xhtml met "cover" in de naam): eerste afbeelding daarop.
            var pages = opf.Descendants()
                .Where(e => e.Name.LocalName == "reference" &&
                            string.Equals((string?)e.Attribute("type"), "cover", StringComparison.OrdinalIgnoreCase))
                .Select(e => Uri.UnescapeDataString((string?)e.Attribute("href") ?? ""))
                .Concat(items.Where(i => i.MediaType.Contains("html") && MentionsCover(i)).Select(i => i.Href))
                .Where(h => h.Length > 0)
                .Distinct();
            foreach (var page in pages)
            {
                cover = FromPage(zip, Resolve(opfDir, page));
                if (cover is not null) return cover;
            }

            // 4. Afbeelding met "cover" in id of href.
            return FromItem(items.FirstOrDefault(i => IsImage(i) && MentionsCover(i)));
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or System.Xml.XmlException)
        {
            return null;
        }
    }

    private sealed record Item(string Id, string Href, string MediaType, string Properties);

    private static bool IsImage(Item i) =>
        i.MediaType.StartsWith("image/", StringComparison.OrdinalIgnoreCase) || MediaTypeFor(i.Href) is not null;

    private static bool MentionsCover(Item i) =>
        i.Id.Contains("cover", StringComparison.OrdinalIgnoreCase) ||
        Path.GetFileName(i.Href).Contains("cover", StringComparison.OrdinalIgnoreCase);

    private static Cover? FromPage(ZipArchive zip, string pagePath)
    {
        var entry = Find(zip, pagePath);
        if (entry is null) return null;

        string html;
        using (var r = new StreamReader(entry.Open())) html = r.ReadToEnd();

        // Bewust met een regex: oudere epubs bevatten vaak HTML-entiteiten waar een XML-parser over struikelt.
        var m = ImageRefRegex().Match(html);
        return m.Success ? Load(zip, Resolve(Dir(pagePath), Uri.UnescapeDataString(m.Groups["src"].Value))) : null;
    }

    /// <summary>Maximale (gedecomprimeerde) grootte van een cover-afbeelding.</summary>
    private const long MaxCoverBytes = 50L * 1024 * 1024;

    private static Cover? Load(ZipArchive zip, string path)
    {
        var mediaType = MediaTypeFor(path);
        if (mediaType is null) return null;

        var entry = Find(zip, path);
        if (entry is null || entry.Length == 0) return null;

        // Bewust op de werkelijk uitgepakte grootte begrenzen, niet op entry.Length:
        // de uncompressed-size in de zip-header is door een aanvaller te vervalsen
        // ("zip bomb"). Een te grote cover leveren we niet, maar hij blokkeert de
        // verwerking niet (er is dan simpelweg geen voorvertoning).
        using var s = entry.Open();
        using var ms = new MemoryStream();
        var buffer = new byte[81920];
        int n;
        while ((n = s.Read(buffer, 0, buffer.Length)) > 0)
        {
            if (ms.Length + n > MaxCoverBytes) return null;
            ms.Write(buffer, 0, n);
        }
        if (ms.Length == 0) return null;

        var ext = Path.GetExtension(path).ToLowerInvariant();
        return new Cover(ms.ToArray(), ext == ".jpeg" ? ".jpg" : ext, mediaType);
    }

    private static string? FindOpfPath(ZipArchive zip)
    {
        var container = Find(zip, "META-INF/container.xml");
        if (container is null) return null;
        using var s = container.Open();
        return XDocument.Load(s).Descendants()
            .Where(e => e.Name.LocalName == "rootfile")
            .Select(e => (string?)e.Attribute("full-path"))
            .FirstOrDefault(p => !string.IsNullOrEmpty(p));
    }

    private static ZipArchiveEntry? Find(ZipArchive zip, string path) =>
        zip.GetEntry(path) ??
        zip.Entries.FirstOrDefault(e => string.Equals(e.FullName, path, StringComparison.OrdinalIgnoreCase));

    private static string Dir(string path)
    {
        var idx = path.LastIndexOf('/');
        return idx < 0 ? "" : path[..idx];
    }

    private static string Resolve(string baseDir, string href)
    {
        href = href.Split('#')[0].Split('?')[0];
        var stack = new List<string>();
        foreach (var part in (baseDir.Length == 0 ? href : $"{baseDir}/{href}").Split('/'))
        {
            if (part is "" or ".") continue;
            if (part == "..") { if (stack.Count > 0) stack.RemoveAt(stack.Count - 1); }
            else stack.Add(part);
        }
        return string.Join("/", stack);
    }

    [GeneratedRegex("""<(?:img\b[^>]*?\bsrc|image\b[^>]*?\b(?:xlink:)?href)\s*=\s*["'](?<src>[^"']+)["']""",
        RegexOptions.IgnoreCase)]
    private static partial Regex ImageRefRegex();
}
