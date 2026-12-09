using EpubValidator;

// ---------------------------------------------------------------------------
// EpubValidator - commandline-hulpprogramma om epub-bestanden te valideren
// tegen (de belangrijkste eisen van) de EPUB 3 standaard, en om niet-conforme
// bestanden automatisch om te zetten naar EPUB 3.
// ---------------------------------------------------------------------------

if (args.Length == 0 || args.Contains("--help") || args.Contains("-h"))
{
    PrintUsage();
    return args.Length == 0 ? 1 : 0;
}

string? inputPath = null;
string? outputPath = null;
var convert = true;
var validateOnly = false;
var legacyName = false;

for (var i = 0; i < args.Length; i++)
{
    switch (args[i])
    {
        case "-o":
        case "--output":
            if (i + 1 >= args.Length)
            {
                Console.Error.WriteLine("Fout: --output vereist een bestandsnaam.");
                return 1;
            }
            outputPath = args[++i];
            break;
        case "--no-convert":
        case "--validate-only":
            convert = false;
            validateOnly = true;
            break;
        case "--legacy-name":
            legacyName = true;
            break;
        default:
            if (args[i].StartsWith('-'))
            {
                Console.Error.WriteLine($"Onbekende optie: {args[i]}");
                PrintUsage();
                return 1;
            }
            inputPath = args[i];
            break;
    }
}

if (inputPath == null)
{
    Console.Error.WriteLine("Fout: geef een epub-bestand op.");
    PrintUsage();
    return 1;
}

if (!File.Exists(inputPath))
{
    Console.Error.WriteLine($"Fout: bestand niet gevonden: {inputPath}");
    return 1;
}

Console.WriteLine($"Valideren: {inputPath}");
Console.WriteLine(new string('-', 60));

var result = EpubValidatorEngine.Validate(inputPath);

foreach (var issue in result.Issues.OrderByDescending(i => i.Severity))
{
    Console.WriteLine(issue);
}

if (result.Issues.Count == 0)
{
    Console.WriteLine("Geen bevindingen.");
}

Console.WriteLine(new string('-', 60));

if (result.IsEpub3Compliant && (!result.NeedsConversion || validateOnly || !convert))
{
    Console.WriteLine("Resultaat: dit bestand is CONFORM de EPUB 3 standaard. ✅");
    if (result.NeedsConversion)
        Console.WriteLine("Er zijn waarschuwingen die automatisch te repareren zijn (draai zonder --no-convert).");
    return 0;
}

Console.WriteLine(result.IsEpub3Compliant
    ? "Resultaat: dit bestand is conform, maar bevat problemen die automatisch gerepareerd worden. 🔧"
    : "Resultaat: dit bestand is NIET (volledig) conform de EPUB 3 standaard. ❌");

if (validateOnly || !convert)
{
    Console.WriteLine("Conversie is overgeslagen (--no-convert opgegeven).");
    return 2;
}

if (!result.CanAttemptConversion)
{
    Console.WriteLine();
    Console.WriteLine("Automatische conversie is niet mogelijk: het bestand is te ernstig beschadigd");
    Console.WriteLine("(bijvoorbeeld een ontbrekende of onleesbare container.xml of package-document).");
    return 3;
}

outputPath ??= BuildDefaultOutputPath(inputPath, result, legacyName);

Console.WriteLine();
Console.WriteLine($"Converteren naar EPUB 3: {outputPath}");
Console.WriteLine(new string('-', 60));

try
{
    var notes = EpubConverter.Convert(inputPath, outputPath, result);
    foreach (var note in notes)
    {
        Console.WriteLine($" - {note}");
    }
}
catch (Exception ex)
{
    Console.Error.WriteLine($"Conversie mislukt: {ex.Message}");
    return 4;
}

Console.WriteLine(new string('-', 60));
Console.WriteLine("Opnieuw valideren van het geconverteerde bestand...");
var revalidated = EpubValidatorEngine.Validate(outputPath);

foreach (var issue in revalidated.Issues.OrderByDescending(i => i.Severity))
{
    Console.WriteLine(issue);
}

if (revalidated.IsEpub3Compliant)
{
    Console.WriteLine("Het geconverteerde bestand is nu CONFORM de EPUB 3 standaard. ✅");
    Console.WriteLine($"Opgeslagen als: {outputPath}");
    return 0;
}

Console.WriteLine("Het geconverteerde bestand vertoont nog resterende problemen die niet");
Console.WriteLine("automatisch opgelost konden worden (zie bevindingen hierboven).");
return 5;

static string BuildDefaultOutputPath(string inputPath, ValidationResult result, bool legacyName)
{
    if (!legacyName)
    {
        // Het resultaat van de conversie is per definitie EPUB 3, dus dat is de
        // versie die in de bestandsnaam terechtkomt.
        return EpubFileNaming.BuildOutputPath(inputPath, result, "3.0");
    }

    var dir = Path.GetDirectoryName(inputPath);
    var name = Path.GetFileNameWithoutExtension(inputPath);
    var newName = $"{name}-epub3.epub";
    return string.IsNullOrEmpty(dir) ? newName : Path.Combine(dir, newName);
}

static void PrintUsage()
{
    Console.WriteLine("""
        EpubValidator - valideer en converteer epub-bestanden naar EPUB 3

        Gebruik:
          epubvalidator <bestand.epub> [opties]

        Opties:
          -o, --output <bestand>   Pad voor het geconverteerde bestand
                                    (standaard: zie 'Naamgeving' hieronder)
          --no-convert             Alleen valideren, niet automatisch converteren
          --legacy-name            Gebruik de oude naamgeving: <naam>-epub3.epub
          -h, --help                Toon deze help

        Naamgeving:
          Het geconverteerde bestand wordt standaard naast het origineel opgeslagen
          met een naam die is opgebouwd uit de metadata van de publicatie:

            [schrijver]-[titel]-[jaartal]-[epub-versie].epub
            bijvoorbeeld: Multatuli-Max Havelaar-1860-epub3.epub

          De schrijver komt uit dc:creator ("Achternaam, Voornaam" wordt omgedraaid),
          de titel uit dc:title en het jaartal uit dc:date (of anders uit
          dcterms:modified). Ontbreekt er iets, dan wordt teruggevallen op
          'Onbekende auteur', de oorspronkelijke bestandsnaam, respectievelijk 'zj'.
          Bestaat de doelnaam al, dan wordt er een volgnummer toegevoegd.

        Gedrag:
          Het programma valideert het opgegeven epub-bestand tegen de
          belangrijkste structurele eisen van de EPUB 3 standaard:
            - correcte OCF-container (mimetype, META-INF/container.xml)
            - package-document met version="3.0"
            - verplichte metadata (dc:identifier, dc:title, dc:language,
              dcterms:modified)
            - aanwezigheid van een EPUB3-navigatiedocument (nav)
            - consistentie tussen manifest en spine

          Bestanden die niet conform zijn, worden - tenzij --no-convert is
          opgegeven - automatisch omgezet naar EPUB 3: de package-versie wordt
          bijgewerkt, ontbrekende verplichte metadata wordt toegevoegd, en een
          navigatiedocument wordt gegenereerd op basis van een eventueel
          aanwezig NCX-bestand.

        Afsluitcodes:
          0  bestand is (na eventuele conversie) conform EPUB 3
          1  ongeldig gebruik / bestand niet gevonden
          2  niet conform, validatie-only gevraagd
          3  niet conform en conversie niet mogelijk (bestand te beschadigd)
          4  conversie is mislukt door een onverwachte fout
          5  na conversie resteren nog problemen
        """);
}
