#!/usr/bin/env bash
# Supabase local en Docker, enlazado solo a 127.0.0.1. "dev" conserva datos; "test" es desechable.
set -euo pipefail
cd "$(dirname "$0")/.."
umask 077
kind=dev
if [[ "${1:-}" == --test ]]; then kind=test; shift; fi
command="${1:-help}"
[[ $# -gt 0 ]] && shift
export WORKSPACE="$PWD"
export STATE="$PWD/.data/supabase/$kind"
project="agropecuaria-cm-$kind"
[[ "$kind" == dev ]] && base="${AGRO_SUPABASE_PORT_BASE:-56420}" || base="${AGRO_SUPABASE_TEST_PORT_BASE:-56430}"

fail() { printf '%s\n' "$1" >&2; exit 1; }
compose() { docker compose --project-name "$project" --env-file "$STATE/stack.env" --file tools/supabase/compose.yaml "$@"; }
initialized() { [[ -f "$STATE/stack.env" ]] || fail "Entorno $kind sin inicializar. Ejecuta: bash scripts/supabase-local.sh${kind/dev/} init"; }
load() { initialized; set -a; . "$STATE/stack.env"; set +a; }
# Nunca operar sobre contenedores o volúmenes homónimos de otra copia del repositorio.
owned() {
  local id
  for id in $(docker ps -aq --filter "label=com.docker.compose.project=$project"); do
    [[ "$(docker inspect --format '{{index .Config.Labels "com.agropecuaria.workspace"}}' "$id")" == "$PWD" ]] || fail "Los contenedores $project pertenecen a otra carpeta."
  done
  for id in $(docker volume ls -q --filter "label=com.docker.compose.project=$project"); do
    [[ "$(docker volume inspect --format '{{index .Labels "com.agropecuaria.workspace"}}' "$id")" == "$PWD" ]] || fail "El volumen $id pertenece a otra carpeta."
  done
}
psql_admin() { compose exec -T db psql --no-psqlrc --quiet --username postgres --dbname postgres "$@"; }
# Variables para los procesos .NET. pos_owner solo se entrega a la migración.
runtime_env() {
  export Supabase__Url="http://127.0.0.1:$API_PORT/"
  export Supabase__PublishableKey="$PUBLISHABLE_KEY"
  export Supabase__SecretKey="$SECRET_KEY"
  export ConnectionStrings__Cloud="Host=127.0.0.1;Port=$DB_PORT;Database=postgres;Username=pos_app;Password=$POS_APP_PASSWORD;Search Path=pos;SSL Mode=Disable"
}
migrate() {
  load
  ConnectionStrings__CloudMigrations="Host=127.0.0.1;Port=$DB_PORT;Database=postgres;Username=pos_owner;Password=$POS_OWNER_PASSWORD;Search Path=pos;SSL Mode=Disable" \
    ASPNETCORE_ENVIRONMENT=Development dotnet run --project src/Agropecuaria.Cloud.Api -- --migrate
}

case "$command" in
  init)
    mkdir -p "$STATE"
    node tools/supabase/init.mjs "$STATE" "$kind" "$base"
    printf '%s\n' "Entorno $kind preparado en .data/supabase/$kind (secretos aleatorios, no versionar)."
    ;;
  start)
    docker info > /dev/null 2>&1 || fail 'Docker no responde. Abre Docker Desktop y repite.'
    [[ -f "$STATE/stack.env" ]] || [[ -z "$(docker volume ls -q --filter "label=com.docker.compose.project=$project")" ]] \
      || fail "Hay volúmenes de $project sin sus secretos. No se generan credenciales nuevas ni se reemplazan datos."
    node tools/supabase/init.mjs "$STATE" "$kind" "$base"
    owned; load
    compose up --detach --wait --wait-timeout 180 --quiet-pull
    { printf "\\\\set owner_password '%s'\n\\\\set app_password '%s'\n" "$POS_OWNER_PASSWORD" "$POS_APP_PASSWORD"; cat tools/supabase/pos-roles.sql
      # Solo las pruebas crean esquemas temporales propios.
      [[ "$kind" == test ]] && printf 'GRANT CREATE ON DATABASE postgres TO pos_owner;\n'; true; } | psql_admin --file -
    bucket='{"id":"product-images","name":"product-images","public":false,"file_size_limit":163840,"allowed_mime_types":["image/webp"]}'
    printf 'apikey: %s\n' "$SECRET_KEY" | curl --silent --show-error --max-time 10 --header @- --header 'Content-Type: application/json' \
      --data "$bucket" "http://127.0.0.1:$API_PORT/storage/v1/bucket" | grep -Eq '"name":"product-images"|"(Duplicate|ResourceAlreadyExists|BucketAlreadyExists)"' \
      || fail 'Storage no confirmó el bucket privado product-images.'
    if docker ps --filter "label=com.docker.compose.project=$project" --format '{{.Ports}}' | grep -Eq '(0\.0\.0\.0|\[::\]):'; then
      compose stop > /dev/null 2>&1; fail 'Docker publicó un puerto fuera de 127.0.0.1. El entorno se detuvo.'
    fi
    printf '%s\n' "Supabase $kind listo solo en 127.0.0.1: API $API_PORT, PostgreSQL $DB_PORT, correo http://127.0.0.1:$MAIL_PORT"
    ;;
  stop) initialized; owned; compose stop ;;
  status) initialized; owned; compose ps --all --format 'table {{.Service}}\t{{.Status}}\t{{.Ports}}' ;;
  logs) initialized; owned; compose logs --tail 100 "$@" ;;
  psql) initialized; owned; compose exec db psql --username postgres --dbname postgres "$@" ;;
  migrate) migrate ;;
  reset-test)
    [[ "$kind" == test ]] || fail 'reset-test solo existe para el entorno desechable: bash scripts/supabase-local.sh --test reset-test'
    initialized; owned; compose down --volumes
    printf '%s\n' 'Entorno de pruebas eliminado. El de desarrollo no se tocó.'
    ;;
  exec)
    # Ejecuta un proceso con la configuración de ejecución (sin pos_owner), sin escribir secretos en disco.
    load; runtime_env; exec "$@"
    ;;
  *) printf '%s\n' 'Uso: bash scripts/supabase-local.sh [--test] init|start|stop|status|logs|psql|migrate|exec <comando>|reset-test (solo --test)' ;;
esac
