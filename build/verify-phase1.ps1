[CmdletBinding()]
param()

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$repoRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$solutionPath = Join-Path $repoRoot 'ArcProbe.sln'
$cliAssemblyPath = Join-Path $repoRoot 'src/ArcProbe.Cli/bin/Release/net8.0/ArcProbe.Cli.dll'
$pushedLocation = $false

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

try {
    Push-Location $repoRoot
    $pushedLocation = $true

    if (-not (Test-Path -LiteralPath $solutionPath -PathType Leaf)) {
        throw "Solution not found at '$solutionPath'."
    }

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

    $smokeDirectory = Join-Path ([IO.Path]::GetTempPath()) ('arcprobe-phase1-' + [Guid]::NewGuid().ToString('N'))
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
            Remove-Item -LiteralPath $smokeDirectory -Recurse -Force
        }
    }

    Write-Host 'PASS: restore, Release build, full tests with coverage, and CLI synthetic smoke checks succeeded.'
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
