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

    /// <summary>Maakt een pad (zoals in de zip) relatief ten opzichte van een map, bv. "../Fonts/a.woff2".</summary>
    public static string MakeRelative(string baseDir, string targetPath)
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

    public static string GetDirectory(string path)
    {
        var idx = path.LastIndexOf('/');
        return idx < 0 ? "" : path[..idx];
    }

    /// <summary>
    /// Bovengrens voor de gedecomprimeerde grootte van één zip-entry die we volledig
    /// in het geheugen inlezen (XML, CSS, tekst). Beschermt tegen "zip bombs": een
    /// entry die in het archief klein is maar uitgepakt enorm wordt. Legitieme
    /// tekstbestanden in een epub blijven hier ruim onder.
    /// </summary>
    public const long MaxEntryBytes = 50L * 1024 * 1024;

    /// <summary>
    /// Opent een zip-entry met een harde leeslimiet: zodra er meer dan
    /// <paramref name="maxBytes"/> bytes uit gelezen zijn, volgt een
    /// <see cref="InvalidDataException"/>. Zo kan een (bewust te laag opgegeven)
    /// uncompressed-size in de zip-header geen onbegrensd geheugengebruik veroorzaken.
    /// </summary>
    public static Stream OpenBounded(ZipArchiveEntry entry, long maxBytes)
        => new LimitedStream(entry.Open(), maxBytes);

    public static XDocument LoadXml(ZipArchiveEntry entry)
    {
        using var stream = OpenBounded(entry, MaxEntryBytes);
        return XDocument.Load(stream, LoadOptions.PreserveWhitespace);
    }

    public static string ReadAllText(ZipArchiveEntry entry)
    {
        using var stream = OpenBounded(entry, MaxEntryBytes);
        using var reader = new StreamReader(stream, System.Text.Encoding.UTF8);
        return reader.ReadToEnd();
    }

    /// <summary>
    /// Alleen-lezen stream die een onderliggende stream doorgeeft, maar afbreekt zodra
    /// er in totaal meer dan <c>maxBytes</c> bytes uit gelezen zijn.
    /// </summary>
    private sealed class LimitedStream(Stream inner, long maxBytes) : Stream
    {
        private long _read;

        private int Track(int n)
        {
            _read += n;
            if (_read > maxBytes)
                throw new InvalidDataException(
                    $"Een bestand in het archief is groter dan de toegestane {maxBytes} bytes (mogelijke zip bomb).");
            return n;
        }

        public override int Read(byte[] buffer, int offset, int count) => Track(inner.Read(buffer, offset, count));
        public override int Read(Span<byte> buffer) => Track(inner.Read(buffer));
        public override int ReadByte()
        {
            var b = inner.ReadByte();
            if (b >= 0) Track(1);
            return b;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => _read; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing) inner.Dispose();
            base.Dispose(disposing);
        }
    }
}
