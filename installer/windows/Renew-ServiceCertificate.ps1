#requires -RunAsAdministrator
param([switch]$Force)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'ServiceSupport.ps1')

function Remove-BackendCertificate([string]$Thumbprint) {
    if ($Thumbprint -notmatch '^[0-9A-F]{40}$') { throw 'Huella invalida.' }
    $certificate = Get-Item -LiteralPath "Cert:\LocalMachine\My\$Thumbprint"
    if ($certificate.Subject -ne 'CN=Agropecuaria CM Local' -or $certificate.Subject -ne $certificate.Issuer) {
        throw 'El certificado no pertenece a esta instalacion.'
    }
    if (Test-Path -LiteralPath "Cert:\LocalMachine\Root\$Thumbprint") {
        Remove-Item -LiteralPath "Cert:\LocalMachine\Root\$Thumbprint"
    }
    Remove-Item -LiteralPath "Cert:\LocalMachine\My\$Thumbprint" -DeleteKey
}

$lock = Enter-BackendMaintenance
try {
    if (Test-Path -LiteralPath $marker) { throw 'Actualizacion pendiente.' }
    Assert-BackendService
    $previous = [IO.File]::ReadAllText($config)
    $oldPin = ($previous | ConvertFrom-Json).LocalApi.CertificateThumbprint
    if ($oldPin -notmatch '^[0-9A-F]{40}$' -or [regex]::Matches($previous,$oldPin).Count -ne 1) { throw 'Huella local ambigua.' }
    $old = Get-Item -LiteralPath "Cert:\LocalMachine\My\$oldPin"
    if (-not $Force -and $old.NotAfter -gt (Get-Date).AddDays(30)) { return }
    $stopped = (Get-Service $name).Status -eq 'Stopped'
    if ($stopped -and ((Get-Service $name).StartType -ne 'Automatic' -or $old.NotAfter -gt (Get-Date))) {
        throw 'Servicio detenido. Comprobar el motivo antes de renovar.'
    }
    $newPin = New-BackendCertificate
    try {
        Write-AtomicText $config ($previous.Replace($oldPin,$newPin))
        if ($stopped) { Start-Service $name }
        Wait-BackendHealth 'LocalReady'
        Test-BackendHandshake $newPin
    } catch {
        $failure = $_
        Write-AtomicText $config $previous
        if (-not $stopped) { Test-BackendHandshake $oldPin }
        Remove-BackendCertificate $newPin
        throw $failure
    }
    Remove-BackendCertificate $oldPin
    Write-Output 'Certificado HTTPS renovado y verificado.'
} finally { $lock.Dispose() }
