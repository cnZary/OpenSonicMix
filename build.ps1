# Builds SonicCubePanel completely.
#
# Keep this file in plain ASCII: Windows PowerShell 5.1 reads it in the encoding of the system, and any
# other character can then break the script.
#
# By default it builds the framework-dependent version, which is small but needs the .NET 10 runtime:
#   1. Restore and build the whole solution (Release)
#   2. Run the protocol, IPC and WPF regression tests
#   3. Publish SonicCube.Tray   (framework-dependent single file, win-x64)
#   4. Publish SonicCube.Panel  (framework-dependent single file, win-x64, includes the Chinese texts)
#   5. Collect the results in publish\  (SonicCube.Tray.exe / SonicCube.Panel.exe)
#
# With -Static it builds the self-contained version, which needs no runtime but is much larger:
#   - Tray uses NativeAOT (~3 MB); -SkipAot makes it an ordinary self-contained single file
#   - Panel is a self-contained single file (~130 MB)
#
# Usage:
#   .\build.ps1                      framework-dependent build (default, small)
#   .\build.ps1 -Static              static build (self-contained, large)
#   .\build.ps1 -Static -SkipAot     static build, Tray without NativeAOT
#   .\build.ps1 -SkipTests           skip the unit tests
#   .\build.ps1 -NoClean             keep publish\ and only overwrite the built files
#   .\build.ps1 -Configuration Debug use another build configuration
#
# The options can be combined, for example:  .\build.ps1 -Static -SkipTests

[CmdletBinding()]
param(
    [string]$Configuration = 'Release',
    [switch]$Static,
    [switch]$SkipTests,
    [switch]$SkipAot,
    [switch]$NoClean
)

$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
# One clear line instead of PowerShell's own report, which is in the language of the system.
trap {
    Write-Host "`nBUILD FAILED: $_" -ForegroundColor Red
    exit 1
}

function Write-Step([string]$Message) {
    Write-Host "`n==> $Message" -ForegroundColor Cyan
}

function Get-SecurePath([string]$Path) {
    try {
        $resolved = (Get-Item -LiteralPath $Path -Force -ErrorAction Stop).FullName
        return $resolved
    } catch {
        return $Path
    }
}

function Get-SourceExeHash([string]$ExePath) {
    if (Test-Path -LiteralPath $ExePath) {
        return (Get-FileHash -LiteralPath $ExePath -Algorithm SHA256).Hash
    }
    return $null
}

function Invoke-Dotnet([string[]]$Arguments, [string]$What) {
    Write-Host ("    dotnet " + ($Arguments -join ' ')) -ForegroundColor DarkGray
    # With 'Stop', Windows PowerShell 5.1 would end the script as soon as dotnet writes to its error output.
    # The exit code below tells whether it failed.
    $ErrorActionPreference = 'Continue'
    # Without this, dotnet uses the language of the system.
    $language = $env:DOTNET_CLI_UI_LANGUAGE
    $env:DOTNET_CLI_UI_LANGUAGE = 'en'
    try {
        & dotnet @Arguments 2>&1 | ForEach-Object {
            if ($_ -is [System.Management.Automation.ErrorRecord]) {
                Write-Host $_.Exception.Message -ForegroundColor DarkGray
            } else {
                Write-Host $_
            }
        }
    } finally {
        $env:DOTNET_CLI_UI_LANGUAGE = $language
    }
    if ($LASTEXITCODE -ne 0) {
        throw "$What failed (exit code $LASTEXITCODE)"
    }
}

$RepoRoot = Get-SecurePath $PSScriptRoot
$PublishDir = Join-Path $RepoRoot 'publish'
$Solution = Join-Path $RepoRoot 'SonicCubePanel.slnx'
$TrayProj = Join-Path $RepoRoot 'SonicCube.Tray\SonicCube.Tray.csproj'
$PanelProj = Join-Path $RepoRoot 'SonicCube.Panel\SonicCube.Panel.csproj'
$Rid = 'win-x64'
$StartTime = Get-Date

if (-not (Get-Command dotnet -ErrorAction SilentlyContinue)) {
    throw "The dotnet SDK was not found. Please install the .NET 10 SDK: https://dotnet.microsoft.com/download"
}

Write-Step "Restoring and building the solution ($Configuration)"
Invoke-Dotnet @('build', $Solution, '-c', $Configuration) 'Building the solution'

