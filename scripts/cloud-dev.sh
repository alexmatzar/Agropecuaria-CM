#!/usr/bin/env bash
# Procesos .NET contra el Supabase local de desarrollo (scripts/supabase-local.sh). Solo datos ficticios.
set -euo pipefail
cd "$(dirname "$0")/.."
export NUGET_HTTP_CACHE_PATH="$PWD/.cache/nuget-http"
export ASPNETCORE_ENVIRONMENT=Development
# El equipo de caja recibe solo direcciones y la clave publicable.
terminal() {
  local file="$PWD/.data/supabase/dev/terminal.env"
  [[ -f "$file" ]] || { printf '%s\n' 'Primero: bash scripts/supabase-local.sh start' >&2; exit 1; }
  set -a; . "$file"; set +a
}
interactive() { [[ -t 0 ]] || { printf '%s\n' 'Se requiere terminal interactiva para la cuenta de prueba.' >&2; exit 1; }; }
case "${1:-help}" in
  bootstrap-owner)
    interactive
    [[ -f .data/development.json ]] || bash scripts/dev.sh init
    installation() { node -p "JSON.parse(require('fs').readFileSync('.data/development.json','utf8')).Installation.$1"; }
    export Bootstrap__TenantId="$(installation TenantId)" Bootstrap__StoreId="$(installation StoreId)"
    read -r -p 'Correo del propietario de PRUEBA: ' Bootstrap__Email
    read -r -s -p 'Contraseña de PRUEBA (mínimo 15 caracteres): ' AGROPECUARIA_CLOUD_OWNER_PASSWORD; printf '\n'
    export Bootstrap__Email AGROPECUARIA_CLOUD_OWNER_PASSWORD
    trap 'unset AGROPECUARIA_CLOUD_OWNER_PASSWORD' EXIT
    bash scripts/supabase-local.sh bootstrap-owner
    ;;
  authority) bash scripts/supabase-local.sh exec dotnet run --project src/Agropecuaria.Cloud.Api ;;
  api) terminal; bash scripts/dev.sh api ;;
  api-cloud) terminal; export Sync__Enabled=true Sync__Mode=Cloud; bash scripts/dev.sh api ;;
  enroll)
    interactive; terminal
    [[ -f .data/development.json ]] || bash scripts/dev.sh init
    read -r -p 'Correo de la cuenta de PRUEBA: ' AGROPECUARIA_ENROLL_EMAIL
    read -r -s -p 'Contraseña: ' AGROPECUARIA_ENROLL_PASSWORD; printf '\n'
    export AGROPECUARIA_ENROLL_EMAIL AGROPECUARIA_ENROLL_PASSWORD
    trap 'unset AGROPECUARIA_ENROLL_PASSWORD' EXIT
    bash scripts/security.sh enroll
    ;;
  *) printf '%s\n' 'Uso: bash scripts/cloud-dev.sh bootstrap-owner|authority|api|api-cloud|enroll' ;;
esac
