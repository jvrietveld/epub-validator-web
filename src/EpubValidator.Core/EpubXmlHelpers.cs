using System.IO.Compression;
using System.Xml.Linq;

namespace EpubValidator;

/// <summary>
/// Verzameling van XML-namespaces die in epub-bestanden voorkomen, plus
/// een paar kleine hulpmethodes voor het werken met zip-entries en paden.
/// </summary>
internal static class EpubXml
{
    public static readonly XNamespace Container = "urn:oasis:names:tc:opendocument:xmlns:container";
    public static readonly XNamespace Opf = "http://www.idpf.org/2007/opf";
    public static readonly XNamespace Dc = "http://purl.org/dc/elements/1.1/";
    public static readonly XNamespace Ncx = "http://www.daisy.org/z3986/2005/ncx/";
    public static readonly XNamespace Xhtml = "http://www.w3.org/1999/xhtml";
    public static readonly XNamespace EpubOps = "http://www.idpf.org/2007/ops";

    /// <summary>
    /// Zoek een zip-entry op exacte (case-sensitive) padnaam, met '/' als scheidingsteken.
    /// </summary>
    public static ZipArchiveEntry? FindEntry(ZipArchive archive, string fullName)
        => archive.GetEntry(fullName) ?? archive.Entries.FirstOrDefault(e => e.FullName == fullName);

    /// <summary>
    /// Combineert een basis-map (bv. de map van het .opf-bestand) met een relatief href
    /// tot een pad zoals dat in de zip-entries voorkomt. Ondersteunt "../" en "./".
    /// </summary>
    public static string ResolveRelativePath(string baseDir, string relativeHref)
    {
        // Query strings / fragments eraf halen, die horen niet bij het bestandspad.
        var href = relativeHref.Split('#')[0];
        if (string.IsNullOrEmpty(href)) return baseDir;

        var combined = string.IsNullOrEmpty(baseDir) ? href : $"{baseDir}/{href}";
        var parts = combined.Split('/');
        var stack = new List<string>();
        foreach (var part in parts)
        {
            if (part == "." || part == "") continue;
            if (part == "..")
            {
                if (stack.Count > 0) stack.RemoveAt(stack.Count - 1);
            }
            else
            {
                stack.Add(part);
            }
        }
        return string.Join("/", stack);
    }

    public static string GetDirectory(string path)
    {
        var idx = path.LastIndexOf('/');
        return idx < 0 ? "" : path[..idx];
    }

    public static XDocument LoadXml(ZipArchiveEntry entry)
    {
        using var stream = entry.Open();
        return XDocument.Load(stream, LoadOptions.PreserveWhitespace);
    }

    public static string ReadAllText(ZipArchiveEntry entry)
    {
        using var stream = entry.Open();
        using var reader = new StreamReader(stream, System.Text.Encoding.UTF8);
        return reader.ReadToEnd();
    }
}
