# Doel
De standaard uitvoernaam van het geconverteerde bestand wijzigen van `<origineel>-epub3.epub` naar:
`[Naam van de schrijver]-[Titel van het boek]-[jaartal]-[epub-versie].epub`
## Huidige situatie
* `Program.cs:142` bouwt de naam met `BuildDefaultOutputPath()` puur op basis van de bestandsnaam van de invoer.
* `EpubValidatorEngine.ValidatePackageDocument()` leest het package-document al in en controleert `dc:title`, `dc:identifier` en `dc:language`, maar bewaart geen metadatawaarden. `PackageVersion` wordt wel al bewaard (`Models.cs:54`).
* `dc:creator` en `dc:date` worden nu helemaal niet uitgelezen.
* Conclusie: alle benodigde gegevens zijn beschikbaar; er is geen extra parsing van het zip-archief nodig.
## Voorgestelde wijzigingen
### 1. Metadata vastleggen (Models.cs, EpubValidatorEngine.cs)
Nieuwe properties op `ValidationResult`: `Title`, `Creator`, `PublicationYear` (naast het bestaande `PackageVersion`). Deze worden gevuld in `ValidatePackageDocument`, in hetzelfde blok waar de metadata nu al gecontroleerd wordt:
* **Schrijver**: eerste `dc:creator` met inhoud. Een waarde in de vorm `Achternaam, Voornaam` wordt omgedraaid naar `Voornaam Achternaam`. Bij meerdere auteurs alleen de eerste.
* **Titel**: eerste `dc:title` met inhoud.
* **Jaartal**: eerste viercijferige jaartal uit `dc:date`; valt terug op het jaar uit `meta property="dcterms:modified"`.
### 2. Nieuwe hulpklasse EpubFileNaming.cs
Een publieke methode die uit de metadata een veilige bestandsnaam bouwt:
* Patroon: `{schrijver}-{titel}-{jaar}-{epubversie}.epub`.
* **Fallbacks** bij ontbrekende metadata: schrijver naar `Onbekende auteur`, titel naar de bestandsnaam van het origineel (zonder extensie), jaar naar `zj` (zonder jaar).
* **epub-versie**: de versie van het resultaat, dus `epub3` na conversie. Bij gebruik met `--no-convert` de gevonden bronversie, bv. `epub2`.
* **Opschonen per segment**: tekens die ongeldig zijn in Windows/Unix-bestandsnamen verwijderen (`Path.GetInvalidFileNameChars()` plus `:`, `/`, `\`), opeenvolgende spaties samenvouwen, trimmen, afsluitende punten/spaties weghalen, en per segment afkappen op een redelijke lengte zodat het totale pad onder de padlimiet blijft.
* Koppeltekens binnen een titel of naam blijven staan; het scheidingsteken blijft `-` conform de gevraagde opmaak.
* **Botsingen**: bestaat het doelbestand al, dan wordt ` (2)`, ` (3)`, enzovoort toegevoegd in plaats van overschrijven.
### 3. Program.cs aanpassen
`BuildDefaultOutputPath(inputPath)` wordt `BuildDefaultOutputPath(inputPath, result)` en delegeert naar `EpubFileNaming`. Het bestand wordt nog steeds naast het origineel geplaatst. Een expliciete `-o/--output` blijft voorrang houden.
### 4. Nieuwe optie, help en README
* `--legacy-name`: gebruik de oude naamgeving (`<naam>-epub3.epub`), voor wie het bestaande gedrag wil behouden.
* Help-tekst in `PrintUsage()` en de optielijst in `README.md` bijwerken met het nieuwe standaardpatroon en de fallbacks.
## Voorbeeld
Een EPUB 2 met `dc:creator = "Multatuli"`, `dc:title = "Max Havelaar"`, `dc:date = "1860-01-01"` levert na conversie op:
`Multatuli-Max Havelaar-1860-epub3.epub`
## Validatie
* `dotnet build -c Release` moet schoon zijn.
* Handmatige controle met testbestanden: volledige metadata, ontbrekende `dc:creator`, ontbrekende `dc:date`, titel met ongeldige tekens zoals `:`, en een al bestaande doelnaam.
* De bestaande afsluitcodes en validatie-uitvoer blijven ongewijzigd.
