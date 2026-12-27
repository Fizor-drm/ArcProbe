[CmdletBinding()]
param()

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$repoRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$solutionPath = Join-Path $repoRoot 'ArcProbe.sln'
$allowlistPath = Join-Path $PSScriptRoot 'allowed-licenses.json'
$pushedLocation = $false

function Get-DeclaredLicense {
    param(
        [Parameter(Mandatory = $true)]
        [string] $PackageId,

        [Parameter(Mandatory = $true)]
        [string] $Version
    )

    $normalizedId = $PackageId.ToLowerInvariant()
    $normalizedVersion = $Version.ToLowerInvariant()
    $packageDirectory = Join-Path (Join-Path $globalPackagesPath $normalizedId) $normalizedVersion
    $nuspecPath = Join-Path $packageDirectory ($normalizedId + '.nuspec')

    if (-not (Test-Path -LiteralPath $nuspecPath -PathType Leaf)) {
        $nuspec = Get-ChildItem -LiteralPath $packageDirectory -Filter '*.nuspec' -File -ErrorAction SilentlyContinue |
            Select-Object -First 1
        if ($null -eq $nuspec) {
            return 'UNKNOWN'
        }

        $nuspecPath = $nuspec.FullName
    }

    try {
        [xml] $document = Get-Content -Raw -LiteralPath $nuspecPath
        $metadata = $document.SelectSingleNode("//*[local-name()='metadata']")
        if ($null -eq $metadata) {
            return 'UNKNOWN'
        }

        $licenseNode = $metadata.SelectSingleNode("*[local-name()='license']")
        if ($null -ne $licenseNode) {
            $licenseType = $licenseNode.GetAttribute('type').Trim().ToLowerInvariant()
            $licenseValue = $licenseNode.InnerText.Trim()
            if (
                ($licenseType -eq 'expression' -or $licenseType -eq 'file') -and
                -not [string]::IsNullOrWhiteSpace($licenseValue)
            ) {
                return ($licenseType + ':' + $licenseValue)
            }

            return 'UNKNOWN'
        }

        $licenseUrlNode = $metadata.SelectSingleNode("*[local-name()='licenseUrl']")
        if (
            $null -ne $licenseUrlNode -and
            -not [string]::IsNullOrWhiteSpace($licenseUrlNode.InnerText)
        ) {
            return ('url:' + $licenseUrlNode.InnerText.Trim())
        }
    }
    catch {
        return 'UNKNOWN'
    }

    return 'UNKNOWN'
}

function Test-CopyleftLicense {
    param(
        [AllowNull()]
        [string] $Value
    )

    if ([string]::IsNullOrWhiteSpace($Value)) {
        return $false
    }

    return $Value -match '(?i)(?:^|[^A-Z0-9])(?:A|L)?GPL(?:[^A-Z0-9]|$)'
}

