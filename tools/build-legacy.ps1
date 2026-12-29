<#
.SYNOPSIS
    Builds the frozen legacy WinForms tool into a folder.
.DESCRIPTION
    Used by the golden comparison tests. GenerateResourceUsePreserializedResources=true
    works around MSB3823 on the current SDK.
.PARAMETER Output
    Folder that receives the build output (OxidePatcher.exe and its dependencies).
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [string] $Output
)

$ErrorActionPreference = 'Stop'
$repoRoot = Split-Path -Parent $PSScriptRoot
$project = Join-Path $repoRoot 'legacy/src/Oxide.Patcher.csproj'

dotnet build $project -c Release -p:GenerateResourceUsePreserializedResources=true -o $Output
if ($LASTEXITCODE -ne 0) {
    throw "Legacy build failed with exit code $LASTEXITCODE"
}
