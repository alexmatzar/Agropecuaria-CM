#requires -RunAsAdministrator
$ErrorActionPreference='Stop'
Set-Location (Join-Path $PSScriptRoot '..')
. (Join-Path $PSScriptRoot 'windows-signing.ps1')
. (Join-Path $PSScriptRoot 'windows-runtime.ps1')
$root=Join-Path $env:ProgramData 'AgropecuariaCM'
if ((Test-Path $root) -or (Get-Service Agropecuaria.LocalApi -ErrorAction SilentlyContinue)) { throw 'Prueba solo en runner Windows desechable vacio.' }
$recovery=Join-Path $env:RUNNER_TEMP ('agro-recovery-'+[Guid]::NewGuid()+'.key')
function Msi([string]$Operation) {
    $p=Start-Process msiexec.exe -ArgumentList @($Operation,('"'+$msi+'"'),'/qn','/norestart','/l*v',('"'+(Join-Path $PWD ".artifacts/service/msi-$($Operation.Substring(1)).log")+'"')) -Wait -PassThru
    if($p.ExitCode -notin @(0,3010)) { throw "MSI $Operation fallo: $($p.ExitCode)" }
}
$installed=$false
try {
    $testSigner=New-SelfSignedCertificate -Type CodeSigningCert -Subject 'CN=Agropecuaria isolated integration test' -CertStoreLocation 'Cert:\CurrentUser\My' -KeyExportPolicy NonExportable -NotAfter (Get-Date).AddDays(2)
    $trust=New-Object Security.Cryptography.X509Certificates.X509Store('Root','LocalMachine')
    $public=New-Object Security.Cryptography.X509Certificates.X509Certificate2(,$testSigner.Export([Security.Cryptography.X509Certificates.X509ContentType]::Cert))
    try { $trust.Open('ReadWrite'); $trust.Add($public) } finally { $trust.Close(); $public.Dispose() }
    & (Join-Path $PSScriptRoot 'build-windows-service.ps1') -PreviousFixture -PackageVersion '0.2.7'
    $msi=(Resolve-Path '.artifacts/previous-fixture/*.msi').Path
    Set-PackageSignature $msi $testSigner.Thumbprint
    Msi '/i'
    $installed=$true
    & (Join-Path $env:ProgramFiles 'Agropecuaria CM Backend/Provision-Service.ps1') -TenantId ([Guid]::NewGuid()) -StoreId ([Guid]::NewGuid()) -RecoveryPath $recovery
    $service=Get-CimInstance Win32_Service -Filter "Name='Agropecuaria.LocalApi'"
    if ($service.StartName -ne 'NT SERVICE\Agropecuaria.LocalApi' -or $service.State -ne 'Running') { throw 'Identidad de servicio incorrecta.' }
    $installFolder=Join-Path $env:ProgramFiles 'Agropecuaria CM Backend'
    Confirm-EmbeddedRuntime $installFolder
    $clr=(Get-Process -Id $service.ProcessId).Modules | Where-Object ModuleName -eq 'coreclr.dll'
    if($clr.FileName -ne (Join-Path $installFolder 'coreclr.dll')) { throw 'El servicio no ejecuta su runtime integrado.' }
    $health=Invoke-RestMethod 'https://127.0.0.1:5187/health'
    if($health.IdentityConfigured -or $health.Environment -ne 'Staging') { throw 'No debe configurar Supabase ni habilitar Production.' }
    try { Invoke-RestMethod 'https://127.0.0.1:5187/api/products'; throw 'API sin autorizacion' } catch { if([int]$_.Exception.Response.StatusCode -ne 401) { throw } }
    try { Invoke-RestMethod 'http://127.0.0.1:5187/health' -TimeoutSec 3; throw 'HTTP permitido' } catch { if($_.Exception.Message -eq 'HTTP permitido') { throw } }
    try { Invoke-RestMethod 'https://127.0.0.1:5187/health' -Headers @{Origin='https://example.invalid'}; throw 'Origen web permitido.' } catch { if([int]$_.Exception.Response.StatusCode -ne 403) { throw } }
    $db=Join-Path $root '.data/local.secure.db'
    if(-not (Test-Path $db) -or -not (Test-Path $recovery) -or (Test-Path (Join-Path $root '.data/security/pending-recovery.key'))) { throw 'Aprovisionamiento cifrado/recuperacion incompleto.' }
    $deadline=[DateTime]::UtcNow.AddSeconds(30)
    do {
        $backup=Get-ChildItem -Path (Join-Path $root '.data/backups') -Directory -Filter 'pos-*' -ErrorAction SilentlyContinue | Select-Object -First 1
        if (-not $backup) { Start-Sleep -Milliseconds 250 }
    } while (-not $backup -and [DateTime]::UtcNow -lt $deadline)
    if (-not $backup) { throw 'No se genero el respaldo automatico del servicio.' }
    & (Join-Path $env:ProgramFiles 'Agropecuaria CM Backend/security/Agropecuaria.Security.Cli.exe') verify-backup $backup.FullName $recovery
    if ($LASTEXITCODE -ne 0) { throw 'El respaldo automatico no es recuperable.' }
    $acl=Get-Acl (Join-Path $root '.data')
    $allowed=@('S-1-5-18','S-1-5-32-544',([Security.Principal.NTAccount]'NT SERVICE\Agropecuaria.LocalApi').Translate([Security.Principal.SecurityIdentifier]).Value)
    if(-not $acl.AreAccessRulesProtected) { throw 'Herencia de ACL abierta.' }
    foreach($rule in $acl.Access) { if($rule.IdentityReference.Translate([Security.Principal.SecurityIdentifier]).Value -notin $allowed) { throw 'Principal inesperado en datos privados.' } }
    $keyBefore=(Get-FileHash (Join-Path $root '.data/security/keyring.json')).Hash
    Restart-Service Agropecuaria.LocalApi
    Start-Sleep -Seconds 3
    $null=Invoke-RestMethod 'https://127.0.0.1:5187/health'
    if((Get-FileHash (Join-Path $root '.data/security/keyring.json')).Hash -ne $keyBefore) { throw 'El reinicio cambio la clave.' }
    Stop-Service Agropecuaria.LocalApi
    $envelope=Join-Path $root '.data/security/keyring.json'
    $restored=Join-Path $root '.data/security/restored-keyring.json'
    & (Join-Path $env:ProgramFiles 'Agropecuaria CM Backend/security/Agropecuaria.Security.Cli.exe') recover $envelope $recovery $restored --windows-machine-dpapi
    if($LASTEXITCODE -ne 0) { throw 'CLI de recuperacion fallo.' }
    Move-Item $envelope (Join-Path $root '.data/security/original-keyring.json')
    Move-Item $restored $envelope
    . (Join-Path $env:ProgramFiles 'Agropecuaria CM Backend/ServiceSupport.ps1')
    Set-AdminOwner $envelope
    Confirm-PrivatePath $envelope
    Start-Service Agropecuaria.LocalApi
    Start-Sleep -Seconds 3
    $null=Invoke-RestMethod 'https://127.0.0.1:5187/health'
    & (Join-Path $PSScriptRoot 'test-windows-update.ps1')
    $msi=Join-Path $env:RUNNER_TEMP 'agro-next.msi'
    Write-Output 'MSI + cuenta virtual + HTTPS confiable + 401 + ACL + SQLite + respaldo + recuperacion + reinicio: OK'
} catch {
    # Uninstalling below may fail too and would hide this error.
    Write-Output "Fallo original: $($_.Exception.Message)"
    Get-WinEvent -FilterHashtable @{LogName='Application'; StartTime=(Get-Date).AddMinutes(-10)} -ErrorAction SilentlyContinue |
        Where-Object { $_.ProviderName -in @('.NET Runtime','Agropecuaria.LocalApi','Application Error') } | Select-Object -First 10 TimeCreated,ProviderName,Message | Format-List | Out-Host
    throw
} finally {
    if ($testSigner) {
        Remove-Item -LiteralPath "Cert:\LocalMachine\Root\$($testSigner.Thumbprint)" -ErrorAction SilentlyContinue
        Remove-Item -LiteralPath "Cert:\CurrentUser\My\$($testSigner.Thumbprint)" -DeleteKey -ErrorAction SilentlyContinue
    }
    if($installed) {
    Unregister-ScheduledTask -TaskName 'AgropecuariaCM-RenewLocalTLS' -Confirm:$false -ErrorAction SilentlyContinue
    Msi '/x'
    if((Test-Path (Join-Path $root '.data/local.secure.db')) -and -not (Test-Path (Join-Path $root '.data/security/keyring.json'))) { throw 'Desinstalar elimino las claves/datos.' }
    if(Get-Service Agropecuaria.LocalApi -ErrorAction SilentlyContinue) { throw 'Servicio no eliminado.' }
}

}
