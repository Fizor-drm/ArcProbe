[CmdletBinding()]
param()

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$repoRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))
$solutionPath = Join-Path $repoRoot 'ArcProbe.sln'
$phase1Script = Join-Path $PSScriptRoot 'verify-phase1.ps1'
$licenseScript = Join-Path $PSScriptRoot 'check-licenses.ps1'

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

function Assert-SolutionContainsProject {
    param(
        [Parameter(Mandatory = $true)]
        [string] $SolutionText,

        [Parameter(Mandatory = $true)]
        [string] $Name,

        [Parameter(Mandatory = $true)]
        [string] $RelativePath
    )

    $pattern = '(?im)^Project\("\{[0-9A-F-]+\}"\)\s*=\s*"' +
        [Regex]::Escape($Name) + '",\s*"' +
        [Regex]::Escape($RelativePath) + '",\s*"\{[0-9A-F-]+\}"\r?$'
    if (-not [Regex]::IsMatch($SolutionText, $pattern)) {
        throw "Solution does not include project '$Name' at '$RelativePath'."
    }
}

function Assert-IsTestProject {
    param(
        [Parameter(Mandatory = $true)]
        [string] $ProjectPath
    )

    $projectXml = New-Object Xml.XmlDocument
    $projectXml.Load($ProjectPath)
    $isTestProject = $projectXml.SelectSingleNode("//*[local-name()='IsTestProject']")
    if ($null -eq $isTestProject -or
        -not [string]::Equals(
            $isTestProject.InnerText.Trim(),
            'true',
            [StringComparison]::OrdinalIgnoreCase)) {
        throw "Test project '$ProjectPath' must set IsTestProject to true."
    }
}

function Invoke-RequiredTestRun {
    param(
        [Parameter(Mandatory = $true)]
        [string] $Name,

        [Parameter(Mandatory = $true)]
        [string] $ProjectPath,

        [Parameter(Mandatory = $true)]
        [string] $Filter,

        [Parameter(Mandatory = $true)]
        [string] $ResultsRoot
    )

    if (-not (Test-Path -LiteralPath $ProjectPath -PathType Leaf)) {
        throw "Test project not found at '$ProjectPath'."
    }

    $caseResultsDirectory = Join-Path $ResultsRoot ([Guid]::NewGuid().ToString('N'))
    [IO.Directory]::CreateDirectory($caseResultsDirectory) | Out-Null
    $resultFileName = 'results.trx'
    $commandArguments = @(
        'test',
        $ProjectPath,
        '--configuration',
        'Release',
        '--no-build',
        '--no-restore',
        '--filter',
        $Filter,
        '--results-directory',
        $caseResultsDirectory,
        '--logger',
        "trx;LogFileName=$resultFileName")

    Write-Host ("> dotnet " + ($commandArguments -join ' '))
    & dotnet @commandArguments
    $exitCode = $LASTEXITCODE
    if ($exitCode -ne 0) {
        throw "$Name failed with exit code $exitCode."
    }

    $resultPath = Join-Path $caseResultsDirectory $resultFileName
    if (-not (Test-Path -LiteralPath $resultPath -PathType Leaf)) {
        throw "$Name did not produce a TRX result at '$resultPath'."
    }

    $trx = New-Object Xml.XmlDocument
    $trx.Load($resultPath)
    $counters = $trx.SelectSingleNode("//*[local-name()='Counters']")
    if ($null -eq $counters) {
        throw "$Name produced a TRX result without test counters."
    }

    $total = [int] $counters.GetAttribute('total')
    $executed = [int] $counters.GetAttribute('executed')
    $passed = [int] $counters.GetAttribute('passed')
    $failed = [int] $counters.GetAttribute('failed')
    $errorCount = [int] $counters.GetAttribute('error')
    $timeout = [int] $counters.GetAttribute('timeout')
    $aborted = [int] $counters.GetAttribute('aborted')
    $notExecuted = [int] $counters.GetAttribute('notExecuted')
    if ($total -le 0 -or
        $executed -ne $total -or
        $passed -ne $total -or
        $failed -ne 0 -or
        $errorCount -ne 0 -or
        $timeout -ne 0 -or
        $aborted -ne 0 -or
        $notExecuted -ne 0) {
        throw ("{0} executed {1} of {2} tests: {3} passed, {4} failed, {5} errors, " +
            '{6} timed out, {7} aborted, {8} not executed.' -f
            $Name,
            $executed,
            $total,
            $passed,
            $failed,
            $errorCount,
            $timeout,
            $aborted,
            $notExecuted)
    }

    Write-Host ("PASS: {0} ({1}/{1} tests)." -f $Name, $passed)
}

