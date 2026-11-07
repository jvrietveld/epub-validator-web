# syntax=docker/dockerfile:1

# ---- build ---------------------------------------------------------------
FROM mcr.microsoft.com/dotnet/sdk:8.0 AS build
WORKDIR /src

COPY NuGet.Config ./
COPY src/EpubValidator.Core/EpubValidator.Core.csproj src/EpubValidator.Core/
COPY src/EpubValidator.Web/EpubValidator.Web.csproj src/EpubValidator.Web/
RUN dotnet restore src/EpubValidator.Web/EpubValidator.Web.csproj

COPY src/EpubValidator.Core/ src/EpubValidator.Core/
COPY src/EpubValidator.Web/ src/EpubValidator.Web/
RUN dotnet publish src/EpubValidator.Web/EpubValidator.Web.csproj \
      -c Release -o /app --no-restore /p:UseAppHost=false

# ---- runtime -------------------------------------------------------------
FROM mcr.microsoft.com/dotnet/aspnet:8.0 AS runtime
WORKDIR /app

ENV ASPNETCORE_HTTP_PORTS=8080 \
    DOTNET_RUNNING_IN_CONTAINER=true \
    EpubService__WorkDirectory=/data/work

# Werkmap voor tijdelijke uploads/resultaten, eigendom van de niet-root gebruiker
# 'app' die standaard in de .NET 8 images aanwezig is.
RUN mkdir -p /data/work && chown -R app:app /data
VOLUME ["/data/work"]

COPY --from=build /app ./

USER app
EXPOSE 8080
ENTRYPOINT ["dotnet", "EpubValidator.Web.dll"]
