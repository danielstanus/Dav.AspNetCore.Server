<#
.SYNOPSIS
Checks .NET package references across the whole solution and optionally updates them.

.DESCRIPTION
Scans every .csproj listed in the solution for PackageReference entries, checks the
latest stable version from NuGet, and optionally updates the project files.
When updates are applied, the script runs dotnet restore automatically.

It also runs 'dotnet list package --vulnerable' as a security gate: if any vulnerable
package is found the script reports it and exits with code 1.

It supports a simple allowlist model for package version prefixes, so major upgrades
are never applied implicitly. The defaults pin every dependency of this repository
to its current major line (see -AllowedVersionPrefixes).

Exit codes: 0 = no vulnerable packages and no errors; 1 = vulnerable packages found
or an update failed.

.EXAMPLE
powershell -File .\scripts\ci\check-and-update-dotnet-dependencies.ps1

.EXAMPLE
powershell -File .\scripts\ci\check-and-update-dotnet-dependencies.ps1 -Update

.EXAMPLE
powershell -File .\scripts\ci\check-and-update-dotnet-dependencies.ps1 -Update -SkipRestore

.EXAMPLE
powershell -File .\scripts\ci\check-and-update-dotnet-dependencies.ps1 -BlockedPackages @('Npgsql') -Update
#>