try {
    Push-Location $repoRoot
    $pushedLocation = $true

    if (-not (Test-Path -LiteralPath $solutionPath -PathType Leaf)) {
        throw "Solution not found at '$solutionPath'."
    }

    if (-not (Test-Path -LiteralPath $allowlistPath -PathType Leaf)) {
        throw "License allowlist not found at '$allowlistPath'."
    }

    Write-Host ("> dotnet restore $solutionPath --nologo")
    $restoreOutput = @(& dotnet restore $solutionPath --nologo 2>&1)
    $restoreExitCode = $LASTEXITCODE
    foreach ($line in $restoreOutput) {
        Write-Host ([string] $line)
    }

    if ($restoreExitCode -ne 0) {
        throw "Restore failed with exit code $restoreExitCode."
    }

    Write-Host '> dotnet list package --include-transitive'
    $listOutput = @(& dotnet list package --include-transitive 2>&1)
    $listExitCode = $LASTEXITCODE
    foreach ($line in $listOutput) {
        Write-Host ([string] $line)
    }

    if ($listExitCode -ne 0) {
        throw "dotnet list package failed with exit code $listExitCode."
    }

    $packages = @()
    $seenPackages = @{}
    foreach ($line in $listOutput) {
        if ($line.ToString() -match '^\s*>\s+(\S+)\s+(.+?)\s*$') {
            $packageId = $Matches[1]
            $versionTokens = $Matches[2].Trim() -split '\s+'
            $version = $versionTokens[$versionTokens.Count - 1]
            $packageKey = ($packageId + '|' + $version).ToLowerInvariant()
            if (-not $seenPackages.ContainsKey($packageKey)) {
                $seenPackages[$packageKey] = $true
                $packages += [pscustomobject] @{
                    Id = $packageId
                    Version = $version
                }
            }
        }
    }

    if ($packages.Count -eq 0) {
        throw 'No NuGet packages were found in the dotnet list package output.'
    }

    $configuration = Get-Content -Raw -LiteralPath $allowlistPath | ConvertFrom-Json
    $allowedLicenseSet = @{}
    foreach ($allowedLicense in @($configuration.allowedLicenses)) {
        if ([string]::IsNullOrWhiteSpace([string] $allowedLicense)) {
            throw 'allowedLicenses contains an empty entry.'
        }

        $allowedLicenseSet[([string] $allowedLicense).ToLowerInvariant()] = $true
    }

    $allowedPackages = @{}
    foreach ($package in @($configuration.packages)) {
        $id = [string] $package.id
        $license = [string] $package.license
        $declaredLicense = [string] $package.declaredLicense
        if (
            [string]::IsNullOrWhiteSpace($id) -or
            [string]::IsNullOrWhiteSpace($license) -or
            [string]::IsNullOrWhiteSpace($declaredLicense)
        ) {
            throw 'Each package allowlist entry requires id, license, and declaredLicense.'
        }

        $key = $id.ToLowerInvariant()
        if ($allowedPackages.ContainsKey($key)) {
            throw "Package '$id' appears more than once in allowed-licenses.json."
        }

        $allowedPackages[$key] = [pscustomobject] @{
            Id = $id
            License = $license
            DeclaredLicense = $declaredLicense
        }
    }

    $globalPackagesPath = $env:NUGET_PACKAGES
    if ([string]::IsNullOrWhiteSpace($globalPackagesPath)) {
        $userProfile = [Environment]::GetFolderPath([Environment+SpecialFolder]::UserProfile)
        $globalPackagesPath = Join-Path (Join-Path $userProfile '.nuget') 'packages'
    }
    $globalPackagesPath = [IO.Path]::GetFullPath($globalPackagesPath)

    $offenders = @()
    foreach ($package in ($packages | Sort-Object Id, Version)) {
        $actualDeclaration = Get-DeclaredLicense -PackageId $package.Id -Version $package.Version
        $allowedPackage = $null
        $packageKey = $package.Id.ToLowerInvariant()
        if ($allowedPackages.ContainsKey($packageKey)) {
            $allowedPackage = $allowedPackages[$packageKey]
        }

        $reasons = @()
        if (Test-CopyleftLicense -Value $actualDeclaration) {
            $reasons += 'declared license is in the disallowed GPL/AGPL family'
        }

        if ($null -eq $allowedPackage) {
            $reasons += 'package ID is not allowlisted'
        }
        else {
            if (
                (Test-CopyleftLicense -Value $allowedPackage.License) -or
                (Test-CopyleftLicense -Value $allowedPackage.DeclaredLicense)
            ) {
                $reasons += 'allowlist entry uses a disallowed GPL/AGPL license'
            }

            if (-not $allowedLicenseSet.ContainsKey($allowedPackage.License.ToLowerInvariant())) {
                $reasons += 'allowlist license is not in allowedLicenses'
            }

            if ($actualDeclaration -eq 'UNKNOWN') {
                $reasons += 'declared license is unknown'
            }
            elseif ($actualDeclaration -cne $allowedPackage.DeclaredLicense) {
                $reasons += ('declared license differs from allowlist value ' + $allowedPackage.DeclaredLicense)
            }
        }

        if ($reasons.Count -gt 0) {
            $offenders += [pscustomobject] @{
                Id = $package.Id
                Version = $package.Version
                License = $actualDeclaration
                Reason = ($reasons -join '; ')
            }
        }
    }

    if ($offenders.Count -gt 0) {
        foreach ($offender in $offenders) {
            Write-Host ('FAIL: {0} {1} | declared license: {2} | {3}' -f
                $offender.Id,
                $offender.Version,
                $offender.License,
                $offender.Reason)
        }

        exit 1
    }

    Write-Host ('PASS: {0} package/version entries across {1} package IDs have allowlisted declared licenses.' -f
        $packages.Count,
        ($packages.Id | Sort-Object -Unique).Count)
}
catch {
    [Console]::Error.WriteLine('FAIL: ' + $_.Exception.Message)
    exit 1
}
finally {
    if ($pushedLocation) {
        Pop-Location
    }
}
