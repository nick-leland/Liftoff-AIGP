<#
.SYNOPSIS
  PowerShell entrypoint for the Liftoff-AIGP mod installer.
.EXAMPLE
  .\install.ps1
  .\install.ps1 --mods both
  .\install.ps1 --mods gates
  .\install.ps1 --mods bridge --build
  .\install.ps1 --status
#>
$scriptDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$installer = Join-Path $scriptDir "install.py"

$py = Get-Command python -ErrorAction SilentlyContinue
if ($py) {
    & $py.Source $installer @args
    exit $LASTEXITCODE
}

$pyLauncher = Get-Command py -ErrorAction SilentlyContinue
if ($pyLauncher) {
    & $pyLauncher.Source -3 $installer @args
    exit $LASTEXITCODE
}

Write-Error "Python 3 not found on PATH. Install Python 3 or run 'python install.py'."
exit 1
