<#
.SYNOPSIS
    Checks this PC before installing rNotice. Changes nothing.

.DESCRIPTION
    Run it from the rNotice folder, in a PowerShell window opened as administrator:

        powershell -NoProfile -ExecutionPolicy Bypass -File .\quickstart.ps1

    Each check prints OK, WARN or FAIL. The last line says GOOD TO INSTALL or NOT READY.
    WARN items don't stop the install. Exit code 0 when good to install, 1 when not.

    Read-only: it installs nothing, changes no setting and writes no file.
#>
[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'

$script:Failures = 0
$script:Warnings = 0

function Write-Check {
    param([ValidateSet('OK', 'WARN', 'FAIL', 'INFO')] [string] $Result, [string] $Name, [string] $Detail = '')
    $colour = @{ OK = 'Green'; WARN = 'Yellow'; FAIL = 'Red'; INFO = 'Gray' }[$Result]
    Write-Host ('  [{0,-4}] ' -f $Result) -ForegroundColor $colour -NoNewline
    Write-Host $Name -NoNewline
    if ($Detail) { Write-Host " - $Detail" -ForegroundColor Gray } else { Write-Host '' }
    if ($Result -eq 'FAIL') { $script:Failures++ }
    if ($Result -eq 'WARN') { $script:Warnings++ }
}

$RepoRoot  = $PSScriptRoot
$Installer = Join-Path $RepoRoot 'install\Install.ps1'
$Csproj    = Join-Path $RepoRoot 'src\rNotice.Agent\rNotice.Agent.csproj'

Write-Host ''
Write-Host 'rNotice quickstart: checking this PC before install' -ForegroundColor Cyan
Write-Host ''

# 1. The right folder: the installer and the source it builds from.
if ((Test-Path $Installer) -and (Test-Path $Csproj)) {
    Write-Check OK 'rNotice folder' $RepoRoot
} else {
    Write-Check FAIL 'rNotice folder' "install\Install.ps1 or the source isn't next to this script. Run it from the rNotice folder."
}

# 2. Administrator: the installer writes to Program Files and HKLM.
$principal = [Security.Principal.WindowsPrincipal]::new([Security.Principal.WindowsIdentity]::GetCurrent())
if ($principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    Write-Check OK 'Running as administrator'
} else {
    Write-Check FAIL 'Running as administrator' 'Close this window, right-click PowerShell, choose Run as administrator, and run this again.'
}

# 3. Windows 10 1809 (build 17763) or later, 64-bit: sign-in goes through the Windows broker (WAM).
$os = Get-CimInstance Win32_OperatingSystem
$build = [int]$os.BuildNumber
if ($build -ge 17763) {
    Write-Check OK 'Windows version' "$($os.Caption) (build $build)"
} else {
    Write-Check FAIL 'Windows version' "build $build. rNotice needs Windows 10 1809 (build 17763) or later."
}
if ([Environment]::Is64BitOperatingSystem) {
    Write-Check OK '64-bit Windows'
} else {
    Write-Check FAIL '64-bit Windows' 'rNotice is built for win-x64.'
}

# 4. Execution policy: -ExecutionPolicy Bypass works unless Group Policy forces one.
$forced = @('MachinePolicy', 'UserPolicy') | ForEach-Object {
    $policy = Get-ExecutionPolicy -Scope $_
    if ($policy -ne 'Undefined') { "$_ = $policy" }
}
if (-not $forced) {
    Write-Check OK 'Execution policy' 'not set by Group Policy, so -ExecutionPolicy Bypass will work'
} elseif ($forced -match 'Restricted|AllSigned') {
    Write-Check FAIL 'Execution policy' "Group Policy sets $($forced -join ', '). The installer script can't run. Ask IT."
} else {
    Write-Check OK 'Execution policy' "Group Policy sets $($forced -join ', '), which allows the installer"
}

# 5. The .NET 8 SDK: the installer builds rNotice from source.
$dotnet = Get-Command dotnet -ErrorAction SilentlyContinue
$sdks = @()
$runtimes = @()
if ($dotnet) {
    $sdks = @(& dotnet --list-sdks 2>$null)
    $runtimes = @(& dotnet --list-runtimes 2>$null)
}
$sdk8 = $sdks | Where-Object { $_ -match '^(\d+)\.' -and [int]$Matches[1] -ge 8 } | Select-Object -Last 1
if (-not $dotnet) {
    Write-Check FAIL '.NET SDK' 'dotnet is not on PATH. Install the .NET 8 SDK: https://dotnet.microsoft.com/download/dotnet/8.0'
} elseif ($sdk8) {
    Write-Check OK '.NET SDK' ($sdk8 -replace '\s*\[.*$', '')
} else {
    Write-Check FAIL '.NET SDK' 'no .NET 8 (or later) SDK. Install the .NET 8 SDK: https://dotnet.microsoft.com/download/dotnet/8.0'
}

# 6. The .NET 8 Desktop Runtime: rNotice runs on it, unless installed with -SelfContained.
$desktop8 = $runtimes | Where-Object { $_ -match '^Microsoft\.WindowsDesktop\.App 8\.' } | Select-Object -Last 1
if ($desktop8) {
    Write-Check OK '.NET 8 Desktop Runtime' (($desktop8 -replace '\s*\[.*$', '') -replace '^Microsoft\.WindowsDesktop\.App ', '')
} else {
    Write-Check WARN '.NET 8 Desktop Runtime' 'not found. Install it, or add -SelfContained to the install command.'
}

# 7. Package download: the first build restores packages from nuget.org.
try {
    $null = Invoke-WebRequest -Uri 'https://api.nuget.org/v3/index.json' -UseBasicParsing -Method Head -TimeoutSec 10
    Write-Check OK 'nuget.org reachable'
} catch {
    Write-Check WARN 'nuget.org reachable' "couldn't reach it ($($_.Exception.Message)). The build fails unless the packages are already cached."
}

# 8. Disk space on the Program Files drive, for the build and the install.
$drive = (Split-Path $env:ProgramFiles -Qualifier)
$freeGb = [math]::Round((Get-CimInstance Win32_LogicalDisk -Filter "DeviceID='$drive'").FreeSpace / 1GB, 1)
if ($freeGb -ge 1) {
    Write-Check OK 'Disk space' "$freeGb GB free on $drive"
} else {
    Write-Check WARN 'Disk space' "only $freeGb GB free on $drive. The build and install need about 1 GB."
}

# 9. Your Windows account: rNotice signs in as the Windows user, through the broker.
$upn = $null
try { $upn = (& whoami /upn 2>$null) } catch { }
if ($upn -match '@bravurasecurity\.com$') {
    Write-Check OK 'Windows account' $upn
} elseif ($upn) {
    Write-Check WARN 'Windows account' "$upn. rNotice signs in with your Bravura Security account."
} else {
    Write-Check WARN 'Windows account' "couldn't read your sign-in name. rNotice signs in with your Bravura Security account."
}

# 10. What's installed now, and what this folder would install.
if (Test-Path $Csproj) {
    $version = ([xml](Get-Content $Csproj)).Project.PropertyGroup.Version | Where-Object { $_ } | Select-Object -First 1
    $installed = Get-ItemProperty 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\rNotice' -ErrorAction SilentlyContinue
    if ($installed) {
        Write-Check INFO 'Version' "$($installed.DisplayVersion) installed, this folder installs $version"
    } else {
        Write-Check INFO 'Version' "not installed yet, this folder installs $version"
    }
}
if (Get-Process -Name 'rNotice' -ErrorAction SilentlyContinue) {
    Write-Check INFO 'rNotice is running' 'the installer closes it and starts the new one'
}

Write-Host ''
if ($script:Failures -eq 0) {
    Write-Host 'GOOD TO INSTALL' -ForegroundColor Green
    if ($script:Warnings -gt 0) { Write-Host "  ($($script:Warnings) warning(s) above: read them, but they don't stop the install.)" -ForegroundColor Yellow }
    Write-Host ''
    Write-Host 'Next, run:'
    Write-Host '  powershell -NoProfile -ExecutionPolicy Bypass -File .\install\Install.ps1 -Launch' -ForegroundColor Cyan
    Write-Host ''
    exit 0
} else {
    Write-Host "NOT READY: fix the $($script:Failures) item(s) marked FAIL, then run this again." -ForegroundColor Red
    Write-Host ''
    exit 1
}
