#requires -RunAsAdministrator
param([Parameter(Mandatory)][string]$Destination)
$ErrorActionPreference='Stop'
$root=Join-Path $env:ProgramData 'AgropecuariaCM'
$full=[IO.Path]::GetFullPath($Destination)
if (-not [IO.Path]::IsPathRooted($Destination) -or $full.StartsWith($root,[StringComparison]::OrdinalIgnoreCase)) { throw 'Destino externo a ProgramData requerido.' }
$source=Join-Path $root '.data/security/pending-recovery.key'
# CreateNew never replaces an existing recovery key. Give the new file an admin/SYSTEM-only DACL before writing.
$acl=New-Object Security.AccessControl.FileSecurity
$acl.SetAccessRuleProtection($true,$false)
foreach($sid in @('S-1-5-18','S-1-5-32-544')) { $acl.AddAccessRule((New-Object Security.AccessControl.FileSystemAccessRule((New-Object Security.Principal.SecurityIdentifier($sid)),'FullControl','Allow'))) }
# Supply the DACL atomically, before any bytes or handle become accessible.
if ($PSVersionTable.PSEdition -eq 'Desktop') {
    $stream=New-Object IO.FileStream($full,[IO.FileMode]::CreateNew,[Security.AccessControl.FileSystemRights]::Write,[IO.FileShare]::None,4096,[IO.FileOptions]::None,$acl)
} else {
    $stream=[IO.FileSystemAclExtensions]::Create([IO.FileInfo]$full,[IO.FileMode]::CreateNew,[Security.AccessControl.FileSystemRights]::Write,[IO.FileShare]::None,4096,[IO.FileOptions]::None,$acl)
}
try {
    $bytes=[IO.File]::ReadAllBytes($source)
    try { $stream.Write($bytes,0,$bytes.Length); $stream.Flush($true) } finally { [Array]::Clear($bytes,0,$bytes.Length) }
} finally { $stream.Dispose() }
if ((Get-FileHash $source).Hash -ne (Get-FileHash $full).Hash) { throw 'No se elimina el original: exportacion no verificada.' }
Remove-Item $source
Write-Output 'Clave exportada. Trasladela a custodia externa segura separada de los respaldos y de sus sobres.'
