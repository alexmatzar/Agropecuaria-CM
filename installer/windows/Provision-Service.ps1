#requires -RunAsAdministrator
param([Parameter(Mandatory)][Guid]$TenantId, [Parameter(Mandatory)][Guid]$StoreId,
      [Parameter(Mandatory)][string]$RecoveryPath)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'ServiceSupport.ps1')
if ($TenantId -eq [Guid]::Empty -or $StoreId -eq [Guid]::Empty) { throw 'Identidad vacia.' }
$recovery = [IO.Path]::GetFullPath($RecoveryPath)
if (-not [IO.Path]::IsPathRooted($RecoveryPath) -or $recovery.StartsWith($root,[StringComparison]::OrdinalIgnoreCase) -or (Test-Path $recovery)) { throw 'Use un archivo nuevo fuera de ProgramData para recuperar las claves.' }
if (-not (Test-Path (Split-Path $recovery))) { throw 'La carpeta de recuperacion debe existir y estar protegida.' }
$service = Get-CimInstance Win32_Service -Filter "Name='$name'"
if (-not $service -or $service.StartName -ne $account -or $service.State -ne 'Stopped') { throw 'Instale primero el MSI; el servicio debe estar detenido y usar la cuenta virtual esperada.' }
if (Test-Path (Join-Path $root 'service.json')) { throw 'Instalacion ya aprovisionada. No se reemplazan claves, datos o identidad. Consulte la guia de recuperacion.' }
# Never follow an existing data tree or a reparse point during initial provisioning.
if (Test-Path $root) { throw 'ProgramData ya existe. Conserve y revise su contenido antes de aprovisionar.' }
function Set-PrivateDirectory([string]$Path,[string]$ServiceRights) {
    $acl = New-Object System.Security.AccessControl.DirectorySecurity
    $acl.SetAccessRuleProtection($true,$false)
    $acl.SetOwner((New-Object Security.Principal.SecurityIdentifier('S-1-5-32-544')))
    foreach ($entry in @(@('S-1-5-18','FullControl'),@('S-1-5-32-544','FullControl'),@($account,$ServiceRights))) {
        if (-not $entry[1]) { continue }
        $id = if ($entry[0].StartsWith('S-1-')) { New-Object System.Security.Principal.SecurityIdentifier($entry[0]) } else { New-Object System.Security.Principal.NTAccount($entry[0]) }
        $rule = New-Object System.Security.AccessControl.FileSystemAccessRule($id,$entry[1],'ContainerInherit,ObjectInherit','None','Allow')
        $acl.AddAccessRule($rule)
    }
    if ($PSVersionTable.PSEdition -eq 'Desktop') { (New-Object IO.DirectoryInfo($Path)).Create($acl) }
    else { [IO.FileSystemAclExtensions]::Create([IO.DirectoryInfo]$Path,$acl) }
    $actual=Get-Acl $Path
    if (((Get-Item $Path -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) -or -not $actual.AreAccessRulesProtected -or $actual.GetOwner([Security.Principal.SecurityIdentifier]).Value -ne 'S-1-5-32-544') { throw 'Directorio privado inesperado o redirigido.' }
    Set-Acl -Path $Path -AclObject $acl
}
Set-PrivateDirectory $root 'ReadAndExecute'
Set-PrivateDirectory (Join-Path $root '.data') 'Modify'
Set-PrivateDirectory (Join-Path $root '.data/security') 'ReadAndExecute'
Set-PrivateDirectory $updates ''
Assert-BackendService
$pin = New-BackendCertificate
$settings = @{Installation=@{TenantId=$TenantId;StoreId=$StoreId;DeviceId=[Guid]::NewGuid();Currency='GTQ'};LocalApi=@{Port=5187;CertificateThumbprint=$pin};Sync=@{Enabled=$false;Mode='Cloud'};Identity=@{Mode='Firebase'}}
Write-AtomicText $config ($settings | ConvertTo-Json -Depth 5)
& $cli provision-service --windows-service
if ($LASTEXITCODE -ne 0) { throw 'No se pudo crear una base cifrada nueva.' }
Set-AdminOwner (Join-Path $root '.data/security/keyring.json')
& (Join-Path $bin 'Export-Recovery.ps1') -Destination $recovery
try {
    Enable-BackendService
    Start-Service $name
    Wait-BackendHealth 'LocalReady'
    Test-BackendHandshake $pin
    Register-BackendRenewal
    Write-Output 'Servicio Staging disponible por HTTPS local. Firebase y sincronizacion siguen sin configurar.'
} catch {
    Stop-Service $name -ErrorAction SilentlyContinue
    Set-Service $name -StartupType Manual
    throw
}
