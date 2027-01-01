# Genera una carpeta autónoma, lista para copiar o comprimir. Uso: .\publicar.ps1 [x64|ARM64]
param([ValidateSet('x64', 'ARM64')][string]$Plataforma = 'x64')
$ErrorActionPreference = 'Stop'
Set-Location $PSScriptRoot
$rid = "win-$($Plataforma.ToLower())"
$destino = "publicado\$rid"
dotnet publish src/Mailto.App/Mailto.App.csproj -c Release -r $rid "-p:Platform=$Plataforma" -o $destino
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
Write-Host "Listo: $PSScriptRoot\$destino\Mailto.exe"
