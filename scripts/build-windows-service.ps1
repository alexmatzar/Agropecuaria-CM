param(
    [ValidatePattern('^\d+\.\d+\.\d+$')][string]$PackageVersion='0.2.8',
    [ValidatePattern('^[A-Fa-f0-9]{40}$')][string]$SigningThumbprint,
    [switch]$PreviousFixture
)
$ErrorActionPreference='Stop'
Set-Location (Join-Path $PSScriptRoot '..')
$sdkVersion = dotnet --version
if ($LASTEXITCODE -ne 0 -or [version]$sdkVersion -lt [version]'10.0.405') {
    throw 'Se requiere el SDK 10.0.405 o posterior para incluir ASP.NET Core 10.0.16 o posterior.'
}
$out=Join-Path $PWD '.artifacts/service'
if ($PreviousFixture) { $out=Join-Path $PWD '.artifacts/previous-fixture' }
if (Test-Path $out) { throw 'Use una carpeta de build limpia.' }
New-Item -ItemType Directory -Path "$out/payload" -Force | Out-Null
$env:NUGET_HTTP_CACHE_PATH=Join-Path $PWD '.cache/nuget-http'
dotnet publish src/Agropecuaria.LocalApi -c Release -r win-x64 --self-contained true -p:PublishTrimmed=false "-p:VersionPrefix=$PackageVersion" "-p:AssemblyVersion=$PackageVersion.0" -o "$out/payload"
if ($LASTEXITCODE -ne 0) { throw 'Publish fallo.' }
dotnet publish tools/Agropecuaria.Security.Cli -c Release -r win-x64 --self-contained true -p:PublishTrimmed=false "-p:VersionPrefix=$PackageVersion" "-p:AssemblyVersion=$PackageVersion.0" -o "$out/payload/security"
if ($LASTEXITCODE -ne 0) { throw 'Publish Security.Cli fallo.' }
Copy-Item installer/windows/*.ps1 "$out/payload"
if ($SigningThumbprint) {
    . (Join-Path $PSScriptRoot 'windows-signing.ps1')
    foreach ($file in Get-ChildItem "$out/payload" -Recurse -File -Include 'Agropecuaria.*.exe','Agropecuaria.*.dll','*.ps1') {
        Set-PackageSignature $file.FullName $SigningThumbprint
    }
}
$tools=Join-Path $PWD '.cache/wix4'
if (-not (Test-Path "$tools/wix.exe")) {
    dotnet tool install wix --version 4.0.6 --tool-path $tools
    if ($LASTEXITCODE -ne 0) { throw 'Instalacion de WiX fallo.' }
}
$env:DOTNET_ROLL_FORWARD='Major'
$components = [Collections.Generic.List[string]]::new()
$refs = [Collections.Generic.List[string]]::new()
$i=0
foreach($file in Get-ChildItem "$out/payload" -Recurse -File | Sort-Object FullName) {
    $id="C$i"; $i++
    $rel=[IO.Path]::GetRelativePath("$out/payload",$file.FullName)
    $dir=[IO.Path]::GetDirectoryName($rel)
    $sub=if($dir) { ' Subdirectory="'+[Security.SecurityElement]::Escape($dir)+'"' } else { '' }
    $service=''
    if($rel -eq 'Agropecuaria.LocalApi.exe') {
        $service='<ServiceInstall Id="LocalService" Name="Agropecuaria.LocalApi" DisplayName="Agropecuaria CM Backend (Staging)" Type="ownProcess" Start="demand" ErrorControl="normal" Account="NT SERVICE\Agropecuaria.LocalApi" Arguments="--windows-service" Vital="yes"/><ServiceControl Id="Control" Name="Agropecuaria.LocalApi" Stop="both" Remove="uninstall" Wait="yes"/><RegistryValue Root="HKLM" Key="SYSTEM\CurrentControlSet\Services\Agropecuaria.LocalApi" Name="Environment" Type="multiString"><MultiStringValue Value="DOTNET_ENVIRONMENT=Staging"/><MultiStringValue Value="ASPNETCORE_ENVIRONMENT=Staging"/></RegistryValue>'
    }
    $src=[Security.SecurityElement]::Escape($file.FullName)
    $components.Add("<Component Id=`"$id`" Directory=`"INSTALLFOLDER`"$sub Guid=`"*`"><File Source=`"$src`" KeyPath=`"yes`"/>$service</Component>")
    $refs.Add("<ComponentRef Id=`"$id`"/>")
}
@"
<Wix xmlns="http://wixtoolset.org/schemas/v4/wxs"><Package Name="Agropecuaria CM Backend Staging" Manufacturer="Agropecuaria CM" Version="$PackageVersion" UpgradeCode="0C169CFB-ECF9-4FC9-9683-719E2FF0B8F6" Scope="perMachine">
<MajorUpgrade DowngradeErrorMessage="Ya hay una version posterior instalada." Schedule="afterInstallInitialize"/><MediaTemplate EmbedCab="yes"/>
<Launch Condition="Installed OR NOT WIX_UPGRADE_DETECTED OR AGRO_CONTROLLED_UPGRADE = 1" Message="Use Update-Backend.ps1 para actualizar una instalacion existente."/>
<StandardDirectory Id="ProgramFiles64Folder"><Directory Id="INSTALLFOLDER" Name="Agropecuaria CM Backend"/></StandardDirectory>
$($components -join "`n")<Feature Id="Main" Title="Backend" Level="1">$($refs -join '')</Feature>
</Package></Wix>
"@ | Set-Content -Encoding UTF8 "$out/Service.wxs"
& "$tools/wix.exe" build "$out/Service.wxs" -arch x64 -o "$out/Agropecuaria-CM-Backend-Staging-x64.msi"
if ($LASTEXITCODE -ne 0) { throw 'Build MSI fallo.' }
if ($SigningThumbprint) { Set-PackageSignature "$out/Agropecuaria-CM-Backend-Staging-x64.msi" $SigningThumbprint }
(Get-FileHash "$out/Agropecuaria-CM-Backend-Staging-x64.msi").Hash | Set-Content "$out/Agropecuaria-CM-Backend-Staging-x64.msi.sha256"
