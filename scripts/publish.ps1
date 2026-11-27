# Собирает автономную версию SteelCue для Windows x64: .NET на целевом ПК не нужен.
# Результат: dist\SteelCue\SteelCue.exe и архив dist\SteelCue-<версия>-win-x64.zip

[CmdletBinding()]
param(
    [switch]$SkipTests
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$dist = Join-Path $root 'dist'
$output = Join-Path $dist 'SteelCue'
$project = Join-Path $root 'src\SteelCue.App\SteelCue.App.csproj'

if (Get-Process -Name SteelCue -ErrorAction SilentlyContinue | Where-Object { $_.Path -like "$output*" }) {
    throw 'Закройте SteelCue, запущенный из папки dist, и повторите сборку.'
}

if (-not $SkipTests) {
    dotnet test (Join-Path $root 'tests\SteelCue.Tests') -c Release --nologo
    if ($LASTEXITCODE -ne 0) { throw 'Тесты не пройдены.' }
}

if (Test-Path $output) {
    Remove-Item -LiteralPath $output -Recurse -Force
}

dotnet publish $project -c Release -r win-x64 --self-contained true -p:PublishReadyToRun=true -o $output --nologo
if ($LASTEXITCODE -ne 0) { throw 'Сборка не удалась.' }

# Отладочные символы в поставку не входят.
Get-ChildItem -LiteralPath $output -Recurse -Filter *.pdb | Remove-Item -Force

$version = (Get-Item (Join-Path $output 'SteelCue.exe')).VersionInfo.ProductVersion.Split('+')[0]
$zip = Join-Path $dist "SteelCue-$version-win-x64.zip"
if (Test-Path $zip) {
    Remove-Item -LiteralPath $zip -Force
}

Compress-Archive -Path (Join-Path $output '*') -DestinationPath $zip -CompressionLevel Optimal

$sizeMb = [math]::Round((Get-ChildItem -LiteralPath $output -Recurse | Measure-Object Length -Sum).Sum / 1MB)
$zipMb = [math]::Round((Get-Item -LiteralPath $zip).Length / 1MB)
Write-Host "Готово: $output ($sizeMb МБ)"
Write-Host "Архив:  $zip ($zipMb МБ)"
