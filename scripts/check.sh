#!/usr/bin/env bash
set -euo pipefail
cd "$(dirname "$0")/.."
# SDK corregido propio del proyecto, si existe (docs/security.md).
[[ ! -x .cache/dotnet/dotnet ]] || export PATH="$PWD/.cache/dotnet:$PATH"
export NUGET_HTTP_CACHE_PATH="$PWD/.cache/nuget-http"
dotnet restore Agropecuaria.slnx --locked-mode
dotnet build Agropecuaria.slnx --no-restore
dotnet test Agropecuaria.slnx --no-build --filter 'Category!=Supabase'
dotnet restore Agropecuaria.Windows.slnx --locked-mode
dotnet build Agropecuaria.Windows.slnx --no-restore