$artifactSnapshot = $null
$resultsRoot = $null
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

    $solutionText = Get-Content -Raw -LiteralPath $solutionPath
    $solutionProjects = @(
        [pscustomobject] @{
            Name = 'ArcProbe.McpServer'
            RelativePath = 'src\ArcProbe.McpServer\ArcProbe.McpServer.csproj'
            IsTest = $false
        },
        [pscustomobject] @{
            Name = 'ArcProbe.McpServer.Tests'
            RelativePath = 'tests\ArcProbe.McpServer.Tests\ArcProbe.McpServer.Tests.csproj'
            IsTest = $true
        },
        [pscustomobject] @{
            Name = 'ArcProbe.Integrations'
            RelativePath = 'src\ArcProbe.Integrations\ArcProbe.Integrations.csproj'
            IsTest = $false
        },
        [pscustomobject] @{
            Name = 'ArcProbe.Integrations.Tests'
            RelativePath = 'tests\ArcProbe.Integrations.Tests\ArcProbe.Integrations.Tests.csproj'
            IsTest = $true
        },
        [pscustomobject] @{
            Name = 'ArcProbe.WpfHost'
            RelativePath = 'src\ArcProbe.WpfHost\ArcProbe.WpfHost.csproj'
            IsTest = $false
        },
        [pscustomobject] @{
            Name = 'ArcProbe.WpfHost.Tests'
            RelativePath = 'tests\ArcProbe.WpfHost.Tests\ArcProbe.WpfHost.Tests.csproj'
            IsTest = $true
        })

    foreach ($project in $solutionProjects) {
        Assert-SolutionContainsProject -SolutionText $solutionText -Name $project.Name -RelativePath $project.RelativePath
        $projectPath = Join-Path $repoRoot $project.RelativePath
        if (-not (Test-Path -LiteralPath $projectPath -PathType Leaf)) {
            throw "Solution project file not found at '$projectPath'."
        }

        if ($project.IsTest) {
            Assert-IsTestProject -ProjectPath $projectPath
        }
    }

    Invoke-ChildPowerShellScript -Name 'Phase 1 license audit' -ScriptPath $licenseScript

    Invoke-ArtifactCleanupSelfTest
    $artifactSnapshot = Get-ArtifactSnapshot -RepositoryRoot $repoRoot

    Invoke-CheckedCommand -Name 'Phase 3 full Release solution tests' -CommandArguments @(
        'test',
        $solutionPath,
        '--configuration',
        'Release')

    $resultsRoot = Join-Path ([IO.Path]::GetTempPath()) (
        'arcprobe-phase3-' + [Guid]::NewGuid().ToString('N'))
    [IO.Directory]::CreateDirectory($resultsRoot) | Out-Null

    $testRuns = @(
        [pscustomobject] @{
            Name = 'MCP stdio contract smoke'
            ProjectPath = Join-Path $repoRoot 'tests\ArcProbe.McpServer.Tests\ArcProbe.McpServer.Tests.csproj'
            Filter = 'FullyQualifiedName~ArcProbe.McpServer.Tests.StdioTransportTests'
        },
        [pscustomobject] @{
            Name = 'MCP JSON-RPC contract tests'
            ProjectPath = Join-Path $repoRoot 'tests\ArcProbe.McpServer.Tests\ArcProbe.McpServer.Tests.csproj'
            Filter = 'FullyQualifiedName~ArcProbe.McpServer.Tests.McpProtocolContractTests'
        },
        [pscustomobject] @{
            Name = 'MCP SSE in-memory tests'
            ProjectPath = Join-Path $repoRoot 'tests\ArcProbe.McpServer.Tests\ArcProbe.McpServer.Tests.csproj'
            Filter = 'FullyQualifiedName~ArcProbe.McpServer.Tests.SseTransportTests'
        },
        [pscustomobject] @{
            Name = 'Ghidra adapter cache tests'
            ProjectPath = Join-Path $repoRoot 'tests\ArcProbe.Adapters.Tests\ArcProbe.Adapters.Tests.csproj'
            Filter = 'FullyQualifiedName~ArcProbe.Adapters.Tests.Ghidra.GhidraHeadlessAdapterTests'
        },
        [pscustomobject] @{
            Name = 'Ghidra cache store tests'
            ProjectPath = Join-Path $repoRoot 'tests\ArcProbe.Application.Tests\ArcProbe.Application.Tests.csproj'
            Filter = 'FullyQualifiedName~ArcProbe.Application.Tests.Caching.AnalysisCacheStoreTests'
        },
        [pscustomobject] @{
            Name = 'Ghidra MCP composition tests'
            ProjectPath = Join-Path $repoRoot 'tests\ArcProbe.Application.Tests\ArcProbe.Application.Tests.csproj'
            Filter = 'FullyQualifiedName~ArcProbe.Application.Tests.Composition.GhidraMcpCompositionTests'
        },
        [pscustomobject] @{
            Name = 'GDB cleanup tests'
            ProjectPath = Join-Path $repoRoot 'tests\ArcProbe.Dynamic.Tests\ArcProbe.Dynamic.Tests.csproj'
            Filter = 'FullyQualifiedName~ArcProbe.Dynamic.Tests.GdbOneShotProbeTests'
        },
        [pscustomobject] @{
            Name = 'Dynamic probe use-case cleanup tests'
            ProjectPath = Join-Path $repoRoot 'tests\ArcProbe.Application.Tests\ArcProbe.Application.Tests.csproj'
            Filter = 'FullyQualifiedName~ArcProbe.Application.Tests.UseCases.CaptureDynamicProbeUseCaseTests'
        },
        [pscustomobject] @{
            Name = 'ExpHeap parser tests'
            ProjectPath = Join-Path $repoRoot 'tests\ArcProbe.Dynamic.Tests\ArcProbe.Dynamic.Tests.csproj'
            Filter = 'FullyQualifiedName~ArcProbe.Dynamic.Tests.Heap.ExpHeapParserTests'
        },
        [pscustomobject] @{
            Name = 'MOD editor save-gate tests'
            ProjectPath = Join-Path $repoRoot 'tests\ArcProbe.Integrations.Tests\ArcProbe.Integrations.Tests.csproj'
            Filter = 'FullyQualifiedName~ArcProbe.Integrations.Tests.ModEditorSaveLintGateTests'
        })

    foreach ($testRun in $testRuns) {
        Invoke-RequiredTestRun `
            -Name $testRun.Name `
            -ProjectPath $testRun.ProjectPath `
            -Filter $testRun.Filter `
            -ResultsRoot $resultsRoot
    }

    $successMessage = 'PASS: Phase 1 license audit, Release solution tests, MCP stdio/SSE and JSON-RPC checks, Ghidra cache/MCP composition checks, GDB cleanup checks, ExpHeap checks, and MOD save-gate checks succeeded.'
}
catch {
    $failure = $_.Exception.Message
}
finally {
    if ($null -ne $resultsRoot -and (Test-Path -LiteralPath $resultsRoot)) {
        try {
            Remove-PathTree -Path $resultsRoot
        }
        catch {
            if ([string]::IsNullOrEmpty($failure)) {
                $failure = 'Phase 3 test-result cleanup failed: ' + $_.Exception.Message
            }
            else {
                $failure += ' | Phase 3 test-result cleanup failed: ' + $_.Exception.Message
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
