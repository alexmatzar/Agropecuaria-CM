function Set-PackageSignature([string]$File,[string]$Thumbprint) {
    if ($File.EndsWith('.ps1')) {
        $cert = Get-Item -LiteralPath "Cert:\CurrentUser\My\$Thumbprint"
        $result = Set-AuthenticodeSignature -LiteralPath $File -Certificate $cert -HashAlgorithm SHA256
        if ($result.Status -ne 'Valid') { throw 'Firma PowerShell no verificada.' }
        return
    }
    $tool = Get-ChildItem (Join-Path ${env:ProgramFiles(x86)} 'Windows Kits\10\bin\*\x64\signtool.exe') |
        Sort-Object FullName -Descending | Select-Object -First 1
    if (-not $tool) { throw 'Falta SignTool del SDK de Windows.' }
    & $tool.FullName sign /fd SHA256 /sha1 $Thumbprint $File
    if ($LASTEXITCODE -ne 0 -or (Get-AuthenticodeSignature -LiteralPath $File).Status -ne 'Valid') {
        throw 'Firma de codigo no verificada.'
    }
}
