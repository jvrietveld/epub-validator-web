# EpubValidator Web

Webservice rond de bestaande EpubValidator-engine. Via een webpagina upload je
één of meer epub-bestanden; elk bestand wordt

1. **gevalideerd** tegen de belangrijkste structurele eisen van EPUB 3,
2. zo nodig **geconverteerd** naar EPUB 3, en
3. **hernoemd** naar `[schrijver]-[titel]-[jaartal]-[epub-versie].epub`
   (bijv. `Multatuli-Max Havelaar-1860-epub3.epub`),

waarna je het resultaat direct downloadt. Een bestand dat al conform is, wordt
alleen hernoemd. Resultaten worden na 60 minuten automatisch verwijderd.

## Projectstructuur

```
src/
  EpubValidator.Core/   validatie-, conversie- en naamgevingslogica (ongewijzigd overgenomen)
  EpubValidator.Cli/    het oorspronkelijke commandline-programma (werkt nog steeds)
  EpubValidator.Web/    ASP.NET Core webservice + uploadpagina (wwwroot/index.html)
Dockerfile              multi-stage build -> klein runtime-image (aspnet:8.0, niet-root)
docker-compose.yml      draaien op de server
docs/                   oorspronkelijke README en ontwerpnotitie
```

Er zijn nog steeds geen externe NuGet-pakketten nodig.

## Uitrollen op een Ubuntu-server

### Via de eigen registry (aanbevolen)

Bij elke push naar `main` bouwt GitHub Actions
(`.github/workflows/docker-image.yml`) het image voor `linux/amd64` en pusht het naar
`register.vanrietveld.eu/epub-validator-web` met de tags `latest` en `sha-<commit>`.
Een git-tag `v1.2.3` levert daarnaast de tags `1.2.3` en `1.2` op. Starten kan ook
handmatig via *Actions → Docker image → Run workflow*.

Eenmalig instellen: zet de repository-secrets `REGISTRY_USERNAME` en
`REGISTRY_PASSWORD` (Settings → Secrets and variables → Actions).

Op de server, met alleen `docker-compose.yml` in een map:

```bash
docker login register.vanrietveld.eu
```

```bash
docker compose pull && docker compose up -d
```

### Optie A — bouwen op de server

Kopieer de map naar de server en bouw daar. Zo krijg je automatisch een image
voor de juiste processorarchitectuur (amd64/arm64).

```bash
scp -r epub-validator-web gebruiker@server:~/
```

```bash
ssh gebruiker@server
cd ~/epub-validator-web
docker compose up -d --build
```

De pagina staat dan op `http://<server>:8080`.

### Optie B — op de Mac bouwen en als bestand overzetten

Een Mac met Apple-chip bouwt standaard een arm64-image. Voor een gewone
(x86-64) Ubuntu-server bouw je expliciet voor `linux/amd64`:

```bash
docker build --platform linux/amd64 -t epub-validator-web:latest .
```

```bash
docker save epub-validator-web:latest | gzip > epub-validator-web.tar.gz
```

```bash
scp epub-validator-web.tar.gz docker-compose.yml gebruiker@server:~/epub-validator/
```

Op de server:

```bash
cd ~/epub-validator && gunzip -c epub-validator-web.tar.gz | docker load && docker compose up -d --no-build
```

### Zonder compose

```bash
docker run -d --name epub-validator --restart unless-stopped -p 8080:8080 -v epub-work:/data/work epub-validator-web:latest
```

## Configuratie

Via omgevingsvariabelen (in `docker-compose.yml`):

| Variabele | Standaard | Betekenis |
|---|---|---|
| `EpubService__MaxUploadMegabytes` | `200` | Maximale grootte per upload |
| `EpubService__RetentionMinutes` | `60` | Hoe lang resultaten downloadbaar blijven |
| `EpubService__WorkDirectory` | `/data/work` | Tijdelijke werkmap in de container |

De poort wijzig je in `docker-compose.yml` (`"8080:8080"` → bijv. `"9000:8080"`).

### Achter een reverse proxy

De pagina gebruikt relatieve URL's, dus werkt ook onder een subpad. Zet bij nginx
de uploadlimiet minstens zo hoog als `MaxUploadMegabytes`:

```nginx
location /epub/ {
    proxy_pass http://127.0.0.1:8080/;
    client_max_body_size 200m;
}
```

**Let op:** de service heeft geen inlog. Stel hem niet open naar internet
zonder reverse proxy met authenticatie (bijv. basic auth) of beperk hem tot je
eigen netwerk/VPN.

## API

| Methode | Pad | Omschrijving |
|---|---|---|
| `GET` | `/` | Uploadpagina |
| `POST` | `/api/process` | multipart: `file` (epub), optioneel `mode=validate` voor alleen valideren |
| `GET` | `/api/download/{id}` | Download van het resultaat met de nieuwe bestandsnaam |
| `GET` | `/health` | Health check |

Voorbeeld vanaf de commandline:

```bash
curl -F "file=@boek.epub" http://server:8080/api/process
```

`status` in het antwoord is één van `compliant`, `converted`,
`converted-with-issues`, `not-compliant`, `broken` of `error` (de
tegenhangers van de afsluitcodes van de CLI).

## Lokaal ontwikkelen

Met de .NET 8 SDK:

```bash
dotnet run --project src/EpubValidator.Web
```

De CLI werkt nog als vanouds:

```bash
dotnet run --project src/EpubValidator.Cli -- boek.epub
```
