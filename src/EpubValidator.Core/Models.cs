namespace EpubValidator;

/// <summary>
/// Ernst van een validatiebevinding.
/// </summary>
public enum Severity
{
    Info,
    Warning,
    Error
}

/// <summary>
/// Eén concrete bevinding tijdens het valideren van een epub-bestand.
/// </summary>
public sealed class ValidationIssue
{
    public Severity Severity { get; }
    public string Code { get; }
    public string Message { get; }

    public ValidationIssue(Severity severity, string code, string message)
    {
        Severity = severity;
        Code = code;
        Message = message;
    }

    public override string ToString()
    {
        var tag = Severity switch
        {
            Severity.Error => "FOUT",
            Severity.Warning => "WAARSCHUWING",
            _ => "INFO"
        };
        return $"[{tag}] ({Code}) {Message}";
    }
}

/// <summary>
/// Resultaat van het valideren van een epub-bestand, inclusief de gegevens
/// die de converter nodig heeft om het bestand naar EPUB 3 om te zetten.
/// </summary>
public sealed class ValidationResult
{
    public string FilePath { get; }
    public List<ValidationIssue> Issues { get; } = new();

    /// <summary>Pad (binnen de zip) naar het .opf package-document, indien gevonden.</summary>
    public string? OpfPath { get; set; }

    /// <summary>De gevonden package-versie, bv. "2.0", "3.0", of null als onbekend.</summary>
    public string? PackageVersion { get; set; }

    /// <summary>De titel uit dc:title, indien aanwezig.</summary>
    public string? Title { get; set; }

    /// <summary>De schrijver uit dc:creator (genormaliseerd naar "Voornaam Achternaam"), indien aanwezig.</summary>
    public string? Creator { get; set; }

    /// <summary>Het publicatiejaar (vier cijfers) uit dc:date of dcterms:modified, indien afleidbaar.</summary>
    public string? PublicationYear { get; set; }

    /// <summary>Pad (binnen de zip) naar een reeds aanwezig NCX-bestand, indien aanwezig.</summary>
    public string? NcxPath { get; set; }

    /// <summary>True als er al een EPUB3 navigatiedocument (properties="nav") aanwezig is.</summary>
    public bool HasNavDocument { get; set; }

    /// <summary>True als er een dcterms:modified meta-element aanwezig is.</summary>
    public bool HasDcTermsModified { get; set; }

    /// <summary>True als het zip-bestand zelf niet gelezen kon worden (fataal).</summary>
    public bool IsFatallyBroken { get; set; }

    public ValidationResult(string filePath)
    {
        FilePath = filePath;
    }

    public bool HasErrors => Issues.Any(i => i.Severity == Severity.Error);

    /// <summary>
    /// Is dit bestand, voor zover wij kunnen nagaan, conform de EPUB 3 standaard?
    /// </summary>
    public bool IsEpub3Compliant => !IsFatallyBroken && !HasErrors;

    /// <summary>
    /// Heeft dit bestand een automatische conversiepoging naar EPUB3 zin?
    /// (Als het bestand fataal kapot is, valt er niets te converteren.)
    /// </summary>
    public bool CanAttemptConversion => !IsFatallyBroken && OpfPath != null;

    public void Add(Severity severity, string code, string message)
        => Issues.Add(new ValidationIssue(severity, code, message));
}
