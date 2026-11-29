param(
    [string]$Configuration = "Release",
    [string]$Runtime = "win-x86",
    [switch]$FrameworkDependent
)

$ErrorActionPreference = "Stop"
$RepoRoot = Split-Path -Parent $PSScriptRoot
$AppProj = Join-Path $RepoRoot "src\PS4Trophy.App\PS4Trophy.App.csproj"
$PublishDir = Join-Path $RepoRoot "artifacts\publish\$Runtime"
$IssFile = Join-Path $PSScriptRoot "PS4IlicioTrophy.iss"
$OutDir = Join-Path $RepoRoot "artifacts\installer"

$env:DOTNET_CLI_TELEMETRY_OPTOUT = "1"
$selfContainedArg = if ($FrameworkDependent) { "false" } else { "true" }

Write-Host "==> Publicando PS4Trophy.App ($Configuration / $Runtime / self-contained=$selfContainedArg)..." -ForegroundColor Cyan
dotnet publish $AppProj -c $Configuration -r $Runtime --self-contained $selfContainedArg -p:Platform=x86 --no-restore --disable-build-servers -p:UseSharedCompilation=false -m:1 -o $PublishDir
if ($LASTEXITCODE -ne 0) {
    throw "Falha ao publicar PS4Trophy.App."
}

$isccCandidates = @(
    (Get-Command "iscc" -ErrorAction SilentlyContinue | Select-Object -ExpandProperty Source -ErrorAction SilentlyContinue),
    "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe",
    "$env:ProgramFiles\Inno Setup 6\ISCC.exe",
    "${env:LocalAppData}\Programs\Inno Setup 6\ISCC.exe"
) | Where-Object { $_ -and (Test-Path $_) }

$iscc = $isccCandidates | Select-Object -First 1
if (-not $iscc) {
    Write-Warning "Inno Setup 6 (ISCC.exe) nao encontrado neste computador."
    Write-Host "Instale com: winget install --id JRSoftware.InnoSetup --exact" -ForegroundColor Yellow
    Write-Host "Depois execute novamente este script para gerar $OutDir\PS4IlicioTrophy-Setup-1.0.0.exe." -ForegroundColor Yellow
    exit 2
}

Write-Host "==> Compilando instalador com $iscc..." -ForegroundColor Cyan
& $iscc $IssFile
if ($LASTEXITCODE -ne 0) {
    throw "ISCC.exe falhou com codigo $LASTEXITCODE."
}

Write-Host "==> Instalador gerado em $OutDir" -ForegroundColor Green
