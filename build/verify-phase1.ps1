[CmdletBinding()]
param()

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

function Copy-DirectoryTree {
    param(
        [Parameter(Mandatory = $true)]
        [string] $Source,

        [Parameter(Mandatory = $true)]
        [string] $Destination
    )

    $sourcePath = [IO.Path]::GetFullPath($Source).TrimEnd(
        [IO.Path]::DirectorySeparatorChar,
        [IO.Path]::AltDirectorySeparatorChar)
    $destinationPath = [IO.Path]::GetFullPath($Destination)
    $sourcePrefix = $sourcePath + [IO.Path]::DirectorySeparatorChar
    [IO.Directory]::CreateDirectory($destinationPath) | Out-Null

    foreach ($directory in @(Get-ChildItem -LiteralPath $sourcePath -Recurse -Directory -Force)) {
        $relativePath = $directory.FullName.Substring($sourcePrefix.Length)
        [IO.Directory]::CreateDirectory((Join-Path $destinationPath $relativePath)) | Out-Null
    }

    foreach ($file in @(Get-ChildItem -LiteralPath $sourcePath -Recurse -File -Force)) {
        $relativePath = $file.FullName.Substring($sourcePrefix.Length)
        $destinationFile = Join-Path $destinationPath $relativePath
        [IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($destinationFile)) | Out-Null
        [IO.File]::Copy($file.FullName, $destinationFile, $true)
    }
}

function Remove-PathTree {
    param(
        [Parameter(Mandatory = $true)]
        [string] $Path
    )

    if (-not (Test-Path -LiteralPath $Path)) {
        return
    }

    $item = Get-Item -LiteralPath $Path -Force
    if (-not $item.PSIsContainer) {
        if ($item.IsReadOnly) {
            $item.IsReadOnly = $false
        }

        [IO.File]::Delete($item.FullName)
        return
    }

    foreach ($file in @(Get-ChildItem -LiteralPath $item.FullName -Recurse -File -Force)) {
        if ($file.IsReadOnly) {
            $file.IsReadOnly = $false
        }

        [IO.File]::Delete($file.FullName)
    }

    $directories = @(Get-ChildItem -LiteralPath $item.FullName -Recurse -Directory -Force |
        Sort-Object { $_.FullName.Length } -Descending)
    foreach ($directory in $directories) {
        [IO.Directory]::Delete($directory.FullName, $false)
    }

    [IO.Directory]::Delete($item.FullName, $false)
}

function Get-ArtifactSnapshot {
    param(
        [Parameter(Mandatory = $true)]
        [string] $RepositoryRoot
    )

    $projectDirectories = @(Get-ProjectDirectories -RepositoryRoot $RepositoryRoot)
    $backupRoot = Join-Path ([IO.Path]::GetTempPath()) (
        'arcprobe-artifact-backup-' + [Guid]::NewGuid().ToString('N'))
    [IO.Directory]::CreateDirectory($backupRoot) | Out-Null
    $rootStates = @()

    try {
        foreach ($projectDirectory in $projectDirectories) {
            foreach ($rootName in @('bin', 'obj', 'TestResults')) {
                $rootPath = [IO.Path]::GetFullPath((Join-Path $projectDirectory $rootName))
                $state = [pscustomobject] @{
                    Path = $rootPath
                    Kind = 'Absent'
                    BackupPath = $null
                }

                if (Test-Path -LiteralPath $rootPath) {
                    $item = Get-Item -LiteralPath $rootPath -Force
                    $backupPath = Join-Path $backupRoot ('root-' + $rootStates.Count)
                    if ($item.PSIsContainer) {
                        Copy-DirectoryTree -Source $rootPath -Destination $backupPath
                        $state.Kind = 'Directory'
                    }
                    else {
                        [IO.File]::Copy($item.FullName, $backupPath, $true)
                        $state.Kind = 'File'
                    }

                    $state.BackupPath = $backupPath
                }

                $rootStates += $state
            }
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

function Assert-PathInsideRepository {
    param(
        [Parameter(Mandatory = $true)]
        [string] $Path,

        [Parameter(Mandatory = $true)]
        [string] $RepositoryRoot
    )

    $workspacePrefix = [IO.Path]::GetFullPath($RepositoryRoot).TrimEnd(
        [IO.Path]::DirectorySeparatorChar,
        [IO.Path]::AltDirectorySeparatorChar) + [IO.Path]::DirectorySeparatorChar
    $resolvedPath = [IO.Path]::GetFullPath($Path)
    if (-not $resolvedPath.StartsWith($workspacePrefix, [StringComparison]::OrdinalIgnoreCase)) {
        throw "Refusing to clean generated path outside the repository: $resolvedPath"
    }
}

function Remove-GeneratedArtifacts {
    param(
        [Parameter(Mandatory = $true)]
        [pscustomobject] $Snapshot
    )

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

    try {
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
    }
    finally {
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
