# EpubValidator

Commandline-hulpprogramma (.NET 8) dat epub-bestanden valideert tegen de
belangrijkste structurele eisen van de **EPUB 3** standaard, en bestanden die
daar niet aan voldoen automatisch converteert.

Er zijn geen externe NuGet-pakketten nodig: alles is gebouwd op de standaard
.NET-bibliotheek (`System.IO.Compression` voor de zip/OCF-container,
`System.Xml.Linq` voor het package-document, de container, de NCX en het
navigatiedocument).

## Bouwen

```bash
dotnet build -c Release
```

## Gebruik

```bash
dotnet run -- <bestand.epub> [opties]

# of, na publiceren:
dotnet publish -c Release -o publish
./publish/EpubValidator <bestand.epub>
```

Opties:

| Optie | Betekenis |
|---|---|
| `-o, --output <bestand>` | Pad voor het geconverteerde bestand (standaard: zie [Naamgeving](#naamgeving-van-het-uitvoerbestand)) |
| `--no-convert` | Alleen valideren, niet automatisch converteren |
| `--legacy-name` | Gebruik de oude naamgeving: `<naam>-epub3.epub` naast het origineel |
| `-h, --help` | Toon help |

## Naamgeving van het uitvoerbestand

Het geconverteerde bestand wordt standaard naast het origineel opgeslagen, met een
naam die is opgebouwd uit de metadata van de publicatie zelf:

```
[schrijver]-[titel]-[jaartal]-[epub-versie].epub
```

Bijvoorbeeld: `Multatuli-Max Havelaar-1860-epub3.epub`.

De onderdelen komen uit het package-document:

| Onderdeel | Bron | Terugval |
|---|---|---|
| Schrijver | eerste `dc:creator`; `Achternaam, Voornaam` wordt omgedraaid naar `Voornaam Achternaam` | `Onbekende auteur` |
| Titel | eerste `dc:title` | bestandsnaam van het origineel |
| Jaartal | eerste viercijferige jaartal uit `dc:date` | jaar uit `dcterms:modified`, anders `zj` (zonder jaar) |
| Epub-versie | versie van het resultaat, dus `epub3` na conversie | `epub` |

Elk onderdeel wordt opgeschoond voor gebruik in een bestandsnaam: tekens die niet
in een bestandsnaam mogen voorkomen (zoals `:` en `/`) worden vervangen door een
spatie, opeenvolgende spaties worden samengevouwen en te lange onderdelen worden
afgekapt. Bestaat de doelnaam al, dan wordt er ` (2)`, ` (3)`, ... toegevoegd, zodat
een eerdere conversie nooit ongemerkt overschreven wordt.

Met `-o/--output` geeft u een eigen pad op; dat heeft altijd voorrang. Met
`--legacy-name` keert het oude gedrag (`<naam>-epub3.epub`) terug.

## Wat wordt er gecontroleerd?

- **OCF-container**: `mimetype` als eerste, ongecomprimeerde entry met exact
  de inhoud `application/epub+zip`; aanwezigheid en geldigheid van
  `META-INF/container.xml` en het daarin verwezen package-document.
- **Package-document**: `version="3.0"` (of hoger), verplichte metadata
  (`dc:identifier`, `dc:title`, `dc:language`, `meta property="dcterms:modified"`),
  een geldig `unique-identifier`.
- **Manifest & spine**: alle manifest-items hebben `id`/`href`/`media-type`,
  verwezen bestanden bestaan, spine-`itemref`s verwijzen naar bestaande
  manifest-items, en er is een navigatiedocument (`properties="nav"`) —
  verplicht in EPUB 3, in tegenstelling tot EPUB 2 (dat een NCX gebruikte).

Dit is een pragmatische validator gericht op de meest voorkomende eisen uit
de EPUB 3 specificatie — geen volledige vervanging voor een officiële,
uitputtende validator zoals [EPUBCheck](https://github.com/w3c/epubcheck).

## Wat doet de conversie?

Voor bestanden die niet conform zijn:

1. `package/@version` wordt op `3.0` gezet.
2. Een ontbrekend `<meta property="dcterms:modified">` wordt toegevoegd.
3. `unique-identifier` wordt hersteld/gekoppeld aan een `dc:identifier`
   (en er wordt een identifier aangemaakt als er helemaal geen is).
4. Als er nog geen navigatiedocument is, wordt er een `nav.xhtml`
   gegenereerd — op basis van de inhoudsopgave uit een eventueel aanwezig
   NCX-bestand — en toegevoegd aan manifest (`properties="nav"`).
5. Het archief wordt herschreven met een correcte OCF-structuur.

Het bestaande NCX-bestand blijft behouden voor achterwaartse compatibiliteit
met leesapparatuur die nog geen EPUB 3-navigatie ondersteunt.

Zaken die de tool niet kan repareren (bijvoorbeeld ontbrekende
contentbestanden, of een epub zonder enige NCX/inhoudsopgave om uit te
putten) worden gerapporteerd, maar blokkeren de conversie niet — in dat
geval wordt een leeg navigatiedocument aangemaakt dat u handmatig kunt
aanvullen.

## Afsluitcodes

| Code | Betekenis |
|---|---|
| 0 | Bestand is (na eventuele conversie) conform EPUB 3 |
| 1 | Ongeldig gebruik / bestand niet gevonden |
| 2 | Niet conform, `--no-convert` opgegeven |
| 3 | Niet conform en conversie niet mogelijk (bestand te beschadigd) |
| 4 | Conversie is mislukt door een onverwachte fout |
| 5 | Na conversie resteren nog problemen |