[CmdletBinding()]
param(
    [string]$SolutionPath = "src/Dav.AspNetCore.Server.sln",
    [string[]]$BlockedPackages = @(),
    [hashtable]$AllowedVersionPrefixes = @{
        "Microsoft.Data.Sqlite" = @("10")
        "Microsoft.Data.Sqlite.Core" = @("10")
        "Microsoft.Data.SqlClient" = @("6")
        "Microsoft.Extensions.DependencyInjection.Abstractions" = @("10")
        "Microsoft.NET.Test.Sdk" = @("18")
        "System.Security.Cryptography.Pkcs" = @("9")
        "Npgsql" = @("9")
        "SQLitePCLRaw.bundle_e_sqlite3" = @("2")
        "xunit" = @("2")
        "xunit.runner.visualstudio" = @("3")
        "coverlet.collector" = @("6")
        "Moq" = @("4")
    },
    [switch]$Update,
    [switch]$SkipRestore,
    [switch]$SkipVulnerableCheck
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

if ($null -eq $AllowedVersionPrefixes) {
    $AllowedVersionPrefixes = @{}
}

if ($null -eq (Get-Command dotnet -ErrorAction SilentlyContinue)) {
    throw ".NET SDK (dotnet) was not found on PATH."
}

function Get-RepoRoot {
    return [System.IO.Path]::GetFullPath((Join-Path $PSScriptRoot "..\.."))
}

function Get-FullPath {
    param([string]$Path, [string]$Base)

    if ([System.IO.Path]::IsPathRooted($Path)) {
        return $Path
    }

    return [System.IO.Path]::GetFullPath((Join-Path $Base $Path))
}

function Get-SolutionProjects {
    param([string]$SolutionFile)

    $solutionDir = Split-Path -Parent $SolutionFile
    $projects = @()
    foreach ($line in (Get-Content -Path $SolutionFile)) {
        if ($line -match '^Project\([^)]+\)\s*=\s*"[^"]+",\s*"([^"]+\.csproj)"') {
            $projectFile = Get-FullPath -Path $Matches[1] -Base $solutionDir
            if (Test-Path -Path $projectFile -PathType Leaf) {
                $projects += $projectFile
            }
            else {
                Write-Host "Project listed in solution not found: $projectFile" -ForegroundColor Yellow
            }
        }
    }

    return @($projects)
}

function Get-PackageReferences {
    param([string[]]$ProjectFiles)

    $references = @()
    foreach ($projectFile in $ProjectFiles) {
        $document = [System.Xml.XmlDocument]::new()
        $document.Load($projectFile)

        $nodes = $document.SelectNodes("//*[local-name()='PackageReference']")
        foreach ($node in $nodes) {
            $packageId = $node.GetAttribute("Include")
            if ([string]::IsNullOrWhiteSpace($packageId)) {
                continue
            }

            $currentVersion = $node.GetAttribute("Version")
            if ([string]::IsNullOrWhiteSpace($currentVersion)) {
                continue
            }

            $references += [pscustomobject]@{
                PackageId = $packageId
                CurrentVersion = $currentVersion
                VersionFile = $projectFile
            }
        }
    }

    return @($references)
}

function Compare-Versions {
    param([string]$v1, [string]$v2)

    # Returns: -1 if v1 < v2, 0 if equal, 1 if v1 > v2
    try {
        $ver1 = [System.Version]::new($v1)
        $ver2 = [System.Version]::new($v2)
        return $ver1.CompareTo($ver2)
    }
    catch {
        if ($v1 -lt $v2) { return -1 }
        elseif ($v1 -eq $v2) { return 0 }
        else { return 1 }
    }
}

function Get-NuGetVersions {
    param([string]$PackageId)

    $encoded = [System.Uri]::EscapeDataString($PackageId.ToLowerInvariant())
    $url = "https://api.nuget.org/v3-flatcontainer/$encoded/index.json"

    try {
        $response = Invoke-RestMethod -Uri $url -TimeoutSec 30 -ErrorAction Stop
    }
    catch {
        return @()
    }

    if ($null -eq $response -or $null -eq $response.versions) {
        return @()
    }

    # Filter stable versions (no prerelease suffixes) and sort ascending.
    $stableVersions = @()
    foreach ($version in $response.versions) {
        if ($version -notmatch '-') {
            $stableVersions += $version
        }
    }

    for ($i = 0; $i -lt $stableVersions.Count - 1; $i++) {
        for ($j = 0; $j -lt $stableVersions.Count - 1 - $i; $j++) {
            $cmp = Compare-Versions -v1 $stableVersions[$j] -v2 $stableVersions[$j + 1]
            if ($cmp -gt 0) {
                $temp = $stableVersions[$j]
                $stableVersions[$j] = $stableVersions[$j + 1]
                $stableVersions[$j + 1] = $temp
            }
        }
    }

    return @($stableVersions)
}

function Get-TargetVersion {
    param(
        [string]$PackageId,
        [string[]]$BlockedPackageIds,
        [hashtable]$VersionPrefixRules
    )

    if ($null -ne $BlockedPackageIds -and $BlockedPackageIds.Count -gt 0) {
        foreach ($blocked in $BlockedPackageIds) {
            if ($PackageId -eq $blocked) {
                return [pscustomobject]@{ Allowed = $false; Reason = 'Blocked by explicit blocklist'; Version = $null }
            }
        }
    }

    $versions = @(Get-NuGetVersions -PackageId $PackageId)
    if ($versions.Count -eq 0) {
        return [pscustomobject]@{ Allowed = $false; Reason = 'Unable to resolve versions from NuGet'; Version = $null }
    }

    $latest = $versions[-1]

    if ($VersionPrefixRules.ContainsKey($PackageId)) {
        $allowedPrefixes = $VersionPrefixRules[$PackageId]
        $matching = @()

        foreach ($v in $versions) {
            foreach ($prefix in $allowedPrefixes) {
                if ([string]::IsNullOrWhiteSpace($prefix)) {
                    continue
                }
                if ($v.StartsWith($prefix)) {
                    $matching += $v
                    break
                }
            }
        }

        if ($matching.Count -eq 0) {
            return [pscustomobject]@{ Allowed = $false; Reason = "No version matches the allowed prefix rule ($($allowedPrefixes -join ', '))"; Version = $latest }
        }

        return [pscustomobject]@{ Allowed = $true; Reason = $null; Version = $matching[-1] }
    }

    return [pscustomobject]@{ Allowed = $true; Reason = $null; Version = $latest }
}

function Update-PackageVersion {
    param(
        [string]$ProjectFile,
        [string]$PackageId,
        [string]$NewVersion
    )

    $content = Get-Content -Path $ProjectFile -Raw
    $pattern = '(?ms)(<PackageReference\b(?=[^>]*\bInclude="' + [regex]::Escape($PackageId) + '"(?:\s|/?>))[^>]*\bVersion=")([^"]*)(")'
    $updatedContent = [regex]::Replace($content, $pattern, "`${1}$NewVersion`${3}", 1)

    if ($updatedContent -eq $content) {
        throw "Package reference not found or not updated: $PackageId"
    }

    Set-Content -Path $ProjectFile -Value $updatedContent -NoNewline
}

function Get-VulnerablePackageCount {
    param([string]$SolutionFile)

    # 'dotnet list package --vulnerable' has no machine-readable output, but every
    # vulnerable package is reported on its own line starting with '>'. The check
    # is locale-independent because clean projects print no such lines.
    $output = & dotnet list $SolutionFile package --vulnerable --include-transitive 2>&1 | Out-String
    Write-Host $output

    $rows = @($output -split "`r?`n" | Where-Object { $_ -match '^\s*>' })
    return $rows.Count
}

# Main execution
$repoRoot = Get-RepoRoot
$fullSolutionPath = Get-FullPath -Path $SolutionPath -Base $repoRoot
if (-not (Test-Path -Path $fullSolutionPath -PathType Leaf)) {
    throw "Solution file not found: $fullSolutionPath"
}

Write-Host 'Scanning .NET package references...' -ForegroundColor Cyan
Write-Host "Solution: $fullSolutionPath" -ForegroundColor Cyan
Write-Host ''

$projectFiles = @(Get-SolutionProjects -SolutionFile $fullSolutionPath)
Write-Host "Projects scanned: $($projectFiles.Count)" -ForegroundColor Cyan

$vulnerableCount = 0
if (-not $SkipVulnerableCheck.IsPresent) {
    Write-Host ''
    Write-Host 'Checking for vulnerable packages...' -ForegroundColor Cyan
    $vulnerableCount = Get-VulnerablePackageCount -SolutionFile $fullSolutionPath
    if ($vulnerableCount -gt 0) {
        Write-Host "VULNERABLE PACKAGES FOUND: $vulnerableCount (see listing above)" -ForegroundColor Red
    }
    else {
        Write-Host 'No vulnerable packages.' -ForegroundColor Green
    }
}

Write-Host ''
$references = @(Get-PackageReferences -ProjectFiles $projectFiles)
if ($references.Count -eq 0) {
    Write-Host 'No package references found.' -ForegroundColor Yellow
    if ($vulnerableCount -gt 0) { exit 1 }
    exit 0
}

# Group by package id so a package referenced by several projects is checked once
# but updated in every owning file.
$grouped = $references | Group-Object -Property PackageId

$updateCount = 0
$failedUpdates = 0
foreach ($group in $grouped) {
    $packageId = $group.Name
    $owners = @($group.Group | ForEach-Object { "$($_.VersionFile) [$($_.CurrentVersion)]" })
    $currentVersions = @($group.Group | Select-Object -ExpandProperty CurrentVersion -Unique)

    try {
        $targetInfo = Get-TargetVersion -PackageId $packageId -BlockedPackageIds $BlockedPackages -VersionPrefixRules $AllowedVersionPrefixes
    }
    catch {
        Write-Host "[$packageId] ERROR: $_" -ForegroundColor Red
        continue
    }

    if (-not $targetInfo.Allowed) {
        Write-Host "[$packageId] current: $($currentVersions -join ', ')" -ForegroundColor Yellow
        Write-Host "  skipped: $($targetInfo.Reason)" -ForegroundColor Yellow
        continue
    }

    $targetVersion = $targetInfo.Version
    if ([string]::IsNullOrWhiteSpace($targetVersion)) {
        Write-Host "[$packageId] current: $($currentVersions -join ', ')" -ForegroundColor Yellow
        Write-Host '  skipped: unable to resolve a NuGet version' -ForegroundColor Yellow
        continue
    }

    $needsUpdate = $false
    foreach ($current in $currentVersions) {
        if ((Compare-Versions -v1 $current -v2 $targetVersion) -ne 0) {
            $needsUpdate = $true
        }
    }

    if (-not $needsUpdate) {
        Write-Host "[$packageId] current: $($currentVersions -join ', ') -> latest: $targetVersion (already up to date)" -ForegroundColor Green
        continue
    }

    Write-Host "[$packageId] current: $($currentVersions -join ', ') -> latest: $targetVersion" -ForegroundColor Cyan
    foreach ($owner in $owners) {
        Write-Host "  in $owner" -ForegroundColor DarkGray
    }

    if ($Update.IsPresent) {
        foreach ($reference in $group.Group) {
            if ((Compare-Versions -v1 $reference.CurrentVersion -v2 $targetVersion) -eq 0) {
                continue
            }
            try {
                Update-PackageVersion -ProjectFile $reference.VersionFile -PackageId $packageId -NewVersion $targetVersion
                Write-Host "  updated in $($reference.VersionFile)" -ForegroundColor Green
                $updateCount++
            }
            catch {
                Write-Host "  ERROR updating $($reference.VersionFile): $_" -ForegroundColor Red
                $failedUpdates++
            }
        }
    }
    else {
        Write-Host '  use -Update switch to apply this change' -ForegroundColor DarkGray
    }
}

Write-Host ''
if ($Update.IsPresent -and $updateCount -gt 0) {
    Write-Host "Updated $updateCount package reference(s)." -ForegroundColor Green
    if ($SkipRestore.IsPresent) {
        Write-Host "Restore skipped. Run 'dotnet restore $fullSolutionPath' to download new versions." -ForegroundColor Yellow
    }
    else {
        Write-Host ''
        Write-Host "Restoring NuGet packages for $fullSolutionPath..." -ForegroundColor Cyan
        & dotnet restore $fullSolutionPath
        if ($LASTEXITCODE -ne 0) {
            throw "dotnet restore failed with exit code $LASTEXITCODE"
        }
        Write-Host 'NuGet restore completed.' -ForegroundColor Green

        if (-not $SkipVulnerableCheck.IsPresent) {
            Write-Host ''
            Write-Host 'Re-checking for vulnerable packages after the update...' -ForegroundColor Cyan
            $vulnerableCount = Get-VulnerablePackageCount -SolutionFile $fullSolutionPath
            if ($vulnerableCount -gt 0) {
                Write-Host "VULNERABLE PACKAGES FOUND: $vulnerableCount (see listing above)" -ForegroundColor Red
            }
            else {
                Write-Host 'No vulnerable packages.' -ForegroundColor Green
            }
        }
    }
}

if ($vulnerableCount -gt 0 -or $failedUpdates -gt 0) {
    Write-Host 'Done with findings.' -ForegroundColor Red
    exit 1
}

Write-Host 'Done.' -ForegroundColor Green
exit 0
