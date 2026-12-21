# Shared by the elevated installer, renewal task and offline updater.
$root = Join-Path ([Environment]::GetFolderPath('CommonApplicationData')) 'AgropecuariaCM'
$bin = Join-Path ([Environment]::GetFolderPath('ProgramFiles')) 'Agropecuaria CM Backend'
$name = 'Agropecuaria.LocalApi'
$account = "NT SERVICE\$name"
$config = Join-Path $root 'service.json'
$updates = Join-Path $root 'updates'
$marker = Join-Path $root 'maintenance.flag'
$cli = Join-Path $bin 'security\Agropecuaria.Security.Cli.exe'
$taskName = 'AgropecuariaCM-RenewLocalTLS'
$admins = New-Object System.Security.Principal.SecurityIdentifier('S-1-5-32-544')

function Confirm-PrivatePath([string]$Path, [switch]$AdminOnly) {
    if ((Get-Item -LiteralPath $Path -Force).Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'Ruta redirigida.' }
    $acl = Get-Acl -LiteralPath $Path
    if ($acl.GetOwner([Security.Principal.SecurityIdentifier]).Value -notin @('S-1-5-18','S-1-5-32-544')) { throw 'Propietario inesperado.' }
    $sid = if (-not $AdminOnly) { ([Security.Principal.NTAccount]$account).Translate([Security.Principal.SecurityIdentifier]).Value }
    foreach ($entry in $acl.Access) {
        if ($entry.AccessControlType -ne 'Allow') { continue }
        $principal = $entry.IdentityReference.Translate([Security.Principal.SecurityIdentifier]).Value
        if ($principal -in @('S-1-5-18','S-1-5-32-544')) { continue }
        if ($principal -ne $sid -or ($entry.FileSystemRights -band (-bnot [int][Security.AccessControl.FileSystemRights]'ReadAndExecute,Synchronize'))) {
            throw 'Permisos excesivos en configuracion o mantenimiento.'
        }
    }
}

function Set-AdminOwner([string]$Path) {
    $acl = Get-Acl -LiteralPath $Path
    $acl.SetOwner($admins)
    Set-Acl -LiteralPath $Path -AclObject $acl
}

function Write-AtomicText([string]$Path,[string]$Text) {
    $temp = $Path + '.' + [Guid]::NewGuid().ToString('N')
    $stream = [IO.File]::Open($temp,'CreateNew','Write','None')
    try {
        $bytes = [Text.Encoding]::UTF8.GetBytes($Text)
        $stream.Write($bytes,0,$bytes.Length)
        $stream.Flush($true)
    } finally { $stream.Dispose() }
    Set-AdminOwner $temp
    if ([IO.File]::Exists($Path)) { $old = $temp + '.previous'; [IO.File]::Replace($temp,$Path,$old); [IO.File]::Delete($old) }
    else { [IO.File]::Move($temp,$Path) }
}

function Enter-BackendMaintenance {
    Confirm-PrivatePath $root
    Confirm-PrivatePath $config
    Confirm-PrivatePath $updates -AdminOnly
    return [IO.File]::Open((Join-Path $updates 'maintenance.lock'),'OpenOrCreate','ReadWrite','None')
}

function Assert-BackendService {
    $service = Get-CimInstance Win32_Service -Filter "Name='$name'"
    $expected = '"' + (Join-Path $bin 'Agropecuaria.LocalApi.exe') + '" --windows-service'
    if (-not $service -or $service.StartName -ne $account -or $service.PathName.Trim() -ne $expected) {
        throw 'Identidad o ejecutable de servicio inesperado.'
    }
}

function Enable-BackendService {
    Assert-BackendService
    & "$env:SystemRoot\System32\sc.exe" sidtype $name unrestricted | Out-Null
    if ($LASTEXITCODE -ne 0) { throw 'Fallo al configurar el SID.' }
    & "$env:SystemRoot\System32\sc.exe" failure $name reset= 86400 actions= restart/5000/restart/30000/restart/60000 | Out-Null
    if ($LASTEXITCODE -ne 0) { throw 'No se pudo configurar recuperacion del proceso.' }
    Set-Service $name -StartupType Automatic
}

