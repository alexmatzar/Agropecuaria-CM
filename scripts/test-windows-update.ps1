#requires -RunAsAdministrator
# Runs inside test-windows-service.ps1 on a disposable Windows runner only.
$ErrorActionPreference='Stop'
. (Join-Path $PSScriptRoot 'windows-signing.ps1')
. (Join-Path $env:ProgramFiles 'Agropecuaria CM Backend\ServiceSupport.ps1')
$task=Get-ScheduledTask -TaskName $taskName
if ($task.Principal.UserId -notin @('SYSTEM','S-1-5-18','NT AUTHORITY\SYSTEM')) { throw 'Identidad de tarea incorrecta.' }
$oldPin=(Get-Content $config -Raw | ConvertFrom-Json).LocalApi.CertificateThumbprint
$oldPid=(Get-CimInstance Win32_Service -Filter "Name='$name'").ProcessId
& (Join-Path $bin 'Renew-ServiceCertificate.ps1')
if ((Get-Content $config -Raw | ConvertFrom-Json).LocalApi.CertificateThumbprint -ne $oldPin) { throw 'Renovacion prematura.' }
& (Join-Path $bin 'Renew-ServiceCertificate.ps1') -Force
$newPin=(Get-Content $config -Raw | ConvertFrom-Json).LocalApi.CertificateThumbprint
if ($newPin -eq $oldPin -or (Test-Path "Cert:\LocalMachine\Root\$oldPin") -or (Test-Path "Cert:\LocalMachine\My\$oldPin")) { throw 'Quedo el certificado anterior.' }
Test-BackendHandshake $newPin
if ((Get-CimInstance Win32_Service -Filter "Name='$name'").ProcessId -ne $oldPid) { throw 'La renovacion reinicio el servicio.' }
Write-Output 'Rotacion TLS en caliente y retirada de confianza anterior OK'

# Remove the original data path briefly with the service stopped. Startup must never create an empty till.
Stop-Service $name
$db=Join-Path $root '.data/local.secure.db'
Move-Item $db ($db+'.held')
try {
    try { Start-Service $name -ErrorAction Stop } catch { }
    Set-Service $name -StartupType Disabled
    Start-Sleep -Seconds 3
    if ((Test-Path $db) -or (Get-Service $name).Status -eq 'Running') { throw 'Se permitio una base faltante.' }
} finally {
    Stop-Service $name -ErrorAction SilentlyContinue
    Move-Item ($db+'.held') $db
    Set-Service $name -StartupType Manual
}
$env:AGRO_TEST_EMPTY_MSI_DEVICE=(Get-Content $config -Raw | ConvertFrom-Json).Installation.DeviceId
try {
    dotnet test tests/Agropecuaria.Tests --no-build --filter 'FullyQualifiedName~SeedDisposableMsiFixture'
    if ($LASTEXITCODE -ne 0) { throw 'No se pudo sembrar una venta de prueba.' }
} finally { Remove-Item Env:AGRO_TEST_EMPTY_MSI_DEVICE }
Start-Service $name
Wait-BackendHealth 'LocalReady' '0.2.7'
function Check-Data {
    $raw = & $cli check-service --windows-service
    if ($LASTEXITCODE -ne 0) { throw 'Datos no verificables.' }
    $data = $raw | ConvertFrom-Json
    if ($data.Sales -ne 1 -or $data.Pending -ne 3) { throw 'Venta o pendientes alterados.' }
    return $data.Fingerprint
}
$expected=Check-Data
$prior=(Resolve-Path '.artifacts/previous-fixture/*.msi').Path
$unsigned=(Resolve-Path '.artifacts/service/*.msi').Path
$next=Join-Path $env:RUNNER_TEMP 'agro-next.msi'
Copy-Item $unsigned $next
Set-PackageSignature $next $testSigner.Thumbprint
$pin = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($testSigner.RawData))
$register=Join-Path $bin 'Update-Backend.ps1'
function Expect-Rejection([scriptblock]$Operation,[string]$Reason) {
    try { & $Operation }
    catch {
        if ($_.Exception.Message -notmatch $Reason) { throw }
        return
    }
    throw "No rechazo la operacion esperada $Reason."
}
Expect-Rejection { & $register -RegisterPackage $prior -PublisherSha256 ('0'*64) } 'Editor no autorizado'
& $register -RegisterPackage $prior -PublisherSha256 $pin
$update=Join-Path $updates 'Update-Backend.ps1'
Expect-Rejection { & $update -Package $unsigned } 'Firma Authenticode'
Expect-Rejection { & $update -Package $prior } 'version superior'
Wait-BackendHealth 'LocalReady' '0.2.7'

# Simulate an interrupted maintenance start. The new process must not accept sales or sync.
Stop-Service $name
Write-AtomicText $marker 'Maintenance'
Start-Service $name
Wait-BackendHealth 'Maintenance' '0.2.7'
try { Invoke-RestMethod 'https://127.0.0.1:5187/api/sales'; throw 'API disponible en mantenimiento.' }
catch { if ([int]$_.Exception.Response.StatusCode -ne 503) { throw } }
& $update -Recover
if ((Check-Data) -ne $expected) { throw 'Datos distintos tras recuperar el corte.' }

# A validly signed MSI with the wrong service version must fail AFTER the MSI succeeds.
$bad=Join-Path $env:RUNNER_TEMP 'agro-mismatch.msi'
$wxs=Join-Path $env:RUNNER_TEMP 'Mismatch.wxs'
(Get-Content '.artifacts/previous-fixture/Service.wxs' -Raw).Replace('Version="0.2.7"','Version="0.2.9"') | Set-Content -Encoding utf8 $wxs
$env:DOTNET_ROLL_FORWARD='Major'
& '.\.cache\wix4\wix.exe' build $wxs -arch x64 -o $bad
if ($LASTEXITCODE -ne 0) { throw 'No se pudo crear el MSI de fallo.' }
Set-PackageSignature $bad $testSigner.Thumbprint
Expect-Rejection { & $update -Package $bad } 'Version o entorno efectivo'
Wait-BackendHealth 'LocalReady' '0.2.7'
if ((Test-Path $marker) -or (Check-Data) -ne $expected) { throw 'Datos distintos tras rollback.' }
Write-Output 'Rollback MSI tras fallo de salud con venta offline y tres eventos intactos OK'
& $update -Package $next
Wait-BackendHealth 'LocalReady' '0.2.8'
if ((Get-Service $name).StartType -ne 'Automatic' -or (Check-Data) -ne $expected) { throw 'Datos o arranque incorrectos tras upgrade.' }
Confirm-EmbeddedRuntime $bin
Expect-Rejection { & $update -Package $prior } 'version superior'
if ((Check-Data) -ne $expected) { throw 'Se alteraron datos tras rechazar downgrade.' }
Write-Output 'Actualizacion firmada 0.2.7 a 0.2.8 y rechazo de downgrade OK'
