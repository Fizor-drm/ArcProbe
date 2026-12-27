[CmdletBinding()]
param(
    [switch] $SelfTest
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$repoRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$solutionPath = Join-Path $repoRoot 'ArcProbe.sln'
$allowlistPath = Join-Path $PSScriptRoot 'allowed-licenses.json'

$approvedLicenseLookup = @{
    'mit' = 'MIT'
    'apache-2.0' = 'Apache-2.0'
    'bsd-2-clause' = 'BSD-2-Clause'
    'bsd-3-clause' = 'BSD-3-Clause'
    'isc' = 'ISC'
}

$recognizedDeclaredLicenseClassifications = @{
    'file:LICENSE_MIT.txt' = 'MIT'
    'url:https://github.com/dotnet/corefx/blob/master/LICENSE.TXT' = 'MIT'
    'url:https://raw.githubusercontent.com/xunit/xunit/master/license.txt' = 'Apache-2.0'
}

function Get-ProjectDirectories {
    param(
        [Parameter(Mandatory = $true)]
        [string] $RepositoryRoot
    )

    $directories = @()
    foreach ($scopeName in @('src', 'tests')) {
        $scopePath = Join-Path $RepositoryRoot $scopeName
        if (-not (Test-Path -LiteralPath $scopePath -PathType Container)) {
            continue
        }

        $projectFiles = @(Get-ChildItem -LiteralPath $scopePath -Recurse -File -Filter '*.csproj')
        foreach ($projectFile in $projectFiles) {
            $directories += $projectFile.Directory.FullName
        }
    }

    return @($directories | Sort-Object -Unique)
}

function Test-IsReparsePoint {
    param(
        [AllowNull()]
        [object] $Item
    )

    if ($null -eq $Item) {
        return $false
    }

    $attributeProperty = $Item.PSObject.Properties['Attributes']
    if ($null -eq $attributeProperty -or $null -eq $attributeProperty.Value) {
        return $false
    }

    $attributes = [IO.FileAttributes] $attributeProperty.Value
    return (($attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0)
}

function Assert-NotReparsePoint {
    param(
        [Parameter(Mandatory = $true)]
        [object] $Item
    )

    if (Test-IsReparsePoint -Item $Item) {
        throw "Refusing to follow or modify reparse point '$($Item.FullName)'."
    }
}

function Assert-PathInsideRepository {
    param(
        [Parameter(Mandatory = $true)]
        [string] $Path,

        [Parameter(Mandatory = $true)]
        [string] $RepositoryRoot
    )

    $repositoryPath = [IO.Path]::GetFullPath($RepositoryRoot).TrimEnd(
        [IO.Path]::DirectorySeparatorChar,
        [IO.Path]::AltDirectorySeparatorChar)
    $workspacePrefix = $repositoryPath + [IO.Path]::DirectorySeparatorChar
    $resolvedPath = [IO.Path]::GetFullPath($Path)
    if (-not $resolvedPath.StartsWith($workspacePrefix, [StringComparison]::OrdinalIgnoreCase)) {
        throw "Refusing to clean generated path outside the repository: $resolvedPath"
    }

    $repositoryItem = Get-Item -LiteralPath $repositoryPath -Force
    Assert-NotReparsePoint -Item $repositoryItem

    $relativePath = $resolvedPath.Substring($workspacePrefix.Length)
    $segments = $relativePath.Split(
        [char[]] @([IO.Path]::DirectorySeparatorChar, [IO.Path]::AltDirectorySeparatorChar),
        [StringSplitOptions]::RemoveEmptyEntries)
    $currentPath = $repositoryPath
    foreach ($segment in $segments) {
        $currentPath = Join-Path $currentPath $segment
        $currentItem = Get-Item -LiteralPath $currentPath -Force -ErrorAction SilentlyContinue
        if ($null -eq $currentItem) {
            break
        }

        Assert-NotReparsePoint -Item $currentItem
    }
}

function Get-NoReparseTreeEntries {
    param(
        [Parameter(Mandatory = $true)]
        [string] $Path
    )

    $rootItem = Get-Item -LiteralPath $Path -Force -ErrorAction SilentlyContinue
    if ($null -eq $rootItem) {
        return @()
    }

    Assert-NotReparsePoint -Item $rootItem
    if (-not $rootItem.PSIsContainer) {
        return @($rootItem)
    }

    $entries = @()
    $pending = New-Object 'System.Collections.Generic.Stack[System.IO.DirectoryInfo]'
    $pending.Push([IO.DirectoryInfo] $rootItem)
    while ($pending.Count -gt 0) {
        $directory = $pending.Pop()
        Assert-NotReparsePoint -Item $directory
        foreach ($child in @(Get-ChildItem -LiteralPath $directory.FullName -Force)) {
            Assert-NotReparsePoint -Item $child
            $entries += $child
            if ($child.PSIsContainer) {
                $pending.Push([IO.DirectoryInfo] $child)
            }
        }
    }

    return @($entries)
}

function Assert-TreeContainsNoReparsePoints {
    param(
        [Parameter(Mandatory = $true)]
        [string] $Path
    )

    $null = @(Get-NoReparseTreeEntries -Path $Path)
}

function Copy-DirectoryTree {
    param(
        [Parameter(Mandatory = $true)]
        [string] $Source,

        [Parameter(Mandatory = $true)]
        [string] $Destination
    )

    $sourceItem = Get-Item -LiteralPath $Source -Force
    Assert-NotReparsePoint -Item $sourceItem
    if (-not $sourceItem.PSIsContainer) {
        throw "Cannot copy non-directory source '$Source' as a directory tree."
    }

    $sourcePath = [IO.Path]::GetFullPath($sourceItem.FullName).TrimEnd(
        [IO.Path]::DirectorySeparatorChar,
        [IO.Path]::AltDirectorySeparatorChar)
    $destinationPath = [IO.Path]::GetFullPath($Destination)
    $destinationItem = Get-Item -LiteralPath $destinationPath -Force -ErrorAction SilentlyContinue
    if ($null -ne $destinationItem) {
        Assert-NotReparsePoint -Item $destinationItem
        if (-not $destinationItem.PSIsContainer) {
            throw "Cannot copy a directory tree onto file '$destinationPath'."
        }
    }

    $sourcePrefix = $sourcePath + [IO.Path]::DirectorySeparatorChar
    [IO.Directory]::CreateDirectory($destinationPath) | Out-Null
    $pending = New-Object 'System.Collections.Generic.Stack[System.Object]'
    $pending.Push([pscustomobject] @{
        Source = [IO.DirectoryInfo] $sourceItem
        Destination = $destinationPath
    })

    while ($pending.Count -gt 0) {
        $current = $pending.Pop()
        foreach ($child in @(Get-ChildItem -LiteralPath $current.Source.FullName -Force)) {
            Assert-NotReparsePoint -Item $child
            $relativePath = $child.FullName.Substring($sourcePrefix.Length)
            $destinationChild = Join-Path $destinationPath $relativePath
            if ($child.PSIsContainer) {
                [IO.Directory]::CreateDirectory($destinationChild) | Out-Null
                $pending.Push([pscustomobject] @{
                    Source = [IO.DirectoryInfo] $child
                    Destination = $destinationChild
                })
            }
            else {
                [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($destinationChild)) | Out-Null
                [IO.File]::Copy($child.FullName, $destinationChild, $true)
            }
        }
    }
}

function Remove-PathTree {
    param(
        [Parameter(Mandatory = $true)]
        [string] $Path
    )

    $rootItem = Get-Item -LiteralPath $Path -Force -ErrorAction SilentlyContinue
    if ($null -eq $rootItem) {
        return
    }

    Assert-NotReparsePoint -Item $rootItem
    if (-not $rootItem.PSIsContainer) {
        if ($rootItem.IsReadOnly) {
            $rootItem.IsReadOnly = $false
        }

        [IO.File]::Delete($rootItem.FullName)
        return
    }

    $entries = @(Get-NoReparseTreeEntries -Path $rootItem.FullName)
    foreach ($file in @($entries | Where-Object { -not $_.PSIsContainer })) {
        $currentFile = Get-Item -LiteralPath $file.FullName -Force
        Assert-NotReparsePoint -Item $currentFile
        if ($currentFile.IsReadOnly) {
            $currentFile.IsReadOnly = $false
        }

        [IO.File]::Delete($currentFile.FullName)
    }

    $directories = @($entries |
        Where-Object { $_.PSIsContainer } |
        Sort-Object { $_.FullName.Length } -Descending)
    foreach ($directory in $directories) {
        $currentDirectory = Get-Item -LiteralPath $directory.FullName -Force
        Assert-NotReparsePoint -Item $currentDirectory
        [IO.Directory]::Delete($currentDirectory.FullName, $false)
    }

    $currentRoot = Get-Item -LiteralPath $rootItem.FullName -Force
    Assert-NotReparsePoint -Item $currentRoot
    [IO.Directory]::Delete($currentRoot.FullName, $false)
}

function Get-ArtifactSnapshot {
    param(
        [Parameter(Mandatory = $true)]
        [string] $RepositoryRoot
    )

    $projectDirectories = @(Get-ProjectDirectories -RepositoryRoot $RepositoryRoot)
    $rootStates = @()
    foreach ($projectDirectory in $projectDirectories) {
        foreach ($rootName in @('bin', 'obj', 'TestResults')) {
            $rootPath = [IO.Path]::GetFullPath((Join-Path $projectDirectory $rootName))
            Assert-PathInsideRepository -Path $rootPath -RepositoryRoot $RepositoryRoot
            $state = [pscustomobject] @{
                Path = $rootPath
                Kind = 'Absent'
                BackupPath = $null
            }

            $item = Get-Item -LiteralPath $rootPath -Force -ErrorAction SilentlyContinue
            if ($null -ne $item) {
                Assert-NotReparsePoint -Item $item
                if ($item.PSIsContainer) {
                    Assert-TreeContainsNoReparsePoints -Path $rootPath
                    $state.Kind = 'Directory'
                }
                else {
                    $state.Kind = 'File'
                }
            }

            $rootStates += $state
        }
    }

    $backupRoot = Join-Path ([IO.Path]::GetTempPath()) (
        'arcprobe-artifact-backup-' + [Guid]::NewGuid().ToString('N'))
    [IO.Directory]::CreateDirectory($backupRoot) | Out-Null
    try {
        foreach ($state in @($rootStates)) {
            if ($state.Kind -eq 'Absent') {
                continue
            }

            $backupPath = Join-Path $backupRoot ('root-' + [Array]::IndexOf($rootStates, $state))
            if ($state.Kind -eq 'Directory') {
                Copy-DirectoryTree -Source $state.Path -Destination $backupPath
            }
            else {
                [IO.File]::Copy($state.Path, $backupPath, $true)
            }

            $state.BackupPath = $backupPath
        }
    }
    catch {
        Remove-PathTree -Path $backupRoot
        throw
    }

    return [pscustomobject] @{
        RepositoryRoot = [IO.Path]::GetFullPath($RepositoryRoot)
        BackupRoot = $backupRoot
        RootStates = $rootStates
    }
}

function Remove-GeneratedArtifacts {
    param(
        [Parameter(Mandatory = $true)]
        [pscustomobject] $Snapshot
    )

    $preflightErrors = @()
    foreach ($rootState in @($Snapshot.RootStates)) {
        try {
            Assert-PathInsideRepository -Path $rootState.Path -RepositoryRoot $Snapshot.RepositoryRoot
            $currentItem = Get-Item -LiteralPath $rootState.Path -Force -ErrorAction SilentlyContinue
            if ($null -ne $currentItem) {
                Assert-TreeContainsNoReparsePoints -Path $rootState.Path
            }
        }
        catch {
            $preflightErrors += ($rootState.Path + ': ' + $_.Exception.Message)
        }
    }

    if ($preflightErrors.Count -gt 0) {
        throw ('Artifact cleanup refused because a repository path contains a reparse point; no repository paths were modified. Backup retained at ' +
            $Snapshot.BackupRoot + '. ' + ($preflightErrors -join ' | '))
    }

    $errors = @()
    foreach ($rootState in @($Snapshot.RootStates)) {
        try {
            Assert-PathInsideRepository -Path $rootState.Path -RepositoryRoot $Snapshot.RepositoryRoot
            Remove-PathTree -Path $rootState.Path

            if ($rootState.Kind -eq 'Directory') {
                Copy-DirectoryTree -Source $rootState.BackupPath -Destination $rootState.Path
            }
            elseif ($rootState.Kind -eq 'File') {
                [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($rootState.Path)) | Out-Null
                [IO.File]::Copy($rootState.BackupPath, $rootState.Path, $true)
            }
        }
        catch {
            $errors += ($rootState.Path + ': ' + $_.Exception.Message)
        }
    }

    if ($errors.Count -gt 0) {
        throw ('Artifact restoration failed; backup retained at ' + $Snapshot.BackupRoot + '. ' +
            ($errors -join ' | '))
    }

    Remove-PathTree -Path $Snapshot.BackupRoot
}

function Invoke-ArtifactCleanupSelfTest {
    $temporaryRoot = Join-Path ([IO.Path]::GetTempPath()) (
        'arcprobe-artifact-selftest-' + [Guid]::NewGuid().ToString('N'))
    $sourceProject = Join-Path $temporaryRoot 'src/ProjectA'
    $testProject = Join-Path $temporaryRoot 'tests/ProjectB'
    $createdJunctions = @()

    try {
        $syntheticReparse = [pscustomobject] @{
            FullName = 'synthetic://reparse-point'
            Attributes = [IO.FileAttributes]::ReparsePoint
        }
        $syntheticRejected = $false
        try {
            Assert-NotReparsePoint -Item $syntheticReparse
        }
        catch {
            if ($_.Exception.Message -match 'reparse point') {
                $syntheticRejected = $true
            }
        }

        if (-not $syntheticRejected) {
            throw 'Artifact safety self-test accepted a synthetic reparse point.'
        }

        [IO.Directory]::CreateDirectory($sourceProject) | Out-Null
        [IO.Directory]::CreateDirectory($testProject) | Out-Null
        [IO.File]::WriteAllText((Join-Path $sourceProject 'ProjectA.csproj'), '<Project />')
        [IO.File]::WriteAllText((Join-Path $testProject 'ProjectB.csproj'), '<Project />')

        $existingObj = Join-Path $sourceProject 'obj'
        $existingEmptyDirectory = Join-Path $existingObj 'empty-user-directory'
        $existingResults = Join-Path $testProject 'TestResults/existing'
        [IO.Directory]::CreateDirectory($existingEmptyDirectory) | Out-Null
        [IO.Directory]::CreateDirectory($existingResults) | Out-Null
        $existingObjMarker = Join-Path $existingObj 'keep.txt'
        $existingResultsMarker = Join-Path $existingResults 'keep.txt'
        [IO.File]::WriteAllText($existingObjMarker, 'original')
        [IO.File]::WriteAllText($existingResultsMarker, 'original')

        $snapshot = Get-ArtifactSnapshot -RepositoryRoot $temporaryRoot

        $generatedObjTree = Join-Path $existingObj 'Release/net8.0'
        $generatedResult = Join-Path $existingResults 'coverage.cobertura.xml'
        $newBin = Join-Path $sourceProject 'bin'
        $newObj = Join-Path $testProject 'obj'
        $newResults = Join-Path $testProject 'TestResults/new-run'
        [IO.Directory]::CreateDirectory($generatedObjTree) | Out-Null
        [IO.Directory]::CreateDirectory($newBin) | Out-Null
        [IO.Directory]::CreateDirectory($newObj) | Out-Null
        [IO.Directory]::CreateDirectory($newResults) | Out-Null
        [IO.File]::WriteAllText((Join-Path $generatedObjTree 'generated.dll'), 'generated')
        [IO.File]::WriteAllText($generatedResult, '<coverage />')
        [IO.File]::WriteAllText($existingObjMarker, 'changed by build')
        [IO.File]::WriteAllText($existingResultsMarker, 'changed by test')
        [IO.File]::WriteAllText((Join-Path $newBin 'generated.dll'), 'generated')
        [IO.File]::WriteAllText((Join-Path $newObj 'generated.assets.json'), '{}')
        [IO.File]::WriteAllText((Join-Path $newResults 'coverage.cobertura.xml'), '<coverage />')

        Remove-GeneratedArtifacts -Snapshot $snapshot

        if (
            (Test-Path -LiteralPath $generatedObjTree) -or
            (Test-Path -LiteralPath $generatedResult) -or
            (Test-Path -LiteralPath $newBin) -or
            (Test-Path -LiteralPath $newObj) -or
            (Test-Path -LiteralPath $newResults)
        ) {
            throw 'Artifact cleanup self-test left a newly generated descendant behind.'
        }

        if (
            (-not (Test-Path -LiteralPath $existingEmptyDirectory -PathType Container)) -or
            ([IO.File]::ReadAllText($existingObjMarker) -cne 'original') -or
            ([IO.File]::ReadAllText($existingResultsMarker) -cne 'original')
        ) {
            throw 'Artifact cleanup self-test did not restore the pre-existing artifact state.'
        }

        $junctionTarget = Join-Path $temporaryRoot 'junction-target'
        [IO.Directory]::CreateDirectory($junctionTarget) | Out-Null
        $targetMarker = Join-Path $junctionTarget 'target-marker.txt'
        [IO.File]::WriteAllText($targetMarker, 'target content')

        $rootJunction = Join-Path $sourceProject 'obj'
        Remove-PathTree -Path $rootJunction
        $junctionAvailable = $false
        try {
            $created = New-Item -ItemType Junction -Path $rootJunction -Target $junctionTarget -ErrorAction Stop
            $junctionAvailable = Test-IsReparsePoint -Item $created
        }
        catch {
            $junctionAvailable = $false
        }

        if ($junctionAvailable) {
            $createdJunctions += $rootJunction
            try {
                $rootRejected = $false
                try {
                    $null = Get-ArtifactSnapshot -RepositoryRoot $temporaryRoot
                }
                catch {
                    if ($_.Exception.Message -match 'reparse point') {
                        $rootRejected = $true
                    }
                }

                if (-not $rootRejected -or [IO.File]::ReadAllText($targetMarker) -cne 'target content') {
                    throw 'Artifact safety self-test did not reject a pre-existing reparse-point root safely.'
                }
            }
            finally {
                if (Test-Path -LiteralPath $rootJunction) {
                    $currentRootJunction = Get-Item -LiteralPath $rootJunction -Force
                    if (-not (Test-IsReparsePoint -Item $currentRootJunction)) {
                        throw 'Artifact safety self-test replaced the pre-existing root reparse point.'
                    }

                    [IO.Directory]::Delete($rootJunction, $false)
                }
            }
        }

        if ($junctionAvailable) {
            $descendantRoot = Join-Path $testProject 'TestResults'
            $descendantJunction = Join-Path $descendantRoot 'linked-target'
            $descendantJunctionAvailable = $false
            try {
                $created = New-Item -ItemType Junction -Path $descendantJunction -Target $junctionTarget -ErrorAction Stop
                $descendantJunctionAvailable = Test-IsReparsePoint -Item $created
            }
            catch {
                $descendantJunctionAvailable = $false
            }

            if ($descendantJunctionAvailable) {
                $createdJunctions += $descendantJunction
                try {
                    foreach ($operation in @('snapshot', 'copy', 'remove')) {
                        $rejected = $false
                        try {
                            if ($operation -eq 'snapshot') {
                                $null = Get-ArtifactSnapshot -RepositoryRoot $temporaryRoot
                            }
                            elseif ($operation -eq 'copy') {
                                $copyDestination = Join-Path $temporaryRoot 'blocked-copy'
                                Copy-DirectoryTree -Source $descendantRoot -Destination $copyDestination
                            }
                            else {
                                Remove-PathTree -Path $descendantRoot
                            }
                        }
                        catch {
                            if ($_.Exception.Message -match 'reparse point') {
                                $rejected = $true
                            }
                        }

                        if (
                            (-not $rejected) -or
                            ([IO.File]::ReadAllText($targetMarker) -cne 'target content') -or
                            (-not (Test-Path -LiteralPath $existingResultsMarker -PathType Leaf))
                        ) {
                            throw "Artifact safety self-test failed to reject the $operation operation without changing the junction target or sibling files."
                        }
                    }

                    $remainingLink = Get-Item -LiteralPath $descendantJunction -Force
                    if (-not (Test-IsReparsePoint -Item $remainingLink)) {
                        throw 'Artifact safety self-test removed the reparse point instead of failing closed.'
                    }
                }
                finally {
                    if (Test-Path -LiteralPath $descendantJunction) {
                        $currentDescendantJunction = Get-Item -LiteralPath $descendantJunction -Force
                        if (-not (Test-IsReparsePoint -Item $currentDescendantJunction)) {
                            throw 'Artifact safety self-test replaced the descendant reparse point.'
                        }

                        [IO.Directory]::Delete($descendantJunction, $false)
                    }
                }

                $restoreRoot = Join-Path $testProject 'obj'
                Remove-PathTree -Path $restoreRoot
                [IO.Directory]::CreateDirectory($restoreRoot) | Out-Null
                [IO.File]::WriteAllText((Join-Path $restoreRoot 'restore-marker.txt'), 'restore')
                $restoreSnapshot = Get-ArtifactSnapshot -RepositoryRoot $temporaryRoot
                Remove-PathTree -Path $restoreRoot
                $restoreJunction = $null
                try {
                    $restoreJunction = New-Item -ItemType Junction -Path $restoreRoot -Target $junctionTarget -ErrorAction Stop
                    if (-not (Test-IsReparsePoint -Item $restoreJunction)) {
                        throw 'Restoration safety self-test did not create a reparse-point root.'
                    }

                    $createdJunctions += $restoreRoot
                    $restoreRejected = $false
                    try {
                        Remove-GeneratedArtifacts -Snapshot $restoreSnapshot
                    }
                    catch {
                        if ($_.Exception.Message -match 'reparse point') {
                            $restoreRejected = $true
                        }
                    }

                    $currentRestoreJunction = Get-Item -LiteralPath $restoreRoot -Force
                    if (
                        (-not $restoreRejected) -or
                        (-not (Test-IsReparsePoint -Item $currentRestoreJunction)) -or
                        ([IO.File]::ReadAllText($targetMarker) -cne 'target content')
                    ) {
                        throw 'Artifact restoration self-test failed to reject a reparse point without changing its target.'
                    }
                }
                finally {
                    if (Test-Path -LiteralPath $restoreRoot) {
                        $currentRestoreJunction = Get-Item -LiteralPath $restoreRoot -Force
                        if (Test-IsReparsePoint -Item $currentRestoreJunction) {
                            [IO.Directory]::Delete($restoreRoot, $false)
                        }
                    }

                    if (Test-Path -LiteralPath $restoreSnapshot.BackupRoot) {
                        Remove-PathTree -Path $restoreSnapshot.BackupRoot
                    }
                }
            }
        }    }
    finally {
        foreach ($junctionPath in @($createdJunctions | Sort-Object -Unique)) {
            if (Test-Path -LiteralPath $junctionPath) {
                $junctionItem = Get-Item -LiteralPath $junctionPath -Force
                if (Test-IsReparsePoint -Item $junctionItem) {
                    [IO.Directory]::Delete($junctionPath, $false)
                }
            }
        }

        Remove-PathTree -Path $temporaryRoot
    }
}

function Test-CopyleftLicense {
    param(
        [AllowNull()]
        [string] $Value
    )

    if ([string]::IsNullOrWhiteSpace($Value)) {
        return $false
    }

    return $Value -match '(?i)(?<![A-Z0-9])(?:A|L)?GPL(?:v?\d|$|[^A-Z0-9])'
}

function Assert-AllowedLicenseConfiguration {
    param(
        [Parameter(Mandatory = $true)]
        [object[]] $AllowedLicenses
    )

    $configured = @($AllowedLicenses | ForEach-Object { [string] $_ })
    if ($configured.Count -ne $approvedLicenseLookup.Count) {
        throw 'allowedLicenses must contain exactly the five approved license classifications.'
    }

    $seen = @{}
    foreach ($license in $configured) {
        if ([string]::IsNullOrWhiteSpace($license)) {
            throw 'allowedLicenses contains an empty entry.'
        }

        $key = $license.ToLowerInvariant()
        if (-not $approvedLicenseLookup.ContainsKey($key)) {
            throw "allowedLicenses contains the unapproved classification '$license'."
        }

        if ($seen.ContainsKey($key)) {
            throw "allowedLicenses contains the duplicate classification '$license'."
        }

        $seen[$key] = $true
    }

    foreach ($approvedKey in @($approvedLicenseLookup.Keys)) {
        if (-not $seen.ContainsKey($approvedKey)) {
            throw "allowedLicenses is missing the approved classification '$($approvedLicenseLookup[$approvedKey])'."
        }
    }
}

function Get-DeclaredLicenseClassification {
    param(
        [Parameter(Mandatory = $true)]
        [string] $DeclaredLicense
    )

    if ($DeclaredLicense.StartsWith('expression:', [StringComparison]::OrdinalIgnoreCase)) {
        $expression = $DeclaredLicense.Substring('expression:'.Length).Trim()
        if ([string]::IsNullOrWhiteSpace($expression)) {
            return 'UNKNOWN'
        }

        $expressionKey = $expression.ToLowerInvariant()
        if ($approvedLicenseLookup.ContainsKey($expressionKey)) {
            return $approvedLicenseLookup[$expressionKey]
        }

        return $expression
    }

    if ($recognizedDeclaredLicenseClassifications.ContainsKey($DeclaredLicense)) {
        return $recognizedDeclaredLicenseClassifications[$DeclaredLicense]
    }

    return 'UNKNOWN'
}

function Get-PackageAuditReasons {
    param(
        [Parameter(Mandatory = $true)]
        [string] $ActualDeclaration,

        [AllowNull()]
        [object] $AllowedPackage
    )

    $reasons = @()
    $actualClassification = Get-DeclaredLicenseClassification -DeclaredLicense $ActualDeclaration

    if (Test-CopyleftLicense -Value $ActualDeclaration) {
        $reasons += 'declared license is in the disallowed GPL/AGPL/LGPL family'
    }

    if ($actualClassification -eq 'UNKNOWN') {
        $reasons += 'actual license classification is unknown'
    }
    elseif (-not $approvedLicenseLookup.ContainsKey($actualClassification.ToLowerInvariant())) {
        $reasons += "actual license classification '$actualClassification' is not approved"
    }

    if ($null -eq $AllowedPackage) {
        $reasons += 'package ID is not allowlisted'
        return @($reasons)
    }

    if (
        (Test-CopyleftLicense -Value $AllowedPackage.License) -or
        (Test-CopyleftLicense -Value $AllowedPackage.DeclaredLicense)
    ) {
        $reasons += 'allowlist entry uses a disallowed GPL/AGPL/LGPL license'
    }

    if (-not $approvedLicenseLookup.ContainsKey($AllowedPackage.License.ToLowerInvariant())) {
        $reasons += 'allowlist classification is not one of the five approved licenses'
    }

    if ($ActualDeclaration -cne $AllowedPackage.DeclaredLicense) {
        $reasons += ('declared license differs from allowlist value ' + $AllowedPackage.DeclaredLicense)
    }

    if (
        ($actualClassification -ne 'UNKNOWN') -and
        ($actualClassification -cne $AllowedPackage.License)
    ) {
        $reasons += (
            "actual license classification '$actualClassification' differs from allowlist classification '" +
            $AllowedPackage.License + "'")
    }

    return @($reasons)
}

function Convert-PackageListOutput {
    param(
        [Parameter(Mandatory = $true)]
        [AllowEmptyCollection()]
        [AllowEmptyString()]
        [string[]] $Lines
    )

    $packages = @()
    $seenPackages = @{}
    foreach ($line in $Lines) {
        $trimmed = ([string] $line).Trim()
        if (-not $trimmed.StartsWith('>')) {
            continue
        }

        if ($trimmed -notmatch '^>\s+([^\s]+)\s+(.+)$') {
            throw "Unparsed package/dependency row: '$trimmed'"
        }

        $packageId = $Matches[1]
        $versionTokens = $Matches[2].Trim() -split '\s+'
        $version = $versionTokens[$versionTokens.Count - 1]
        $validPackageId = $packageId -match '^[A-Za-z0-9][A-Za-z0-9_.-]*$'
        $validVersion = $version -match '^[0-9]+(?:\.[0-9]+){1,3}(?:-[0-9A-Za-z.-]+)?(?:\+[0-9A-Za-z.-]+)?$'
        if (-not $validPackageId -or -not $validVersion) {
            throw "Unparsed package/dependency row: '$trimmed'"
        }

        $packageKey = ($packageId + '|' + $version).ToLowerInvariant()
        if (-not $seenPackages.ContainsKey($packageKey)) {
            $seenPackages[$packageKey] = $true
            $packages += [pscustomobject] @{
                Id = $packageId
                Version = $version
            }
        }
    }

    if ($packages.Count -eq 0) {
        throw 'No NuGet packages were found in the dotnet list package output.'
    }

    return @($packages)
}

function Get-DeclaredLicense {
    param(
        [Parameter(Mandatory = $true)]
        [string] $PackageId,

        [Parameter(Mandatory = $true)]
        [string] $Version,

        [Parameter(Mandatory = $true)]
        [string] $GlobalPackagesPath
    )

    $normalizedId = $PackageId.ToLowerInvariant()
    $normalizedVersion = $Version.ToLowerInvariant()
    $packageDirectory = Join-Path (Join-Path $GlobalPackagesPath $normalizedId) $normalizedVersion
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

function Invoke-LicenseAuditSelfTests {
    $singlePackage = @(Convert-PackageListOutput -Lines @('   > Only.One 1.2.3'))
    if ($singlePackage.Count -ne 1) {
        throw 'License audit self-test did not preserve a one-package result as an array.'
    }

    $failedClosed = $false
    try {
        $null = @(Convert-PackageListOutput -Lines @(
            '   > Valid.One 1.2.3',
            '   > Valid.Two 2.3.4',
            '   > Unparsed.Package'))
    }
    catch {
        if ($_.Exception.Message -match 'Unparsed package/dependency row') {
            $failedClosed = $true
        }
    }

    if (-not $failedClosed) {
        throw 'License audit self-test accepted a package list with an unparsed row.'
    }

    foreach ($variant in @('GPLv3', 'AGPLv3', 'LGPLv3', 'GPL-3.0-only', 'AGPL-3.0')) {
        if (-not (Test-CopyleftLicense -Value $variant)) {
            throw "License audit self-test did not reject '$variant'."
        }

        $copyleftAllowlist = [pscustomobject] @{
            License = 'MIT'
            DeclaredLicense = ('expression:' + $variant)
        }
        $copyleftArguments = @{
            ActualDeclaration = ('expression:' + $variant)
            AllowedPackage = $copyleftAllowlist
        }
        $copyleftReasons = @(Get-PackageAuditReasons @copyleftArguments)
        if (($copyleftReasons -join '; ') -notmatch 'disallowed GPL/AGPL/LGPL family') {
            throw "License audit self-test did not report '$variant' as a disallowed declaration."
        }
    }

    $mismatchedAllowlist = [pscustomobject] @{
        License = 'MIT'
        DeclaredLicense = 'expression:BSD-4-Clause'
    }
    $mismatchArguments = @{
        ActualDeclaration = 'expression:BSD-4-Clause'
        AllowedPackage = $mismatchedAllowlist
    }
    $mismatchReasons = @(Get-PackageAuditReasons @mismatchArguments)
    $mismatchText = $mismatchReasons -join '; '
    if (
        ($mismatchText -notmatch 'BSD-4-Clause.*is not approved') -or
        ($mismatchText -notmatch 'differs from allowlist classification')
    ) {
        throw 'License audit self-test accepted a mismatched actual license classification.'
    }

    $widenedPolicyRejected = $false
    try {
        Assert-AllowedLicenseConfiguration -AllowedLicenses @(
            'MIT',
            'Apache-2.0',
            'BSD-2-Clause',
            'BSD-3-Clause',
            'ISC',
            'Zlib')
    }
    catch {
        if ($_.Exception.Message -match 'exactly the five approved') {
            $widenedPolicyRejected = $true
        }
    }

    if (-not $widenedPolicyRejected) {
        throw 'License audit self-test allowed allowedLicenses to authorize a sixth classification.'
    }
}

if ($SelfTest) {
    try {
        Invoke-ArtifactCleanupSelfTest
        Invoke-LicenseAuditSelfTests
        Write-Host 'PASS: license audit self-tests preserved one-package counts, restored pre-existing artifact trees, rejected synthetic and available real reparse points, unparsed rows, GPL/AGPL/LGPL variants, classification mismatches, policy widening, and generated artifact leaks.'
        exit 0
    }
    catch {
        [Console]::Error.WriteLine('FAIL: ' + $_.Exception.Message)
        exit 1
    }
}

$artifactSnapshot = $null
$pushedLocation = $false
$exitCode = 0
$successMessage = ''

try {
    Push-Location $repoRoot
    $pushedLocation = $true

    if (-not (Test-Path -LiteralPath $solutionPath -PathType Leaf)) {
        throw "Solution not found at '$solutionPath'."
    }

    if (-not (Test-Path -LiteralPath $allowlistPath -PathType Leaf)) {
        throw "License allowlist not found at '$allowlistPath'."
    }

    Invoke-ArtifactCleanupSelfTest
    Invoke-LicenseAuditSelfTests
    $artifactSnapshot = Get-ArtifactSnapshot -RepositoryRoot $repoRoot

    Write-Host ("> dotnet restore $solutionPath --nologo")
    $restoreOutput = @(& dotnet restore $solutionPath --nologo 2>&1)
    $restoreExitCode = $LASTEXITCODE
    foreach ($line in $restoreOutput) {
        Write-Host ([string] $line)
    }

    if ($restoreExitCode -ne 0) {
        throw "Restore failed with exit code $restoreExitCode."
    }

    Write-Host ("> dotnet list $solutionPath package --include-transitive")
    $listOutput = @(& dotnet list $solutionPath package --include-transitive 2>&1)
    $listExitCode = $LASTEXITCODE
    foreach ($line in $listOutput) {
        Write-Host ([string] $line)
    }

    if ($listExitCode -ne 0) {
        throw "dotnet list package failed with exit code $listExitCode."
    }

    $listLines = @($listOutput | ForEach-Object { $_.ToString() })
    $packages = @(Convert-PackageListOutput -Lines $listLines)

    $configuration = Get-Content -Raw -LiteralPath $allowlistPath | ConvertFrom-Json
    $configuredAllowedLicenses = @($configuration.allowedLicenses)
    Assert-AllowedLicenseConfiguration -AllowedLicenses $configuredAllowedLicenses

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
    foreach ($package in @($packages | Sort-Object Id, Version)) {
        $declaredLicenseArguments = @{
            PackageId = $package.Id
            Version = $package.Version
            GlobalPackagesPath = $globalPackagesPath
        }
        $actualDeclaration = Get-DeclaredLicense @declaredLicenseArguments
        $allowedPackage = $null
        $packageKey = $package.Id.ToLowerInvariant()
        if ($allowedPackages.ContainsKey($packageKey)) {
            $allowedPackage = $allowedPackages[$packageKey]
        }

        $reasonArguments = @{
            ActualDeclaration = $actualDeclaration
            AllowedPackage = $allowedPackage
        }
        $reasons = @(Get-PackageAuditReasons @reasonArguments)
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
        foreach ($offender in @($offenders)) {
            Write-Host ('FAIL: {0} {1} | declared license: {2} | {3}' -f
                $offender.Id,
                $offender.Version,
                $offender.License,
                $offender.Reason)
        }

        $exitCode = 1
    }
    else {
        $uniquePackageIds = @($packages | ForEach-Object { $_.Id } | Sort-Object -Unique)
        $successMessage = ('PASS: {0} package/version entries across {1} package IDs have allowlisted declared licenses.' -f
            $packages.Count,
            $uniquePackageIds.Count)
    }
}
catch {
    [Console]::Error.WriteLine('FAIL: ' + $_.Exception.Message)
    $exitCode = 1
}
finally {
    try {
        if ($null -ne $artifactSnapshot) {
            Remove-GeneratedArtifacts -Snapshot $artifactSnapshot
        }
    }
    finally {
        if ($pushedLocation) {
            Pop-Location
        }
    }
}

if ($exitCode -ne 0) {
    exit $exitCode
}

Write-Host $successMessage