function Wait-BackendHealth([string]$Status,[string]$Version='') {
    for ($attempt=0; $attempt -lt 40; $attempt++) {
        try {
            $health = Invoke-RestMethod -Uri 'https://127.0.0.1:5187/health' -DisableKeepAlive -TimeoutSec 3 -MaximumRedirection 0
        } catch { Start-Sleep -Milliseconds 500; continue }
        if ($health.Environment -ne 'Staging' -or $health.DevelopmentOnly -or ($Version -and $health.Version -ne $Version)) {
            throw 'Version o entorno efectivo del servicio incorrecto.'
        }
        if ($health.Status -eq $Status) { return }
        Start-Sleep -Milliseconds 500
    }
    throw 'No se pudo comprobar la salud del servicio.'
}

function New-BackendCertificate {
    $cert = New-SelfSignedCertificate -Subject 'CN=Agropecuaria CM Local' -CertStoreLocation 'Cert:\LocalMachine\My' -KeyAlgorithm RSA -KeyLength 3072 -KeyExportPolicy NonExportable -Provider 'Microsoft Software Key Storage Provider' -NotAfter (Get-Date).AddYears(1) -TextExtension @('2.5.29.17={text}DNS=localhost&IPAddress=127.0.0.1','2.5.29.19={critical}{text}ca=0') -Type SSLServerAuthentication
    $rsa = [Security.Cryptography.X509Certificates.RSACertificateExtensions]::GetRSAPrivateKey($cert)
    try { $keyFile = Join-Path $env:ProgramData "Microsoft\Crypto\Keys\$($rsa.Key.UniqueName)" } finally { $rsa.Dispose() }
    $keyAcl = New-Object Security.AccessControl.FileSecurity
    $keyAcl.SetAccessRuleProtection($true,$false)
    $keyAcl.SetOwner($admins)
    foreach ($id in @('S-1-5-18','S-1-5-32-544')) {
        $keyAcl.AddAccessRule((New-Object Security.AccessControl.FileSystemAccessRule((New-Object Security.Principal.SecurityIdentifier($id)),'FullControl','Allow')))
    }
    $keyAcl.AddAccessRule((New-Object Security.AccessControl.FileSystemAccessRule($account,'Read','Allow')))
    Set-Acl -LiteralPath $keyFile -AclObject $keyAcl
    Confirm-PrivatePath $keyFile
    $public = New-Object Security.Cryptography.X509Certificates.X509Certificate2(,$cert.Export([Security.Cryptography.X509Certificates.X509ContentType]::Cert))
    $trust = New-Object Security.Cryptography.X509Certificates.X509Store('Root','LocalMachine')
    try { $trust.Open('ReadWrite'); $trust.Add($public) } finally { $trust.Close(); $public.Dispose() }
    return $cert.Thumbprint
}

function Test-BackendHandshake([string]$Pin) {
    $tcp = New-Object Net.Sockets.TcpClient
    try {
        $tcp.Connect('127.0.0.1',5187)
        $tls = New-Object Net.Security.SslStream($tcp.GetStream(),$false)
        try {
            $tls.ReadTimeout = 5000
            $tls.WriteTimeout = 5000
            $tls.AuthenticateAsClient('127.0.0.1')
            if ($tls.RemoteCertificate.GetCertHashString() -ne $Pin) { throw 'Huella HTTPS inesperada.' }
        } finally { $tls.Dispose() }
    } finally { $tcp.Dispose() }
}

function Register-BackendRenewal {
    $path = Join-Path $bin 'Renew-ServiceCertificate.ps1'
    $action = New-ScheduledTaskAction -Execute "$env:SystemRoot\System32\WindowsPowerShell\v1.0\powershell.exe" -Argument ('-NoProfile -NonInteractive -ExecutionPolicy RemoteSigned -File "'+$path+'"')
    $trigger = New-ScheduledTaskTrigger -Daily -At '03:17'
    $settings = New-ScheduledTaskSettingsSet -StartWhenAvailable -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -ExecutionTimeLimit (New-TimeSpan -Minutes 5)
    Register-ScheduledTask -TaskName $taskName -Action $action -Trigger $trigger -Settings $settings -User 'SYSTEM' -RunLevel Highest -Force | Out-Null
}
