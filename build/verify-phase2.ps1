[CmdletBinding()]
param()

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$repoRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$solutionPath = Join-Path $repoRoot 'ArcProbe.sln'
$phase1Script = Join-Path $PSScriptRoot 'verify-phase1.ps1'
$licenseScript = Join-Path $PSScriptRoot 'check-licenses.ps1'
$cliAssemblyPath = Join-Path $repoRoot 'src/ArcProbe.Cli/bin/Release/net8.0/ArcProbe.Cli.dll'

. $phase1Script -HelperOnly

function Invoke-ChildPowerShellScript {
    param(
        [Parameter(Mandatory = $true)]
        [string] $Name,

        [Parameter(Mandatory = $true)]
        [string] $ScriptPath
    )

    Write-Host ("PS> powershell -NoProfile -ExecutionPolicy Bypass -File " + $ScriptPath)
    & powershell -NoProfile -ExecutionPolicy Bypass -File $ScriptPath
    $exitCode = $LASTEXITCODE
    if ($exitCode -ne 0) {
        throw "$Name failed with exit code $exitCode."
    }
}

function Set-AsciiBytes {
    param(
        [Parameter(Mandatory = $true)]
        [byte[]] $Buffer,

        [Parameter(Mandatory = $true)]
        [int] $Offset,

        [Parameter(Mandatory = $true)]
        [string] $Value
    )

    $encoded = [Text.Encoding]::ASCII.GetBytes($Value)
    [Array]::Copy($encoded, 0, $Buffer, $Offset, $encoded.Length)
}

function Set-UInt16LittleEndian {
    param(
        [Parameter(Mandatory = $true)]
        [byte[]] $Buffer,

        [Parameter(Mandatory = $true)]
        [int] $Offset,

        [Parameter(Mandatory = $true)]
        [uint16] $Value
    )

    $encoded = [BitConverter]::GetBytes($Value)
    if (-not [BitConverter]::IsLittleEndian) {
        [Array]::Reverse($encoded)
    }

    [Array]::Copy($encoded, 0, $Buffer, $Offset, $encoded.Length)
}

function Set-UInt32LittleEndian {
    param(
        [Parameter(Mandatory = $true)]
        [byte[]] $Buffer,

        [Parameter(Mandatory = $true)]
        [int] $Offset,

        [Parameter(Mandatory = $true)]
        [uint32] $Value
    )

    $encoded = [BitConverter]::GetBytes($Value)
    if (-not [BitConverter]::IsLittleEndian) {
        [Array]::Reverse($encoded)
    }

    [Array]::Copy($encoded, 0, $Buffer, $Offset, $encoded.Length)
}

function Set-Int32LittleEndian {
    param(
        [Parameter(Mandatory = $true)]
        [byte[]] $Buffer,

        [Parameter(Mandatory = $true)]
        [int] $Offset,

        [Parameter(Mandatory = $true)]
        [int] $Value
    )

    $encoded = [BitConverter]::GetBytes($Value)
    if (-not [BitConverter]::IsLittleEndian) {
        [Array]::Reverse($encoded)
    }

    [Array]::Copy($encoded, 0, $Buffer, $Offset, $encoded.Length)
}

function New-SyntheticImgcBytes {
    param(
        [Parameter(Mandatory = $true)]
        [int] $BytesPerPixel,

        [Parameter(Mandatory = $true)]
        [byte] $PixelFormat
    )

    $width = 32
    $height = 48
    $tileWidth = 16
    $tileHeight = 16
    $columns = 2
    $rows = 3
    $cellLength = $tileWidth * $tileHeight * $BytesPerPixel
    $payloadLength = $columns * $rows * (4 + $cellLength)
    $result = New-Object byte[] (32 + $payloadLength)

    Set-AsciiBytes -Buffer $result -Offset 0 -Value 'IMGC'
    Set-UInt16LittleEndian -Buffer $result -Offset 4 -Value 1
    Set-UInt16LittleEndian -Buffer $result -Offset 6 -Value 32
    Set-Int32LittleEndian -Buffer $result -Offset 8 -Value $width
    Set-Int32LittleEndian -Buffer $result -Offset 12 -Value $height
    Set-Int32LittleEndian -Buffer $result -Offset 16 -Value $tileWidth
    Set-Int32LittleEndian -Buffer $result -Offset 20 -Value $tileHeight
    $result[24] = $PixelFormat
    $result[25] = 0
    Set-UInt32LittleEndian -Buffer $result -Offset 28 -Value ([uint32] $payloadLength)

    $position = 32
    for ($cellY = 0; $cellY -lt $rows; $cellY++) {
        for ($cellX = 0; $cellX -lt $columns; $cellX++) {
            Set-UInt32LittleEndian -Buffer $result -Offset $position -Value ([uint32] $cellLength)
            $position += 4
            if ($cellX -eq 1 -and $cellY -eq 2) {
                for ($index = 0; $index -lt $cellLength; $index++) {
                    $result[$position + $index] = 0xFF
                }
            }

            $position += $cellLength
        }
    }

    return ,$result
}

