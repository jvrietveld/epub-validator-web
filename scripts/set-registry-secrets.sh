#!/usr/bin/env bash
# Zet de GitHub-secrets voor de registry, maar alleen nadat is getest dat de
# combinatie werkt. Het wachtwoord komt van het klembord (macOS), zodat het
# niet in de terminalgeschiedenis belandt en er geen verborgen prompt nodig is.
#
# Gebruik: kopieer het wachtwoord (⌘C) en voer uit:
#   ./scripts/set-registry-secrets.sh <gebruikersnaam>
set -euo pipefail

REGISTRY="register.vanrietveld.eu"
REPO="jvrietveld/epub-validator-web"

USERNAME="${1:-}"
if [ -z "$USERNAME" ]; then
  echo "Gebruik: $0 <gebruikersnaam>   (wachtwoord op het klembord)" >&2
  exit 1
fi

PASSWORD="$(pbpaste | tr -d '\r\n')"
if [ -z "$PASSWORD" ]; then
  echo "Het klembord is leeg: kopieer eerst het wachtwoord." >&2
  exit 1
fi

code=$(curl -s -o /dev/null -w '%{http_code}' -u "$USERNAME:$PASSWORD" "https://$REGISTRY/v2/")
echo "Test tegen https://$REGISTRY/v2/: HTTP $code"
if [ "$code" != "200" ]; then
  echo "Deze combinatie werkt niet; secrets zijn NIET gewijzigd." >&2
  exit 1
fi

printf '%s' "$USERNAME" | gh secret set REGISTRY_USERNAME -R "$REPO"
printf '%s' "$PASSWORD" | gh secret set REGISTRY_PASSWORD -R "$REPO"
echo "Secrets gezet. Klaar."
