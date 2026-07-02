# Publica uma nova versao do widget:
#   .\release.ps1 -Version 1.2.0
# 1. Atualiza AppInfo.Version no Program.cs
# 2. Compila
# 3. Cria a release vX.Y.Z no GitHub com o ClaudeUsage.exe anexado
# Requisitos: GitHub CLI (gh) autenticado, e AppInfo.UpdateRepo preenchido no Program.cs.
# NOTA: ficheiro mantido em ASCII puro (PowerShell 5.1 nao le UTF-8 sem BOM).
param(
    [Parameter(Mandatory = $true)][string]$Version,
    [string]$Notes = ""
)
$ErrorActionPreference = 'Stop'

if ($Version -notmatch '^\d+\.\d+\.\d+$') { throw "Versao invalida: usa o formato 1.2.3" }

# Localiza o GitHub CLI mesmo em terminais abertos antes da instalacao (PATH antigo)
$gh = $null
$ghCmd = Get-Command gh -ErrorAction SilentlyContinue
if ($ghCmd) { $gh = $ghCmd.Source }
if (-not $gh) {
    $ghDefault = 'C:\Program Files\GitHub CLI\gh.exe'
    if (Test-Path $ghDefault) { $gh = $ghDefault }
}
if (-not $gh) { throw "GitHub CLI (gh) nao encontrado. Instala com: winget install GitHub.cli" }

$src = Join-Path $PSScriptRoot 'Program.cs'
$code = Get-Content $src -Raw -Encoding UTF8

# Repo de destino (lido do proprio codigo, para nao haver divergencia)
if ($code -notmatch 'UpdateRepo\s*=\s*"([^"]+)"') {
    throw "AppInfo.UpdateRepo esta vazio no Program.cs - preenche primeiro (ex.: utilizador/claude-usage-widget)."
}
$repo = $Matches[1]

# Escreve a nova versao (UTF-8 com BOM, que o csc le corretamente)
$code = $code -replace 'public const string Version = "[^"]+"', ('public const string Version = "' + $Version + '"')
[System.IO.File]::WriteAllText($src, $code, (New-Object System.Text.UTF8Encoding($true)))

# O widget em execucao bloqueia a escrita do exe: para antes, relanca depois
$wasRunning = $false
if (Get-Process ClaudeUsage -ErrorAction SilentlyContinue) {
    $wasRunning = $true
    Stop-Process -Name ClaudeUsage -Force
    Start-Sleep -Milliseconds 800
}

# Compila
cmd /c (Join-Path $PSScriptRoot 'build.cmd')
if ($LASTEXITCODE -ne 0) { throw "A compilacao falhou." }

if ($Notes -eq "") { $Notes = "Versao $Version" }

# Publica
& $gh release create ("v" + $Version) (Join-Path $PSScriptRoot 'ClaudeUsage.exe') `
    --repo $repo --title ("v" + $Version) --notes $Notes
if ($LASTEXITCODE -ne 0) { throw "O gh release create falhou." }

if ($wasRunning) { Start-Process (Join-Path $PSScriptRoot 'ClaudeUsage.exe') }

Write-Host ""
Write-Host "Publicado: v$Version em $repo - os widgets instalados atualizam-se sozinhos em ~24 h (ou via 'Procurar atualizacoes')."
