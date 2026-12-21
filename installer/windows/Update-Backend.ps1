#requires -RunAsAdministrator
[CmdletBinding(DefaultParameterSetName='Install')]
param(
    [Parameter(Mandatory,ParameterSetName='Register')][string]$RegisterPackage,
    [Parameter(Mandatory,ParameterSetName='Register')][ValidatePattern('^[a-fA-F0-9]{64}$')][string]$PublisherSha256,
    [Parameter(Mandatory,ParameterSetName='Install')][string]$Package,
    [Parameter(Mandatory,ParameterSetName='Recover')][switch]$Recover
)
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'ServiceSupport.ps1')
$journal = Join-Path $updates 'state.json'
$upgradeCode = '0C169CFB-ECF9-4FC9-9683-719E2FF0B8F6'
if (-not [Environment]::Is64BitProcess) { throw 'Use PowerShell x64 como administrador.' }

function Read-Package([string]$Path,[string]$Pin) {
    $sig = Get-AuthenticodeSignature -LiteralPath $Path
    if ($sig.Status -ne 'Valid' -or -not $sig.SignerCertificate -or $sig.SignatureType -ne 'Authenticode') {
        throw 'Firma Authenticode no valida.'
    }
    $sha = [Security.Cryptography.SHA256]::Create()
    try { $actual = [BitConverter]::ToString($sha.ComputeHash($sig.SignerCertificate.RawData)).Replace('-','') }
    finally { $sha.Dispose() }
    if ($actual -ne $Pin) { throw 'Editor no autorizado.' }
    $installer = New-Object -ComObject WindowsInstaller.Installer
    $db = $installer.OpenDatabase($Path,0)
    $properties = @{}
    foreach ($key in @('ProductName','UpgradeCode','ProductVersion','ProductCode')) {
        $sql = 'SELECT `Value` FROM `Property` WHERE `Property` = ''{0}''' -f $key
        $view = $db.OpenView($sql)
        [void]$view.Execute()
        $row = $view.Fetch()
        $properties[$key] = $row.StringData(1)
        [void]$view.Close()
        [void][Runtime.InteropServices.Marshal]::ReleaseComObject($row)
        [void][Runtime.InteropServices.Marshal]::ReleaseComObject($view)
    }
    [void][Runtime.InteropServices.Marshal]::ReleaseComObject($db)
    [void][Runtime.InteropServices.Marshal]::ReleaseComObject($installer)
    if ($properties.ProductName -ne 'Agropecuaria CM Backend Staging' -or
        [Guid]$properties.UpgradeCode -ne [Guid]$upgradeCode -or
        $properties.ProductVersion -notmatch '^\d+\.\d+\.\d+$' -or
        $properties.ProductCode -notmatch '^\{[A-F0-9-]{36}\}$') { throw 'El paquete no corresponde al backend Staging.' }
    return [pscustomobject]@{ File=[IO.Path]::GetFileName($Path); Version=$properties.ProductVersion; Code=$properties.ProductCode; Hash=(Get-FileHash -Algorithm SHA256 -LiteralPath $Path).Hash }
}

function Cache-Package([string]$Source,[string]$Pin) {
    if ([IO.Path]::GetExtension($Source) -ne '.msi') { throw 'Se requiere un MSI.' }
    $file = [Guid]::NewGuid().ToString('N') + '.msi'
    $path = Join-Path $updates $file
    # Copy only the bytes into a new, protected file before resolving any metadata.
    $stream = [IO.File]::Open((Resolve-Path -LiteralPath $Source).Path,'Open','Read','Read')
    try {
        $target = [IO.File]::Open($path,'CreateNew','Write','None')
        try { $stream.CopyTo($target); $target.Flush($true) } finally { $target.Dispose() }
    } finally { $stream.Dispose() }
    Set-AdminOwner $path
    try { $item = Read-Package $path $Pin }
    catch { [IO.File]::Delete($path); throw }
    if ($null -eq $item -or $item -is [array] -or $item.File -ne $file) { throw 'Metadatos MSI ambiguos.' }
    return $item
}

function Confirm-Package($Info) {
    if ($Info.File -notmatch '^[a-f0-9]{32}\.msi$') { throw 'Paquete de recuperacion invalido.' }
    $path = Join-Path $updates $Info.File
    Confirm-PrivatePath $path -AdminOnly
    $verified = Read-Package $path $state.Pin
    if ($verified.Hash -ne $Info.Hash -or $verified.Code -ne $Info.Code -or $verified.Version -ne $Info.Version) {
        throw 'Cambio el paquete en custodia.'
    }
}

