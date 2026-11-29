#requires -RunAsAdministrator
param([Parameter(Mandatory)][Guid]$TenantId, [Parameter(Mandatory)][Guid]$StoreId,
      [Parameter(Mandatory)][string]$RecoveryPath)
$ErrorActionPreference = 'Stop'
$root = Join-Path $env:ProgramData 'AgropecuariaCM'
$name = 'Agropecuaria.LocalApi'
$account = "NT SERVICE\$name"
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
& sc.exe sidtype $name unrestricted | Out-Null
if ($LASTEXITCODE -ne 0) { throw 'No se pudo configurar SID del servicio.' }
$cert = New-SelfSignedCertificate -Subject 'CN=Agropecuaria CM Local' -CertStoreLocation 'Cert:\LocalMachine\My' -KeyAlgorithm RSA -KeyLength 3072 -KeyExportPolicy NonExportable -Provider 'Microsoft Software Key Storage Provider' -NotAfter (Get-Date).AddYears(1) -TextExtension @('2.5.29.17={text}DNS=localhost&IPAddress=127.0.0.1','2.5.29.19={critical}{text}ca=0') -Type SSLServerAuthentication
$rsa = [Security.Cryptography.X509Certificates.RSACertificateExtensions]::GetRSAPrivateKey($cert)
try { $keyFile = Join-Path $env:ProgramData "Microsoft\Crypto\Keys\$($rsa.Key.UniqueName)" } finally { $rsa.Dispose() }
$keyAcl = Get-Acl $keyFile
$keyAcl.AddAccessRule((New-Object Security.AccessControl.FileSystemAccessRule($account,'Read','Allow')))
Set-Acl $keyFile $keyAcl
$public = New-Object Security.Cryptography.X509Certificates.X509Certificate2(,$cert.Export([Security.Cryptography.X509Certificates.X509ContentType]::Cert))
$trust = New-Object Security.Cryptography.X509Certificates.X509Store('Root','LocalMachine')
try { $trust.Open('ReadWrite'); $trust.Add($public) } finally { $trust.Close(); $public.Dispose() }
@{Installation=@{TenantId=$TenantId;StoreId=$StoreId;DeviceId=[Guid]::NewGuid();Currency='GTQ'};LocalApi=@{Port=5187;CertificateThumbprint=$cert.Thumbprint};Sync=@{Enabled=$false;Mode='Cloud'};Identity=@{Mode='Firebase'}} | ConvertTo-Json -Depth 5 | Set-Content -Encoding UTF8 (Join-Path $root 'service.json')
try {
    Start-Service $name
    $ready = $false
    for ($attempt=0; $attempt -lt 40; $attempt++) {
        try { $health = Invoke-RestMethod 'https://127.0.0.1:5187/health'; if ($health.Environment -eq 'Staging' -and -not $health.DevelopmentOnly) { $ready=$true; break } } catch { Start-Sleep -Seconds 1 }
    }
    if (-not $ready) { throw 'El servicio no arranco; revise Application/Event Viewer. Se conserva el estado para diagnostico.' }
    & (Join-Path $PSScriptRoot 'Export-Recovery.ps1') -Destination $recovery
    Set-Service $name -StartupType Automatic
    & sc.exe failure $name reset= 86400 actions= restart/5000/restart/30000/restart/60000 | Out-Null
    if ($LASTEXITCODE -ne 0) { throw 'No se pudo configurar recuperacion del proceso.' }
    Write-Output 'Servicio Staging disponible por HTTPS local. Firebase y sincronizacion siguen sin configurar.'
} catch { Stop-Service $name -ErrorAction SilentlyContinue; throw }