function New-SyntheticAnmcBytes {
    $result = New-Object byte[] 108

    Set-AsciiBytes -Buffer $result -Offset 0 -Value 'ANMC'
    Set-UInt16LittleEndian -Buffer $result -Offset 4 -Value 1
    Set-UInt16LittleEndian -Buffer $result -Offset 6 -Value 32
    Set-UInt32LittleEndian -Buffer $result -Offset 8 -Value 256
    Set-UInt32LittleEndian -Buffer $result -Offset 12 -Value 128
    Set-UInt32LittleEndian -Buffer $result -Offset 16 -Value 108
    Set-UInt32LittleEndian -Buffer $result -Offset 20 -Value 2
    Set-UInt32LittleEndian -Buffer $result -Offset 24 -Value 32

    Set-UInt32LittleEndian -Buffer $result -Offset 32 -Value 0x52584554
    Set-UInt32LittleEndian -Buffer $result -Offset 36 -Value 64
    Set-UInt32LittleEndian -Buffer $result -Offset 40 -Value 8
    Set-UInt32LittleEndian -Buffer $result -Offset 48 -Value 0x5259414C
    Set-UInt32LittleEndian -Buffer $result -Offset 52 -Value 72
    Set-UInt32LittleEndian -Buffer $result -Offset 56 -Value 36

    Set-UInt32LittleEndian -Buffer $result -Offset 64 -Value 1
    Set-UInt32LittleEndian -Buffer $result -Offset 68 -Value 0x1234ABCD
    Set-UInt32LittleEndian -Buffer $result -Offset 72 -Value 1
    Set-UInt32LittleEndian -Buffer $result -Offset 76 -Value 0
    Set-UInt32LittleEndian -Buffer $result -Offset 80 -Value 0
    Set-UInt32LittleEndian -Buffer $result -Offset 84 -Value 0
    Set-UInt32LittleEndian -Buffer $result -Offset 88 -Value 64
    Set-UInt32LittleEndian -Buffer $result -Offset 92 -Value 32
    Set-UInt32LittleEndian -Buffer $result -Offset 96 -Value 1
    Set-UInt32LittleEndian -Buffer $result -Offset 100 -Value 2
    Set-UInt32LittleEndian -Buffer $result -Offset 104 -Value 3

    return ,$result
}

function New-SyntheticUiTraceArchiveBytes {
    param(
        [Parameter(Mandatory = $true)]
        [bool] $IncludeTexture
    )

    $entries = @()
    if ($IncludeTexture) {
        $entries += [pscustomobject] @{
            Path = 'face_icon.xi'
            Bytes = New-SyntheticImgcBytes -BytesPerPixel 4 -PixelFormat 1
        }
    }

    $entries += [pscustomobject] @{
        Path = 'scripts/menu.xq'
        Bytes = [Text.Encoding]::ASCII.GetBytes('synthetic-xq')
    }
    $entries += [pscustomobject] @{
        Path = 'ui/menu.xa'
        Bytes = New-SyntheticAnmcBytes
    }

    $directoryLength = 0
    $dataLength = 0
    foreach ($entry in $entries) {
        $directoryLength += 2 + [Text.Encoding]::ASCII.GetByteCount($entry.Path) + 8
        $dataLength += $entry.Bytes.Length
    }

    $result = New-Object byte[] (10 + $directoryLength + $dataLength)
    Set-AsciiBytes -Buffer $result -Offset 0 -Value 'ARC0'
    Set-UInt16LittleEndian -Buffer $result -Offset 4 -Value 1
    Set-UInt32LittleEndian -Buffer $result -Offset 6 -Value ([uint32] $entries.Count)

    $directoryPosition = 10
    $dataPosition = 10 + $directoryLength
    foreach ($entry in $entries) {
        $pathBytes = [Text.Encoding]::ASCII.GetBytes($entry.Path)
        Set-UInt16LittleEndian -Buffer $result -Offset $directoryPosition -Value ([uint16] $pathBytes.Length)
        $directoryPosition += 2
        [Array]::Copy($pathBytes, 0, $result, $directoryPosition, $pathBytes.Length)
        $directoryPosition += $pathBytes.Length
        Set-UInt32LittleEndian -Buffer $result -Offset $directoryPosition -Value ([uint32] $dataPosition)
        Set-UInt32LittleEndian -Buffer $result -Offset ($directoryPosition + 4) -Value ([uint32] $entry.Bytes.Length)
        $directoryPosition += 8
        [Array]::Copy($entry.Bytes, 0, $result, $dataPosition, $entry.Bytes.Length)
        $dataPosition += $entry.Bytes.Length
    }

    return ,$result
}

