param([string]$ProfileDirectory = "OUT\ds4-noodle", [switch]$NoRestore)
$ErrorActionPreference = 'Stop'
Set-Location (Split-Path $PSScriptRoot -Parent)
$version = ([xml](Get-Content DS4Windows\DS4WinWPF.csproj -Raw)).Project.PropertyGroup.Version | Where-Object { $_ } | Select-Object -First 1
$release = "OUT\releases\$version-$(Get-Date -Format yyyyMMdd-HHmmss)"
$build = "$release\DS4Noodle"
New-Item -ItemType Directory -Path $build | Out-Null
$extra = @()
if ($NoRestore) { $extra += '--no-restore' }
dotnet publish DS4Windows\DS4WinWPF.csproj -c Release -p:Platform=x64 -r win-x64 --self-contained false -p:UseSharedCompilation=false -o $build @extra -clp:ErrorsOnly
if ($LASTEXITCODE -ne 0 -or !(Test-Path "$build\DS4Noodle.exe")) { throw 'Falha na compilacao' }
Copy-Item -LiteralPath README.md,LICENSE.txt,NOTICE.txt,contributors.txt -Destination $build
$unexpected = Get-ChildItem $build -File -Recurse -Force | Where-Object {
    ($_.FullName -notmatch '\\BezierCurveEditor\\(build\.js|index\.html)$' -and $_.Name -notmatch '\.(dll|exe|deps\.json|runtimeconfig\.json|txt|md|config)$') -or $_.Name -match '^(license\.json|custom_exe_name|mouseaim_debug)'
}
if ($unexpected) { throw "Revise arquivos inesperados antes de distribuir: $unexpected" }
Add-Type -AssemblyName System.IO.Compression.FileSystem
function Write-NoodleZip([string]$name) {
    [IO.Compression.ZipFile]::CreateFromDirectory((Resolve-Path $build).Path,
        (Join-Path (Resolve-Path $release).Path "DS4Noodle_$($version)_$name.zip"),
        [IO.Compression.CompressionLevel]::Optimal, $true)
}
Write-NoodleZip 'Atualizacao_x64'
New-Item -ItemType Directory -Path "$build\Profiles" | Out-Null
foreach ($file in @('Profiles\Default.xml','Actions.xml','Profiles.xml','Auto Profiles.xml')) {
    $src = Join-Path $ProfileDirectory $file
    Copy-Item -LiteralPath $src -Destination "$build\$file"
    if ((Get-FileHash -LiteralPath $src).Hash -ne (Get-FileHash -LiteralPath "$build\$file").Hash) { throw "XML diferente: $file" }
}
Write-NoodleZip 'Completo_x64'
# Include working tree changes and bundled libraries, never the server or local settings.
$source = "$release\Fonte"
$files = git -c core.quotePath=false ls-files --cached --others --exclude-standard -- DS4Windows utils/LicenseChecks
if ($LASTEXITCODE -ne 0 -or !$files) { throw 'Git necessario para montar o pacote de fontes' }
foreach ($file in ($files + @('README.md','LICENSE.txt','NOTICE.txt','contributors.txt','utils/Package-Noodle.ps1','build-mouseaim.bat'))) {
    if ($file -match '(^|/)(bin|obj|\.env|license\.json|Profiles)(/|$)|\.(license|db|pem|pfx|key|user|log)$') { throw "Revisar fonte: $file" }
    $dest = Join-Path $source $file
    New-Item -ItemType Directory -Force -Path (Split-Path $dest -Parent) | Out-Null
    Copy-Item -LiteralPath $file -Destination $dest
}
[IO.Compression.ZipFile]::CreateFromDirectory((Resolve-Path $source).Path, (Join-Path (Resolve-Path $release).Path "DS4Noodle_$($version)_Fonte.zip"))
Get-ChildItem $release -Filter *.zip | ForEach-Object { "$((Get-FileHash -LiteralPath $_.FullName).Hash)  $($_.Name)" } | Set-Content "$release\SHA256SUMS.txt" -Encoding ascii
Write-Output "Pacotes gerados em $release"