function Test-Installed($Info) {
    $entry = Get-ItemProperty -LiteralPath ("HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\" + $Info.Code) -ErrorAction SilentlyContinue
    return ($null -ne $entry -and $entry.DisplayVersion -eq $Info.Version)
}

function Invoke-BackendMsi([string]$Operation,$Info) {
    Confirm-Package $Info
    $path = Join-Path $updates $Info.File
    $log = Join-Path $updates ('msi-' + [Guid]::NewGuid().ToString('N') + '.log')
    $process = Start-Process "$env:SystemRoot\System32\msiexec.exe" -ArgumentList @($Operation,('"'+$path+'"'),'/qn','/norestart','AGRO_CONTROLLED_UPGRADE=1','/l*v',('"'+$log+'"')) -Wait -PassThru
    if ($process.ExitCode -in @(1641,3010)) { throw 'RebootRequired' }
    if ($process.ExitCode -ne 0) { throw "Fallo MSI $($process.ExitCode)." }
}

function Save-UpdateState($Current,$Next,$Before) {
    $value = @{ Pin=$state.Pin; Current=$Current; Next=$Next; Before=$Before }
    Write-AtomicText $journal ($value | ConvertTo-Json -Depth 6 -Compress)
}

function Read-BackendState {
    $result = & $cli check-service --windows-service
    if ($LASTEXITCODE -ne 0) { throw 'Fallo la verificacion de datos.' }
    $data = $result | ConvertFrom-Json
    if ($data.Fingerprint -notmatch '^[A-F0-9]{64}$') { throw 'Informe de datos incompleto.' }
    return [pscustomobject]@{
        Data=$data.Fingerprint; Sales=$data.Sales; Pending=$data.Pending; Schema=$data.Schema
        Key=(Get-FileHash -LiteralPath (Join-Path $root '.data/security/keyring.json')).Hash
        Config=(Get-FileHash -LiteralPath $config).Hash
    }
}

function Stop-Backend {
    $service = Get-Service $name -ErrorAction SilentlyContinue
    if ($service -and $service.Status -ne 'Stopped') {
        Assert-BackendService
        Stop-Service $name
        $service.WaitForStatus('Stopped',[TimeSpan]::FromSeconds(60))
    }
}

function Test-Candidate($Info,$Before) {
    if (-not (Test-Installed $Info)) { throw 'No se instalo la version esperada.' }
    Enable-BackendService
    Start-Service $name
    Wait-BackendHealth 'Maintenance' $Info.Version
    Test-BackendHandshake ((Get-Content -LiteralPath $config -Raw | ConvertFrom-Json).LocalApi.CertificateThumbprint)
    $after = Read-BackendState
    if ($Before) {
        foreach ($field in @('Data','Key','Config','Sales','Pending','Schema')) {
            if ($after.$field -ne $Before.$field) { throw 'Datos, identidad o pendientes no coinciden. Se mantiene el bloqueo.' }
        }
    }
    Register-BackendRenewal
}

function Restore-Backend {
    $saved = Get-Content -LiteralPath $journal -Raw | ConvertFrom-Json
    $old = $saved.Current
    Confirm-Package $old
    Stop-Backend
    if ($saved.Next -and (Test-Installed $saved.Next)) { Invoke-BackendMsi '/x' $saved.Next }
    if (-not (Test-Installed $old)) { Invoke-BackendMsi '/i' $old }
    Test-Candidate $old $saved.Before
    Save-UpdateState $old $null $null
    [IO.File]::Delete($marker)
    Wait-BackendHealth 'LocalReady' $old.Version
    Write-Output "Servicio recuperado en version $($old.Version)."
}

$lock = Enter-BackendMaintenance
try {
    if ($PSCmdlet.ParameterSetName -eq 'Register') {
        if ((Test-Path $journal) -or (Test-Path $marker)) { throw 'Instalacion ya registrada o en mantenimiento.' }
        Assert-BackendService
        $initial = Cache-Package $RegisterPackage $PublisherSha256
        if (-not (Test-Installed $initial)) { throw 'El paquete inicial no coincide con el producto instalado.' }
        Wait-BackendHealth 'LocalReady' $initial.Version
        foreach ($file in @('Update-Backend.ps1','ServiceSupport.ps1')) {
            [IO.File]::Copy((Join-Path $bin $file),(Join-Path $updates $file),$false)
            Set-AdminOwner (Join-Path $updates $file)
        }
        $state = @{ Pin=$PublisherSha256 }
        Save-UpdateState $initial $null $null
        Write-Output 'Editor fijado y MSI original en custodia.'
        return
    }
    Confirm-PrivatePath $journal -AdminOnly
    $state = Get-Content -LiteralPath $journal -Raw | ConvertFrom-Json
    if ($Recover) {
        if (-not (Test-Path $marker)) { throw 'No hay una actualizacion interrumpida.' }
        Restore-Backend
        return
    }
    if ((Test-Path $marker) -or $state.Next) { throw 'Se requiere recuperar la actualizacion anterior.' }
    Assert-BackendService
    Confirm-Package $state.Current
    if (-not (Test-Installed $state.Current)) { throw 'La instalacion no corresponde a la version registrada.' }
    Wait-BackendHealth 'LocalReady' $state.Current.Version
    $next = Cache-Package $Package $state.Pin
    if ([version]$next.Version -le [version]$state.Current.Version -or $next.Code -eq $state.Current.Code) {
        throw 'Se requiere una version superior y un MSI de actualizacion mayor.'
    }
    Write-AtomicText $marker 'Maintenance'
    try {
        Stop-Backend
        $before = Read-BackendState
        $backup = Join-Path $updates ('before-' + [Guid]::NewGuid().ToString('N'))
        & $cli backup $backup --windows-service
        if ($LASTEXITCODE -ne 0) { throw 'No se pudo respaldar antes de la actualizacion.' }
        Save-UpdateState $state.Current $next $before
        Invoke-BackendMsi '/i' $next
        Test-Candidate $next $before
        Save-UpdateState $next $null $null
    } catch {
        $failure = $_
        if ($failure.Exception.Message -eq 'RebootRequired') { throw 'Reinicie Windows y ejecute -Recover antes de operar.' }
        Restore-Backend
        throw $failure
    }
    # Only the committed version may resume sync and accept sales. Never rewind the live database.
    [IO.File]::Delete($marker)
    Wait-BackendHealth 'LocalReady' $next.Version
    Write-Output "Actualizacion verificada. Version $($next.Version). Pendientes preservados $($before.Pending)."
} finally { $lock.Dispose() }