function Write-SyntheticUiTraceFixture {
    param(
        [Parameter(Mandatory = $true)]
        [string] $Directory,

        [Parameter(Mandatory = $true)]
        [bool] $IncludeTexture
    )

    [IO.Directory]::CreateDirectory($Directory) | Out-Null
    $schemaDirectory = Join-Path $Directory 'schema'
    $cacheDirectory = Join-Path $Directory 'cache'
    [IO.Directory]::CreateDirectory($schemaDirectory) | Out-Null
    [IO.Directory]::CreateDirectory($cacheDirectory) | Out-Null

    $archivePath = Join-Path $Directory 'ui-trace.fa'
    $profilePath = Join-Path $Directory 'ui-trace.profile.json'
    $codePath = Join-Path $Directory 'synthetic-code.bin'
    $exheaderPath = Join-Path $Directory 'synthetic.exheader'
    [IO.File]::WriteAllBytes($archivePath, (New-SyntheticUiTraceArchiveBytes -IncludeTexture $IncludeTexture))
    [IO.File]::WriteAllBytes($codePath, (New-Object byte[] 0))
    [IO.File]::WriteAllBytes($exheaderPath, (New-Object byte[] 0))

    $profile = [ordered] @{
        profileName = 'phase2-synthetic-smoke'
        titleIds = @('synthetic-title-0002')
        paths = [ordered] @{
            vanillaFaPath = $archivePath
            vanillaCodeBinPath = $codePath
            vanillaExheaderPath = $exheaderPath
            modFaPath = $null
            modCodeIpsPath = $null
            cacheDir = $cacheDirectory
            schemaDir = $schemaDirectory
        }
        externalTools = [ordered] @{
            rizinExe = $null
            ghidraHeadlessBat = $null
            armGdbExe = $null
            xtractQueryExe = $null
        }
        gdbStub = [ordered] @{
            host = '127.0.0.1'
            port = 24680
            defaultTimeoutSec = 5
        }
    }

    $utf8 = New-Object Text.UTF8Encoding($false)
    [IO.File]::WriteAllText($profilePath, ($profile | ConvertTo-Json -Depth 6), $utf8)
    [IO.File]::WriteAllText(
        (Join-Path $schemaDirectory 'crc32.json'),
        '{"0x1234ABCD":"face_icon.xi"}',
        $utf8)
    [IO.File]::WriteAllText((Join-Path $schemaDirectory 'methodMapping.json'), '{}', $utf8)
    [IO.File]::WriteAllText(
        (Join-Path $schemaDirectory 'symbols.csv'),
        "Address,Name`n0x08001000,SyntheticUiTraceSymbol`n",
        $utf8)

    return [pscustomobject] @{
        ProfilePath = $profilePath
        ArchivePath = $archivePath
    }
}

function Assert-UiTraceSuccessJson {
    param(
        [Parameter(Mandatory = $true)]
        [string] $Output
    )

    $result = $Output | ConvertFrom-Json
    if (
        $result.textureName -cne 'face_icon.xi' -or
        [int] $result.requestedCell.x -ne 1 -or
        [int] $result.requestedCell.y -ne 2 -or
        @($result.layouts).Count -ne 0 -or
        @($result.scripts).Count -ne 0 -or
        @($result.diagnostics).Count -ne 0
    ) {
        throw 'ui-trace success smoke did not return the deterministic empty trace.'
    }
}

$artifactSnapshot = $null
$smokeDirectory = $null
$pushedLocation = $false
$failure = ''
$successMessage = ''

