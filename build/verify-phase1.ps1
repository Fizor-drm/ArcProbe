[CmdletBinding()]
param(
    [switch] $HelperOnly
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$repoRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$solutionPath = Join-Path $repoRoot 'ArcProbe.sln'
$cliAssemblyPath = Join-Path $repoRoot 'src/ArcProbe.Cli/bin/Release/net8.0/ArcProbe.Cli.dll'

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

function Invoke-CheckedCommand {
    param(
        [Parameter(Mandatory = $true)]
        [string] $Name,

        [Parameter(Mandatory = $true)]
        [string[]] $CommandArguments
    )

    Write-Host ("> dotnet " + ($CommandArguments -join ' '))
    & dotnet @CommandArguments
    $exitCode = $LASTEXITCODE
    if ($exitCode -ne 0) {
        throw "$Name failed with exit code $exitCode."
    }
}

function Invoke-CliSmoke {
    param(
        [Parameter(Mandatory = $true)]
        [string] $Name,

        [Parameter(Mandatory = $true)]
        [string[]] $CommandArguments,

        [Parameter(Mandatory = $true)]
        [int] $ExpectedExitCode
    )

    Write-Host ("> dotnet $cliAssemblyPath " + ($CommandArguments -join ' '))
    $capturedOutput = @(& dotnet $cliAssemblyPath @CommandArguments 2>&1)
    $actualExitCode = $LASTEXITCODE
    foreach ($line in $capturedOutput) {
        Write-Host ([string] $line)
    }

    if ($actualExitCode -ne $ExpectedExitCode) {
        throw "$Name exited with $actualExitCode; expected $ExpectedExitCode."
    }

    return (($capturedOutput | ForEach-Object { $_.ToString() }) -join [Environment]::NewLine)
}

function Write-SyntheticT2bFile {
    param(
        [Parameter(Mandatory = $true)]
        [string] $Path
    )

    $bytes = New-Object byte[] 48
    [Text.Encoding]::ASCII.GetBytes('T2B').CopyTo($bytes, 0)
    [BitConverter]::GetBytes([uint16] 1).CopyTo($bytes, 4)
    [BitConverter]::GetBytes([uint16] 32).CopyTo($bytes, 6)
    [BitConverter]::GetBytes([uint32] 32).CopyTo($bytes, 12)
    [BitConverter]::GetBytes([uint32] 32).CopyTo($bytes, 20)
    [BitConverter]::GetBytes([uint32] 32).CopyTo($bytes, 28)
    $footer = [byte[]] (0x01, 0x54, 0x32, 0x42, 0xFE)
    $footer.CopyTo($bytes, 32)
    [IO.File]::WriteAllBytes($Path, $bytes)
}

function Write-SyntheticProfile {
    param(
        [Parameter(Mandatory = $true)]
        [string] $Path
    )

    $json = @'
{
  "profileName": "phase1-synthetic-smoke",
  "titleIds": [
    "synthetic-title-0001"
  ],
  "paths": {
    "vanillaFaPath": "synthetic/vanilla.fa",
    "vanillaCodeBinPath": "synthetic/code.bin",
    "vanillaExheaderPath": "synthetic/exheader.bin",
    "modFaPath": null,
    "modCodeIpsPath": null,
    "cacheDir": "synthetic/cache",
    "schemaDir": "synthetic/schema"
  },
  "externalTools": {
    "rizinExe": null,
    "ghidraHeadlessBat": null,
    "armGdbExe": null,
    "xtractQueryExe": null
  },
  "gdbStub": {
    "host": "127.0.0.1",
    "port": 23456,
    "defaultTimeoutSec": 5
  }
}
'@
    [IO.File]::WriteAllText($Path, $json)
}

if ($HelperOnly) {
    return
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

    Invoke-ArtifactCleanupSelfTest
    $artifactSnapshot = Get-ArtifactSnapshot -RepositoryRoot $repoRoot

    Invoke-CheckedCommand -Name 'Restore' -CommandArguments @('restore', $solutionPath)
    Invoke-CheckedCommand -Name 'Release build' -CommandArguments @(
        'build',
        $solutionPath,
        '--configuration',
        'Release',
        '--no-restore')
    Invoke-CheckedCommand -Name 'Full solution tests with XPlat Code Coverage' -CommandArguments @(
        'test',
        $solutionPath,
        '--configuration',
        'Release',
        '--collect:XPlat Code Coverage')

    if (-not (Test-Path -LiteralPath $cliAssemblyPath -PathType Leaf)) {
        throw "Built CLI assembly not found at '$cliAssemblyPath'."
    }

    $smokeDirectory = Join-Path ([IO.Path]::GetTempPath()) (
        'arcprobe-phase1-' + [Guid]::NewGuid().ToString('N'))
    [IO.Directory]::CreateDirectory($smokeDirectory) | Out-Null
    try {
        $profilePath = Join-Path $smokeDirectory 'synthetic.profile.json'
        $validCfgPath = Join-Path $smokeDirectory 'valid.cfg.bin'
        $invalidCfgPath = Join-Path $smokeDirectory 'invalid.cfg.bin'
        $missingProfilePath = Join-Path $smokeDirectory 'missing.profile.json'

        Write-SyntheticProfile -Path $profilePath
        Write-SyntheticT2bFile -Path $validCfgPath
        [IO.File]::WriteAllBytes($invalidCfgPath, [byte[]] (0x00, 0x01, 0x02))

        $successOutput = Invoke-CliSmoke -Name 'CLI success smoke' -ExpectedExitCode 0 -CommandArguments @(
            'lint',
            '--profile',
            $profilePath,
            '--target',
            $validCfgPath,
            '--format',
            'json')
        $successResult = $successOutput | ConvertFrom-Json
        if ($successResult.summary.status -ne 'PASS' -or @($successResult.diagnostics).Count -ne 0) {
            throw 'CLI success smoke did not report PASS with zero diagnostics.'
        }

        $validationOutput = Invoke-CliSmoke -Name 'CLI validation smoke' -ExpectedExitCode 1 -CommandArguments @(
            'lint',
            '--profile',
            $profilePath,
            '--target',
            $invalidCfgPath,
            '--format',
            'json')
        $validationResult = $validationOutput | ConvertFrom-Json
        if ($validationResult.summary.status -ne 'FAILED' -or [int] $validationResult.summary.errorCount -lt 1) {
            throw 'CLI validation smoke did not report a validation failure.'
        }

        $environmentOutput = Invoke-CliSmoke -Name 'CLI environment smoke' -ExpectedExitCode 2 -CommandArguments @(
            'lint',
            '--profile',
            $missingProfilePath,
            '--target',
            $validCfgPath,
            '--format',
            'json')
        $environmentResult = $environmentOutput | ConvertFrom-Json
        if (
            @($environmentResult.diagnostics).Count -ne 1 -or
            $environmentResult.diagnostics[0].code -ne 'L5-ENV-001'
        ) {
            throw 'CLI environment smoke did not report L5-ENV-001.'
        }
    }
    finally {
        if (Test-Path -LiteralPath $smokeDirectory) {
            [IO.Directory]::Delete($smokeDirectory, $true)
        }
    }

    $successMessage = 'PASS: restore, Release build, full tests with coverage, and CLI synthetic smoke checks succeeded.'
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
