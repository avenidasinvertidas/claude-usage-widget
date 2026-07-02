# Publica uma nova versão do widget:
#   .\release.ps1 -Version 1.2.0
# 1. Atualiza AppInfo.Version no Program.cs
# 2. Compila
# 3. Cria a release vX.Y.Z no GitHub com o ClaudeUsage.exe anexado
# Requisitos: GitHub CLI (gh) autenticado, e AppInfo.UpdateRepo preenchido no Program.cs.
param(
    [Parameter(Mandatory = $true)][string]$Version,
    [string]$Notes = ""
)
$ErrorActionPreference = 'Stop'

if ($Version -notmatch '^\d+\.\d+\.\d+$') { throw "Versão inválida: usa o formato 1.2.3" }

$src = Join-Path $PSScriptRoot 'Program.cs'
$code = Get-Content $src -Raw

# Repo de destino (lido do próprio código, para não haver divergência)
if ($code -notmatch 'UpdateRepo\s*=\s*"([^"]+)"') {
    throw "AppInfo.UpdateRepo está vazio no Program.cs — preenche primeiro (ex.: utilizador/claude-usage-widget)."
}
$repo = $Matches[1]

# Escreve a nova versão
$code = $code -replace 'public const string Version = "[^"]+"', ('public const string Version = "' + $Version + '"')
Set-Content -Path $src -Value $code -Encoding UTF8

# Compila
cmd /c (Join-Path $PSScriptRoot 'build.cmd')
if ($LASTEXITCODE -ne 0) { throw "A compilação falhou." }

if ($Notes -eq "") { $Notes = "Versão $Version" }

# Publica
gh release create ("v" + $Version) (Join-Path $PSScriptRoot 'ClaudeUsage.exe') `
    --repo $repo --title ("v" + $Version) --notes $Notes

Write-Host ""
Write-Host "Publicado: v$Version em $repo — os widgets instalados atualizam-se sozinhos em ~24 h (ou via 'Procurar atualizações')."