if (-not $SkipTests) {
    Write-Step "Running the unit tests (Protocol + Panel)"
    Invoke-Dotnet @('test', $Solution, '-c', $Configuration, '--no-build') 'Running the unit tests'
} else {
    Write-Host "`n==> Skipping the unit tests (-SkipTests)" -ForegroundColor Yellow
}

if (-not $NoClean -and (Test-Path -LiteralPath $PublishDir)) {
    Remove-Item -LiteralPath $PublishDir -Recurse -Force
}
New-Item -ItemType Directory -Force $PublishDir | Out-Null

$TrayPublishDir = Join-Path $RepoRoot "SonicCube.Tray\bin\$Configuration\net10.0-windows\$Rid\publish"
$PanelPublishDir = Join-Path $RepoRoot "SonicCube.Panel\bin\$Configuration\net10.0-windows\$Rid\publish"

if ($Static) {
    if ($SkipAot) {
        Write-Step "Publishing SonicCube.Tray (self-contained single file, no AOT)"
        Invoke-Dotnet @('publish', $TrayProj, '-c', $Configuration, '-r', $Rid,
                        '--self-contained', 'true', '--no-restore',
                        '-p:PublishAot=false', '-p:PublishSingleFile=true',
                        '-p:IncludeNativeLibrariesForSelfExtract=true') 'Publishing the Tray'
    } else {
        Write-Step "Publishing SonicCube.Tray (NativeAOT, needs the C++ build tools, takes longer)"
        Invoke-Dotnet @('publish', $TrayProj, '-c', $Configuration, '-r', $Rid, '--no-restore') 'Publishing the Tray'
    }

    Write-Step "Publishing SonicCube.Panel (self-contained single file)"
    Invoke-Dotnet @('publish', $PanelProj, '-c', $Configuration, '-r', $Rid,
                    '--self-contained', 'true', '--no-restore') 'Publishing the Panel'
} else {
    Write-Step "Publishing SonicCube.Tray (framework-dependent single file)"
    Invoke-Dotnet @('publish', $TrayProj, '-c', $Configuration, '-r', $Rid,
                    '--self-contained', 'false', '--no-restore',
                    '-p:PublishAot=false', '-p:PublishSingleFile=true',
                    '-p:IncludeNativeLibrariesForSelfExtract=true') 'Publishing the Tray'

    Write-Step "Publishing SonicCube.Panel (framework-dependent single file)"
    Invoke-Dotnet @('publish', $PanelProj, '-c', $Configuration, '-r', $Rid,
                    '--self-contained', 'false', '--no-restore',
                    '-p:PublishSingleFile=true',
                    '-p:IncludeNativeLibrariesForSelfExtract=true') 'Publishing the Panel'
}

Write-Step "Collecting the results in publish\"
$TraySrcExe = Join-Path $TrayPublishDir 'SonicCube.Tray.exe'
$PanelSrcExe = Join-Path $PanelPublishDir 'SonicCube.Panel.exe'
$TraySrcHash = Get-SourceExeHash $TraySrcExe
$PanelSrcHash = Get-SourceExeHash $PanelSrcExe

Copy-Item -LiteralPath $TraySrcExe -Destination $PublishDir
Copy-Item -LiteralPath $PanelSrcExe -Destination $PublishDir

$TrayDst = Join-Path $PublishDir 'SonicCube.Tray.exe'
$PanelDst = Join-Path $PublishDir 'SonicCube.Panel.exe'
$TrayDstHash = (Get-FileHash -LiteralPath $TrayDst -Algorithm SHA256).Hash
$PanelDstHash = (Get-FileHash -LiteralPath $PanelDst -Algorithm SHA256).Hash
if ($TraySrcHash -and $TrayDstHash -ne $TraySrcHash) {
    throw "The hash of the Tray exe changed while it was copied to publish\; it may have been tampered with"
}
if ($PanelSrcHash -and $PanelDstHash -ne $PanelSrcHash) {
    throw "The hash of the Panel exe changed while it was copied to publish\; it may have been tampered with"
}

$Elapsed = (Get-Date) - $StartTime
Write-Step "Build finished in $([math]::Round($Elapsed.TotalSeconds, 1)) seconds"
Write-Host "Output folder: $PublishDir"
Get-ChildItem -Recurse $PublishDir | ForEach-Object {
    $size = if ($_.PSIsContainer) { '' } else { '  ({0:N1} MB)' -f ($_.Length / 1MB) }
    Write-Host "    $($_.FullName.Substring($PublishDir.Length + 1))$size"
}
