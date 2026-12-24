# Forced: with a previous obj folder, NuGet skips the lock file check without saying so.
$LockedRestore = '-p:RestoreLockedMode=true', '-p:RestoreForce=true'
# Names one build. The same version can be built many times with different bytes.
function Get-BuildId {
    $commit = git rev-parse --short=12 HEAD
    if ($LASTEXITCODE -ne 0) { throw 'Se requiere el repositorio Git para identificar la compilacion.' }
    if ($env:GITHUB_RUN_ID) { return "ci$env:GITHUB_RUN_NUMBER.$env:GITHUB_RUN_ATTEMPT-$commit" }
    $changed = if (git status --porcelain) { '-modificado' }
    "local$([DateTime]::UtcNow.ToString('yyyyMMddHHmmss'))-$commit$changed"
}
# Self-contained packages carry their own runtime: updating the machine never patches them.
function Confirm-EmbeddedRuntime([string]$Folder) {
    $expected = dotnet msbuild (Join-Path $PSScriptRoot '../src/Agropecuaria.LocalApi') -getProperty:BundledNETCoreAppPackageVersion
    if ($LASTEXITCODE -ne 0 -or -not $expected) { throw 'No se pudo leer el runtime del SDK.' }
    $configs = @(Get-ChildItem $Folder -Recurse -File -Filter 'Agropecuaria.*.runtimeconfig.json')
    if (-not $configs) { throw "No hay aplicaciones publicadas en $Folder." }
    foreach ($config in $configs) {
        $included = (Get-Content $config.FullName -Raw | ConvertFrom-Json).runtimeOptions.includedFrameworks
        $json = (Get-Item (Join-Path $config.DirectoryName 'System.Text.Json.dll')).VersionInfo.ProductVersion
        if (-not $included -or ($included.version -ne $expected) -or $json.Split('+')[0] -ne $expected) {
            throw "Runtime integrado distinto de ${expected}: $($config.Name)"
        }
        Write-Output "Runtime integrado $expected OK: $($config.BaseName) ($($included.name -join ', '))"
    }
}
