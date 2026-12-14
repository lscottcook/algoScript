<#
.SYNOPSIS
    Creates a new Quantower strategy project from this template.

.EXAMPLE
    powershell -ExecutionPolicy Bypass -File .\Template\New-Strategy.ps1 -Name OpeningRange

    Creates ..\OpeningRange\OpeningRange.slnx and ..\OpeningRange\OpeningRange\OpeningRange.{cs,csproj}
    next to this Template folder, with the namespace, class, assembly, Quantower output folder,
    order tag and CSV file name all renamed. Then edit DecideEntry() / CheckExit() in the .cs file.
#>
param(
    [Parameter(Mandatory = $true)][string]$Name,
    # Folder the new project folder is created in (default: the repository root, beside Template).
    [string]$Destination
)

$ErrorActionPreference = 'Stop'

if ($Name -notmatch '^[A-Za-z_][A-Za-z0-9_]*$') {
    throw "Name '$Name' must be a C# identifier: letters, digits and _, not starting with a digit."
}
if ($Name -ceq 'Template') { throw "Pick a name other than Template." }

$templateRoot = $PSScriptRoot
if (-not $Destination) { $Destination = Split-Path $templateRoot -Parent }
$target = Join-Path $Destination $Name
if (Test-Path $target) { throw "$target already exists." }

# Only the source files: never .vs, bin or obj.
$files = @(
    @{ From = 'Template.slnx';             To = "$Name.slnx" },
    @{ From = 'Template\Template.cs';      To = "$Name\$Name.cs" },
    @{ From = 'Template\Template.csproj';  To = "$Name\$Name.csproj" }
)

$utf8Bom = New-Object System.Text.UTF8Encoding($true)
foreach ($f in $files) {
    $src = Join-Path $templateRoot $f.From
    $dst = Join-Path $target $f.To
    New-Item -ItemType Directory -Force (Split-Path $dst -Parent) | Out-Null
    $text = [System.IO.File]::ReadAllText($src)
    # Case-sensitive: renames identifiers, paths, the order tag and the CSV name.
    $text = $text -creplace 'Template', $Name
    [System.IO.File]::WriteAllText($dst, $text, $utf8Bom)
    Write-Host "Created $dst"
}

Write-Host ""
Write-Host "Next:"
Write-Host "  1. Open $target\$Name.slnx"
Write-Host "  2. Edit DecideEntry() / CheckExit() (and inputs) in $Name\$Name.cs"
Write-Host "  3. Build: dotnet build `"$target\$Name\$Name.csproj`"  (output goes to Quantower's Strategies\$Name folder)"
