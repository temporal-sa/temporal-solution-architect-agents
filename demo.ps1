# Wrapper for scripts/democtl.py (Windows PowerShell / pwsh).  Usage: .\demo.ps1 <command>   (.\demo.ps1 --help)
$ErrorActionPreference = "Stop"
$script = Join-Path $PSScriptRoot "scripts\democtl.py"
if (Get-Command py -ErrorAction SilentlyContinue) { & py -3 $script @args }
elseif (Get-Command python -ErrorAction SilentlyContinue) { & python $script @args }
else { Write-Error "Python 3.10+ is required (https://www.python.org/downloads/)"; exit 1 }
exit $LASTEXITCODE