try {
    Push-Location $repoRoot
    $pushedLocation = $true

    foreach ($requiredPath in @($solutionPath, $phase1Script, $licenseScript)) {
        if (-not (Test-Path -LiteralPath $requiredPath -PathType Leaf)) {
            throw "Required gate file not found at '$requiredPath'."
        }
    }

    Invoke-ChildPowerShellScript -Name 'Phase 1 verification gate' -ScriptPath $phase1Script
    Invoke-ChildPowerShellScript -Name 'License audit gate' -ScriptPath $licenseScript

    Invoke-ArtifactCleanupSelfTest
    $artifactSnapshot = Get-ArtifactSnapshot -RepositoryRoot $repoRoot

    Invoke-CheckedCommand -Name 'Phase 2 full Release solution tests' -CommandArguments @(
        'test',
        $solutionPath,
        '--configuration',
        'Release')

    if (-not (Test-Path -LiteralPath $cliAssemblyPath -PathType Leaf)) {
        throw "Built CLI assembly not found at '$cliAssemblyPath'."
    }

    $smokeDirectory = Join-Path ([IO.Path]::GetTempPath()) (
        'arcprobe-phase2-' + [Guid]::NewGuid().ToString('N'))
    $validFixture = Write-SyntheticUiTraceFixture -Directory (Join-Path $smokeDirectory 'valid') -IncludeTexture $true
    $missingTextureFixture = Write-SyntheticUiTraceFixture -Directory (Join-Path $smokeDirectory 'missing-texture') -IncludeTexture $false
    $missingProfilePath = Join-Path $smokeDirectory 'missing.profile.json'
    $validHashBefore = (Get-FileHash -LiteralPath $validFixture.ArchivePath -Algorithm SHA256).Hash
    $missingHashBefore = (Get-FileHash -LiteralPath $missingTextureFixture.ArchivePath -Algorithm SHA256).Hash

    $successArguments = @(
        'ui-trace',
        '--profile',
        $validFixture.ProfilePath,
        '--texture',
        'face_icon.xi',
        '--cell-x',
        '1',
        '--cell-y',
        '2',
        '--format',
        'json')
    $successOutput = Invoke-CliSmoke -Name 'ui-trace success smoke' -ExpectedExitCode 0 -CommandArguments $successArguments
    $repeatedSuccessOutput = Invoke-CliSmoke -Name 'ui-trace repeatability smoke' -ExpectedExitCode 0 -CommandArguments $successArguments
    if ($successOutput -cne $repeatedSuccessOutput) {
        throw 'ui-trace success smoke returned different output for identical synthetic inputs.'
    }

    Assert-UiTraceSuccessJson -Output $successOutput

    $validationOutput = Invoke-CliSmoke -Name 'ui-trace validation smoke' -ExpectedExitCode 1 -CommandArguments @(
        'ui-trace',
        '--profile',
        $missingTextureFixture.ProfilePath,
        '--texture',
        'face_icon.xi',
        '--format',
        'json')
    $validationResult = $validationOutput | ConvertFrom-Json
    if (@($validationResult.diagnostics | Where-Object {
                $_.code -eq 'L5-UI-TRACE-001' -and $_.severity -eq 'ERROR'
            }).Count -ne 1) {
        throw 'ui-trace validation smoke did not report L5-UI-TRACE-001.'
    }

    $environmentOutput = Invoke-CliSmoke -Name 'ui-trace environment smoke' -ExpectedExitCode 2 -CommandArguments @(
        'ui-trace',
        '--profile',
        $missingProfilePath,
        '--texture',
        'face_icon.xi',
        '--format',
        'json')
    $environmentResult = $environmentOutput | ConvertFrom-Json
    if (@($environmentResult.diagnostics | Where-Object {
                $_.code -eq 'L5-ENV-001' -and $_.severity -eq 'ERROR'
            }).Count -ne 1) {
        throw 'ui-trace environment smoke did not report L5-ENV-001.'
    }

    if ((Get-FileHash -LiteralPath $validFixture.ArchivePath -Algorithm SHA256).Hash -cne $validHashBefore) {
        throw 'ui-trace success smoke modified its synthetic archive.'
    }

    if ((Get-FileHash -LiteralPath $missingTextureFixture.ArchivePath -Algorithm SHA256).Hash -cne $missingHashBefore) {
        throw 'ui-trace validation smoke modified its synthetic archive.'
    }

    $successMessage = 'PASS: Phase 1 verification, license audit, Release solution tests, and deterministic ui-trace synthetic smoke checks succeeded.'
}
catch {
    $failure = $_.Exception.Message
}
finally {
    if ($null -ne $smokeDirectory -and (Test-Path -LiteralPath $smokeDirectory)) {
        try {
            Remove-PathTree -Path $smokeDirectory
        }
        catch {
            if ([string]::IsNullOrEmpty($failure)) {
                $failure = 'Synthetic smoke cleanup failed: ' + $_.Exception.Message
            }
            else {
                $failure += ' | Synthetic smoke cleanup failed: ' + $_.Exception.Message
            }
        }
    }

    if ($null -ne $artifactSnapshot) {
        try {
            Remove-GeneratedArtifacts -Snapshot $artifactSnapshot
        }
        catch {
            if ([string]::IsNullOrEmpty($failure)) {
                $failure = 'Artifact restoration failed: ' + $_.Exception.Message
            }
            else {
                $failure += ' | Artifact restoration failed: ' + $_.Exception.Message
            }
        }
    }

    if ($pushedLocation) {
        Pop-Location
    }
}

if (-not [string]::IsNullOrEmpty($failure)) {
    [Console]::Error.WriteLine('FAIL: ' + $failure)
    exit 1
}

Write-Host $successMessage
