# EpubValidator Web

Web service around the existing EpubValidator engine. Through a web page you upload
one or more epub files; each file is

1. **validated** against the main structural requirements of EPUB 3,
2. **converted** to EPUB 3 if needed, and
3. **renamed** to `[author]-[title]-[year]-[epub-version].epub`
   (e.g. `Multatuli-Max Havelaar-1860-epub3.epub`),

after which you download the result directly as a zip containing

- the book (`…-epub3.epub`),
- the cover image from the book (`…-epub3.jpg`/`.png`, if the book has one), and
- a processing log (`…-epub3-log.txt`: metadata, findings and conversion steps).

In addition, the service checks for and repairs problems that cause Amazon (Send to
Kindle) and EPUBCheck to reject a book:

| Code | Check | Automatic repair |
|---|---|---|
| `CSS_REFERENCE_MISSING` | `url()` in CSS points to a file that does not exist | reference to the file's real location (same name elsewhere in the book), or removal from an `@font-face` list with alternatives |
| `MANIFEST_FILE_MISPLACED` | manifest item points to the wrong folder | `href` to the file's real location |
| `FONT_MEDIA_TYPE` | media type does not match the font extension (e.g. `.woff2` as `application/font-woff`) | `font/ttf`, `font/otf`, `font/woff` or `font/woff2` |
| `INVALID_MARC_ROLE` | role is not a MARC relator code (e.g. a publisher name) | `aut` for an author, otherwise removed |
| `LEFTOVER_FILE` | `META-INF/calibre_bookmarks.txt`, `.DS_Store`, `__MACOSX/`, `Thumbs.db` | removed |
| `FILE_NOT_IN_MANIFEST` | file is in the archive but not in the manifest | reported only |

A file that is already compliant and has nothing to repair is only renamed. If you
upload the same book again, the new zip replaces the previous one, so no duplicates
are created. Results are deleted automatically after 60 minutes.

The cover is located via `properties="cover-image"` (EPUB 3), `<meta name="cover">`
(EPUB 2), the cover page from the `<guide>`, and finally an image with "cover" in
its name.

## Languages

The interface and the texts the engine returns are available in five languages:
**Dutch** (the fallback), **English**, **German**, **French** and **Spanish**.

- **Web UI:** a language selector at the top of the page. On first visit the language
  is chosen from the browser's preferred language, falling back to Dutch; your choice
  is remembered in the browser (`localStorage`).
- **Engine output:** findings, conversion steps, summaries, error messages and the log
  file follow the selected language. The language is passed per request via the `lang`
  query parameter (see [API](#api)); unknown values fall back to Dutch.

Text that ends up inside the generated EPUB itself (such as a newly created table of
contents) is intentionally **not** localized — that follows the language of the book,
not of the interface.

## Project structure

```
src/
  EpubValidator.Core/   validation, conversion and naming logic (taken over unchanged)
  EpubValidator.Cli/    the original command-line program (still works)
  EpubValidator.Web/    ASP.NET Core web service + upload page (wwwroot/index.html)
Dockerfile              multi-stage build -> small runtime image (aspnet:8.0, non-root)
docker-compose.yml      run on the server
docs/                   original README and design note
```

There are still no external NuGet packages required.

## Deploying on an Ubuntu server

### Via the own registry (recommended)

On every push to `main`, GitHub Actions
(`.github/workflows/docker-image.yml`) builds the image for `linux/amd64` and `linux/arm64`
(e.g. Synology models with an ARM processor) and pushes it to
`register.vanrietveld.eu/epub-validator-web` with the tags `latest` and `sha-<commit>`.
A git tag `v1.2.3` additionally produces the tags `1.2.3` and `1.2`. The version
number is also set in `src/EpubValidator.Web/EpubValidator.Web.csproj`
(`<Version>`) and shown at the bottom of the web page. You can also start the build
manually via *Actions → Docker image → Run workflow*.

One-time setup: set the repository secrets `REGISTRY_USERNAME` and
`REGISTRY_PASSWORD` (Settings → Secrets and variables → Actions).

On the server, with only `docker-compose.yml` in a folder:

```bash
docker login register.vanrietveld.eu
```

```bash
docker compose pull && docker compose up -d
```

### Option A — build on the server

Copy the folder to the server and build there. That way you automatically get an
image for the right processor architecture (amd64/arm64).

```bash
scp -r epub-validator-web user@server:~/
```

```bash
ssh user@server
cd ~/epub-validator-web
docker compose up -d --build
```

The page is then available at `http://<server>:8080`.

### Option B — build on the Mac and transfer as a file

A Mac with an Apple chip builds an arm64 image by default. For a regular
(x86-64) Ubuntu server, build explicitly for `linux/amd64`:

```bash
docker build --platform linux/amd64 -t epub-validator-web:latest .
```

```bash
docker save epub-validator-web:latest | gzip > epub-validator-web.tar.gz
```

```bash
scp epub-validator-web.tar.gz docker-compose.yml user@server:~/epub-validator/
```

On the server:

```bash
cd ~/epub-validator && gunzip -c epub-validator-web.tar.gz | docker load && docker compose up -d --no-build
```

### Without compose

```bash
docker run -d --name epub-validator --restart unless-stopped -p 8080:8080 -v epub-work:/data/work epub-validator-web:latest
```

## Configuration

Via environment variables (in `docker-compose.yml`):

| Variable | Default | Meaning |
|---|---|---|
| `EpubService__MaxUploadMegabytes` | `200` | Maximum size per upload |
| `EpubService__RetentionMinutes` | `60` | How long results remain downloadable |
| `EpubService__WorkDirectory` | `/data/work` | Temporary working directory in the container |

You change the port in `docker-compose.yml` (`"8080:8080"` → e.g. `"9000:8080"`).

### Behind a reverse proxy

The page uses relative URLs, so it also works under a sub-path. With nginx, set the
upload limit at least as high as `MaxUploadMegabytes`:

```nginx
location /epub/ {
    proxy_pass http://127.0.0.1:8080/;
    client_max_body_size 200m;
}
```

**Note:** the service has no login. Do not expose it to the internet without a
reverse proxy with authentication (e.g. basic auth), or restrict it to your own
network/VPN.

## API

| Method | Path | Description |
|---|---|---|
| `GET` | `/` | Upload page |
| `POST` | `/api/process` | multipart: `file` (epub), optional `mode=validate` to validate only; optional `lang` query parameter (`nl`, `en`, `de`, `fr`, `es`) for the language of the output |
| `GET` | `/api/download/{id}` | Zip with book, cover and log, using the new file name |
| `GET` | `/api/cover/{id}` | Preview of the cover image |
| `GET` | `/health` | Health check |

Example from the command line:

```bash
curl -F "file=@book.epub" "http://server:8080/api/process?lang=en"
```

`status` in the response is one of `compliant`, `converted`,
`converted-with-issues`, `not-compliant`, `broken` or `error` (the
counterparts of the CLI's exit codes).

## Local development

With the .NET 8 SDK:

```bash
dotnet run --project src/EpubValidator.Web
```

The CLI still works as before:

```bash
dotnet run --project src/EpubValidator.Cli -- book.epub
```
