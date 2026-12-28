[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [AllowEmptyString()]
    [string] $ArchivePath
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$repoRoot = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '..'))

function Write-BooleanLine {
    param(
        [Parameter(Mandatory = $true)]
        [string] $Name,

        [Parameter(Mandatory = $true)]
        [bool] $Value
    )

    Write-Host ($Name + '=' + $Value.ToString().ToLowerInvariant())
}

function Test-FullyQualifiedArchivePath {
    param(
        [AllowEmptyString()]
        [string] $Path
    )

    if ([string]::IsNullOrWhiteSpace($Path)) {
        return $false
    }

    if ($PSVersionTable.PSVersion.Major -ge 6) {
        if (-not [IO.Path]::IsPathFullyQualified($Path)) {
            return $false
        }
    }
    elseif (-not (Test-FrameworkFullyQualifiedPath -Path $Path)) {
        return $false
    }

    $root = [IO.Path]::GetPathRoot($Path)
    if ([string]::IsNullOrEmpty($root)) {
        return $false
    }

    # IsPathFullyQualified accepts a UNC server without a share (for example \\foo).
    # A usable UNC root contains the separator between server and share.
    if ($root.StartsWith('\\', [StringComparison]::Ordinal)) {
        $separators = [char[]] @(
            [IO.Path]::DirectorySeparatorChar,
            [IO.Path]::AltDirectorySeparatorChar)
        if ($root.IndexOfAny($separators, 2) -lt 0) {
            return $false
        }
    }

    return $true
}

function Test-FrameworkFullyQualifiedPath {
    param(
        [AllowEmptyString()]
        [string] $Path
    )

    if ([string]::IsNullOrEmpty($Path)) {
        return $false
    }

    $directorySeparator = [IO.Path]::DirectorySeparatorChar
    $alternateSeparator = [IO.Path]::AltDirectorySeparatorChar
    $driveQualified = $Path.Length -ge 3 -and
        [char]::IsLetter($Path[0]) -and
        $Path[1] -eq ':' -and
        ($Path[2] -eq $directorySeparator -or $Path[2] -eq $alternateSeparator)
    $uncQualified = $Path.Length -ge 2 -and
        ($Path[0] -eq $directorySeparator -or $Path[0] -eq $alternateSeparator) -and
        ($Path[1] -eq $directorySeparator -or $Path[1] -eq $alternateSeparator)

    return $driveQualified -or $uncQualified
}

function Invoke-DotnetCaptured {
    param(
        [Parameter(Mandatory = $true)]
        [string[]] $Arguments,

        [Parameter(Mandatory = $true)]
        [string] $StandardOutputPath,

        [Parameter(Mandatory = $true)]
        [string] $StandardErrorPath
    )

    & dotnet @Arguments 1> $StandardOutputPath 2> $StandardErrorPath
    return $LASTEXITCODE
}

function Write-SanitizedHelperOutput {
    param(
        [Parameter(Mandatory = $true)]
        [string] $Path
    )

    if (-not (Test-Path -LiteralPath $Path -PathType Leaf)) {
        return
    }

    foreach ($line in Get-Content -LiteralPath $Path) {
        if ($line -cmatch '^(archive|cfg|lint|verification)\.[A-Za-z0-9_.-]+=(true|false|[0-9]+|[0-9a-f]{64}|PASS|FAIL|[A-Z0-9_-]+)$') {
            Write-Host $line
        }
    }
}

$pathClassifierRegressionPassed = $true
$incompleteUncPath = [string]::Concat('\', '\', 'foo')
foreach ($invalidPath in @('C:foo', '/foo', $incompleteUncPath)) {
    if (Test-FullyQualifiedArchivePath -Path $invalidPath) {
        $pathClassifierRegressionPassed = $false
    }
}

$qualifiedUncPath = [string]::Concat('\', '\', 'server\share\yw2_a.fa')
foreach ($validPath in @('C:\arcprobe\yw2_a.fa', $qualifiedUncPath)) {
    if (-not (Test-FullyQualifiedArchivePath -Path $validPath)) {
        $pathClassifierRegressionPassed = $false
    }
}

Write-BooleanLine -Name 'input.path_classifier_regression' -Value $pathClassifierRegressionPassed
if (-not $pathClassifierRegressionPassed) {
    Write-Host 'verification.result=FAIL'
    exit 1
}

$archivePathIsAbsolute = Test-FullyQualifiedArchivePath -Path $ArchivePath

Write-BooleanLine -Name 'input.absolute_path' -Value $archivePathIsAbsolute
if (-not $archivePathIsAbsolute) {
    Write-Host 'verification.result=FAIL'
    exit 1
}

$fullArchivePath = [IO.Path]::GetFullPath($ArchivePath)
$archivePresent = Test-Path -LiteralPath $fullArchivePath -PathType Leaf
Write-BooleanLine -Name 'input.archive_present' -Value $archivePresent
if (-not $archivePresent) {
    Write-Host 'verification.result=FAIL'
    exit 1
}

$beforeLength = $null
$beforeTimestampTicks = $null
$beforeHash = $null
try {
    $before = Get-Item -LiteralPath $fullArchivePath
    $beforeLength = [long] $before.Length
    $beforeTimestampTicks = [long] $before.LastWriteTimeUtc.Ticks
    $beforeHash = (Get-FileHash -LiteralPath $fullArchivePath -Algorithm SHA256).Hash.ToLowerInvariant()
    Write-BooleanLine -Name 'input.readable' -Value $true
    Write-Host ('input.length=' + $beforeLength)
    Write-Host ('input.sha256=' + $beforeHash)
}
catch {
    Write-BooleanLine -Name 'input.readable' -Value $false
    Write-Host 'verification.result=FAIL'
    exit 1
}

$temporaryRoot = Join-Path ([IO.Path]::GetTempPath()) (
    'arcprobe-real-format-' + [Guid]::NewGuid().ToString('N'))
$temporaryArtifactsRoot = Join-Path $temporaryRoot 'artifacts'
$helperProjectPath = Join-Path $temporaryRoot 'ArcProbeRealFormatVerifier.csproj'
$helperSourcePath = Join-Path $temporaryRoot 'Program.cs'
$helperDllPath = $null
$helperOutputPath = Join-Path $temporaryRoot 'helper.stdout.log'
$helperErrorPath = Join-Path $temporaryRoot 'helper.stderr.log'
$buildOutputPath = Join-Path $temporaryRoot 'build.stdout.log'
$buildErrorPath = Join-Path $temporaryRoot 'build.stderr.log'
$temporaryDirectoryCreated = $false
$helperBuildSucceeded = $false
$helperExecutionSucceeded = $false
$temporaryCleanupSucceeded = $false

try {
    [IO.Directory]::CreateDirectory($temporaryRoot) | Out-Null
    $temporaryDirectoryCreated = $true

    $applicationProject = [Security.SecurityElement]::Escape(
        (Join-Path $repoRoot 'src\ArcProbe.Application\ArcProbe.Application.csproj'))
    $inspectorsProject = [Security.SecurityElement]::Escape(
        (Join-Path $repoRoot 'src\ArcProbe.Inspectors\ArcProbe.Inspectors.csproj'))
    $vfsProject = [Security.SecurityElement]::Escape(
        (Join-Path $repoRoot 'src\ArcProbe.Vfs\ArcProbe.Vfs.csproj'))

    $helperProject = @"
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net8.0</TargetFramework>
    <ImplicitUsings>enable</ImplicitUsings>
    <Nullable>enable</Nullable>
    <TreatWarningsAsErrors>true</TreatWarningsAsErrors>
  </PropertyGroup>
  <ItemGroup>
    <ProjectReference Include="$applicationProject" />
    <ProjectReference Include="$inspectorsProject" />
    <ProjectReference Include="$vfsProject" />
  </ItemGroup>
</Project>
"@

    $helperSource = @'
using System.Buffers.Binary;
using System.Globalization;
using System.Text.Json;
using ArcProbe.Application.UseCases;
using ArcProbe.Application.Workspace;
using ArcProbe.Domain.Contracts;
using ArcProbe.Domain.Diagnostics;
using ArcProbe.Inspectors.CfgBin;
using ArcProbe.Vfs.Archives;

internal static class Program
{
    private const int HeaderLength = 72;
    private const string SkillSuffix = "skill_text_ja.cfg.bin";
    private const string CharaSuffix = "chara_base_0.04c.cfg.bin";

    public static async Task<int> Main(string[] args)
    {
        if (args.Length != 2)
        {
            return Fail("ARGUMENT_COUNT");
        }

        var archivePath = args[0];
        var temporaryRoot = args[1];
        try
        {
            var profilePath = Path.Combine(temporaryRoot, "verification.profile.json");
            await WriteProfileAsync(profilePath, archivePath, temporaryRoot);

            IArchiveDirectory archive = await ArchiveDirectoryFactory.OpenAsync(
                archivePath,
                CancellationToken.None);
            var isRealArchive = archive is Arc0VfsReader { IsRealFormat: true };
            WriteBoolean("archive.is_real", isRealArchive);
            if (!isRealArchive)
            {
                return Fail("ARCHIVE_NOT_REAL");
            }

            var header = await ReadHeaderAsync(archivePath);
            WriteHeader(header);

            var virtualPaths = archive.VirtualPaths;
            WriteCount("archive.virtual_path_count", virtualPaths.Count);
            WriteCount(
                "archive.cfg_bin_path_count",
                virtualPaths.Count(path => path.EndsWith(".cfg.bin", StringComparison.OrdinalIgnoreCase)));
            WriteCount(
                "archive.xi_path_count",
                virtualPaths.Count(path => path.EndsWith(".xi", StringComparison.OrdinalIgnoreCase)));
            WriteCount(
                "archive.xa_path_count",
                virtualPaths.Count(path => path.EndsWith(".xa", StringComparison.OrdinalIgnoreCase)));

            var pathAssertionRegressionPassed = VirtualPathAssertionRegressionPassed();
            WriteBoolean("archive.virtual_path_assertion_regression", pathAssertionRegressionPassed);
            if (!pathAssertionRegressionPassed)
            {
                return Fail("VIRTUAL_PATH_ASSERTION_REGRESSION");
            }

            var allPathsAreNormalizedRelative = virtualPaths.All(IsNormalizedRelativePath);
            WriteBoolean("archive.virtual_paths_are_normalized_relative", allPathsAreNormalizedRelative);
            if (!allPathsAreNormalizedRelative)
            {
                return Fail("VIRTUAL_PATH_NORMALIZATION");
            }

            var skillTargets = SelectTargets(virtualPaths, SkillSuffix);
            var charaTargets = SelectTargets(virtualPaths, CharaSuffix);
            WriteCount("cfg.targets.skill_text_ja_count", skillTargets.Length);
            WriteCount("cfg.targets.chara_base_0_04c_count", charaTargets.Length);
            var targets = skillTargets
                .Concat(charaTargets)
                .Distinct(StringComparer.Ordinal)
                .Order(StringComparer.Ordinal)
                .ToArray();
            WriteCount("cfg.targets.distinct_count", targets.Length);
            WriteBoolean("cfg.targets.skill_text_ja_present", skillTargets.Length > 0);
            WriteBoolean("cfg.targets.chara_base_0_04c_present", charaTargets.Length > 0);
            if (skillTargets.Length == 0 || charaTargets.Length == 0)
            {
                return Fail("EXPECTED_CFG_TARGET_MISSING");
            }

            var boundedOpenCount = 0;
            var parseCount = 0;
            var formatCount = 0;
            var statusCount = 0;
            var checksumCount = 0;
            var issueCount = 0;
            var issueCodes = new Dictionary<string, int>(StringComparer.Ordinal);
            var codec = new Level5CfgBinaryCodec();
            foreach (var target in targets)
            {
                var bytes = await ReadTargetAsync(archive, target);
                boundedOpenCount++;

                var document = codec.Parse(bytes);
                var formatValid = document.Format == CfgBinFormat.Level5;
                var statusValid = document.ParseStatus.CanLintEntries;
                var checksumValid = document.Checksum is not null;
                formatCount += formatValid ? 1 : 0;
                statusCount += statusValid ? 1 : 0;
                checksumCount += checksumValid ? 1 : 0;
                parseCount += formatValid && statusValid && checksumValid && document.StructuralIssues.Count == 0
                    ? 1
                    : 0;
                issueCount += document.StructuralIssues.Count;
                foreach (var issue in document.StructuralIssues)
                {
                    issueCodes[issue.Code] = issueCodes.GetValueOrDefault(issue.Code) + 1;
                }
            }

            WriteCount("cfg.parse.checked_count", targets.Length);
            WriteCount("cfg.parse.bounded_open_count", boundedOpenCount);
            WriteCount("cfg.parse.level5_format_count", formatCount);
            WriteCount("cfg.parse.entries_lintable_count", statusCount);
            WriteCount("cfg.parse.checksum_metadata_count", checksumCount);
            WriteCount("cfg.parse.structural_issue_count", issueCount);
            WriteCount("cfg.parse.success_count", parseCount);
            foreach (var issue in issueCodes.OrderBy(pair => pair.Key, StringComparer.Ordinal))
            {
                Console.WriteLine(
                    "cfg.parse.structural_issue_code." + issue.Key + "=" +
                    issue.Value.ToString(CultureInfo.InvariantCulture));
            }

            var lintPassed = true;
            IWorkspaceLoader workspaceLoader = new WorkspaceProfileLoader();
            var lint = new LintWorkspaceUseCase(
                workspaceLoader,
                [new CfgBinInspector()]);
            IReadOnlyVfs baseVfs = new ArchiveFileVfs(archivePath);
            foreach (var scope in new[] { LintWorkspaceRequest.CfgScope, LintWorkspaceRequest.AutoScope })
            {
                var result = await lint.ExecuteAsync(
                    new LintWorkspaceRequest(profilePath, archivePath, Scope: scope),
                    baseVfs,
                    CancellationToken.None);
                lintPassed &= WriteLintResult(scope, result);
            }

            WriteBoolean("cfg.parse.succeeded", parseCount == targets.Length);
            WriteBoolean("cfg.lint.succeeded", lintPassed);
            if (parseCount != targets.Length || !lintPassed)
            {
                return Fail("CFG_VERIFICATION_FAILED");
            }

            Console.WriteLine("verification.helper_result=PASS");
            return 0;
        }
        catch (ArchiveFormatException exception)
        {
            Console.WriteLine("verification.diagnostic_code=" + exception.Code);
            return Fail("ARCHIVE_FORMAT");
        }
        catch (FileNotFoundException)
        {
            return Fail("INPUT_NOT_FOUND");
        }
        catch (UnauthorizedAccessException)
        {
            return Fail("INPUT_ACCESS_DENIED");
        }
        catch (IOException)
        {
            return Fail("INPUT_IO_FAILURE");
        }
        catch (Exception)
        {
            return Fail("UNEXPECTED_FAILURE");
        }
    }

    private static async Task WriteProfileAsync(
        string profilePath,
        string archivePath,
        string temporaryRoot)
    {
        var profile = new
        {
            profileName = "arcprobe-real-format-verification",
            titleIds = new[] { "0004000000000000" },
            paths = new
            {
                vanillaFaPath = archivePath,
                vanillaCodeBinPath = Path.Combine(temporaryRoot, "code.bin"),
                vanillaExheaderPath = Path.Combine(temporaryRoot, "code.exheader"),
                modFaPath = (string?)null,
                modCodeIpsPath = (string?)null,
                cacheDir = Path.Combine(temporaryRoot, "cache"),
                schemaDir = Path.Combine(temporaryRoot, "schema"),
            },
            externalTools = new
            {
                rizinExe = (string?)null,
                ghidraHeadlessBat = (string?)null,
                armGdbExe = (string?)null,
                xtractQueryExe = (string?)null,
            },
            gdbStub = new
            {
                host = "127.0.0.1",
                port = 2345,
                defaultTimeoutSec = 30,
            },
        };

        await File.WriteAllTextAsync(profilePath, JsonSerializer.Serialize(profile));
    }

    private static async Task<HeaderInfo> ReadHeaderAsync(string archivePath)
    {
        await using var stream = new FileStream(
            archivePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite,
            bufferSize: 4096,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        var header = new byte[HeaderLength];
        await stream.ReadExactlyAsync(header);
        if (!header.AsSpan(0, 4).SequenceEqual("ARC0"u8))
        {
            throw new InvalidDataException();
        }

        var directoryTable = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(4, 4));
        var directoryHashTable = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(8, 4));
        var fileTable = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(12, 4));
        var nameTable = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(16, 4));
        var dataOffset = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(20, 4));
        return new HeaderInfo(
            directoryTable,
            directoryHashTable,
            fileTable,
            nameTable,
            dataOffset,
            BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(24, 2)),
            BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(26, 2)),
            BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(28, 4)),
            BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(32, 4)),
            await ReadCompressionMethodAsync(stream, directoryTable),
            await ReadCompressionMethodAsync(stream, directoryHashTable),
            await ReadCompressionMethodAsync(stream, fileTable),
            await ReadCompressionMethodAsync(stream, nameTable));
    }

    private static async Task<int> ReadCompressionMethodAsync(FileStream stream, uint offset)
    {
        var bytes = new byte[4];
        stream.Position = offset;
        await stream.ReadExactlyAsync(bytes);
        return (int)(BinaryPrimitives.ReadUInt32LittleEndian(bytes) & 0x7u);
    }

    private static void WriteHeader(HeaderInfo header)
    {
        WriteBoolean("archive.header.is_arc0", true);
        WriteCount("archive.header.length", HeaderLength);
        WriteCount("archive.header.directory_table_offset", header.DirectoryTable);
        WriteCount("archive.header.directory_hash_table_offset", header.DirectoryHashTable);
        WriteCount("archive.header.file_table_offset", header.FileTable);
        WriteCount("archive.header.name_table_offset", header.NameTable);
        WriteCount("archive.header.data_offset", header.DataOffset);
        WriteCount("archive.header.directory_count", header.DirectoryCount);
        WriteCount("archive.header.directory_hash_count", header.DirectoryHashCount);
        WriteCount("archive.header.file_count", header.FileCount);
        WriteCount("archive.header.table_buffer_size", header.TableBufferSize);
        WriteCount("archive.table.directory_method", header.DirectoryMethod);
        WriteCount("archive.table.directory_hash_method", header.DirectoryHashMethod);
        WriteCount("archive.table.file_method", header.FileMethod);
        WriteCount("archive.table.name_method", header.NameMethod);
        WriteBoolean(
            "archive.table.methods_supported",
            header.DirectoryMethod is >= 0 and <= 4 &&
            header.DirectoryHashMethod is >= 0 and <= 4 &&
            header.FileMethod is >= 0 and <= 4 &&
            header.NameMethod is >= 0 and <= 4);
    }

    private static string[] SelectTargets(IReadOnlyList<string> paths, string suffix) =>
        paths
            .Where(path => path.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            .Order(StringComparer.Ordinal)
            .ToArray();

    private static bool IsNormalizedRelativePath(string path)
    {
        if (path.Length == 0 ||
            path[0] == '/' ||
            path[^1] == '/' ||
            path.Contains(':') ||
            path.Contains('\\'))
        {
            return false;
        }

        return path
            .Split('/')
            .All(segment => segment.Length > 0 && segment is not "." and not "..");
    }

    private static bool VirtualPathAssertionRegressionPassed()
    {
        var invalidPaths = new[]
        {
            string.Empty,
            "/rooted/file.bin",
            "trailing/",
            "../file.bin",
            "folder/../file.bin",
            "folder/./file.bin",
            "folder//file.bin",
            "folder\\file.bin",
            "C:foo",
            "folder/name:stream",
        };
        var validPaths = new[]
        {
            "file.bin",
            "folder/file.bin",
            ".hidden/file..bin",
        };

        return invalidPaths.All(path => !IsNormalizedRelativePath(path)) &&
            validPaths.All(IsNormalizedRelativePath);
    }

    private static async Task<byte[]> ReadTargetAsync(IArchiveDirectory archive, string target)
    {
        await using var stream = await archive.OpenReadAsync(target, CancellationToken.None);
        if (!stream.CanRead)
        {
            throw new IOException();
        }

        using var buffer = new MemoryStream();
        await stream.CopyToAsync(buffer, 81920);
        return buffer.ToArray();
    }

    private static bool WriteLintResult(string scope, DiagnosticResult result)
    {
        var archiveFalsePositives = result.Diagnostics.Count(
            diagnostic => diagnostic.Code == ArchiveFormatException.DiagnosticCode);
        var imageOrAnimationFalsePositives = result.Diagnostics.Count(diagnostic =>
            diagnostic.Code.StartsWith("L5-IMGC-", StringComparison.Ordinal) ||
            diagnostic.Code.StartsWith("L5-ANMC-", StringComparison.Ordinal));
        var infoCount = result.Diagnostics.Count - result.ErrorCount - result.WarningCount;
        WriteCount("lint." + scope + ".diagnostic_count", result.Diagnostics.Count);
        WriteCount("lint." + scope + ".error_count", result.ErrorCount);
        WriteCount("lint." + scope + ".warning_count", result.WarningCount);
        WriteCount("lint." + scope + ".info_count", infoCount);
        WriteCount("lint." + scope + ".archive_false_positive_count", archiveFalsePositives);
        WriteCount(
            "lint." + scope + ".imgc_anmc_false_positive_count",
            imageOrAnimationFalsePositives);
        foreach (var group in result.Diagnostics
                     .GroupBy(diagnostic => diagnostic.Code, StringComparer.Ordinal)
                     .OrderBy(group => group.Key, StringComparer.Ordinal))
        {
            Console.WriteLine(
                "lint." + scope + ".diagnostic_code." + group.Key + "=" +
                group.Count().ToString(CultureInfo.InvariantCulture));
        }

        var passed = result.ErrorCount == 0 &&
            archiveFalsePositives == 0 &&
            imageOrAnimationFalsePositives == 0;
        WriteBoolean("lint." + scope + ".succeeded", passed);
        return passed;
    }

    private static int Fail(string code)
    {
        Console.WriteLine("verification.failure_code=" + code);
        Console.WriteLine("verification.helper_result=FAIL");
        return 1;
    }

    private static void WriteBoolean(string name, bool value) =>
        Console.WriteLine(name + "=" + (value ? "true" : "false"));

    private static void WriteCount(string name, long value) =>
        Console.WriteLine(name + "=" + value.ToString(CultureInfo.InvariantCulture));

    private sealed record HeaderInfo(
        uint DirectoryTable,
        uint DirectoryHashTable,
        uint FileTable,
        uint NameTable,
        uint DataOffset,
        ushort DirectoryCount,
        ushort DirectoryHashCount,
        uint FileCount,
        uint TableBufferSize,
        int DirectoryMethod,
        int DirectoryHashMethod,
        int FileMethod,
        int NameMethod);
}
'@

    Set-Content -LiteralPath $helperProjectPath -Value $helperProject -Encoding UTF8
    Set-Content -LiteralPath $helperSourcePath -Value $helperSource -Encoding UTF8
    Set-Content -LiteralPath (Join-Path $temporaryRoot 'global.json') -Value @'
{
  "sdk": {
    "version": "8.0.425",
    "rollForward": "latestPatch",
    "allowPrerelease": false
  }
}
'@ -Encoding UTF8

    Push-Location $repoRoot
    try {
        $buildExitCode = Invoke-DotnetCaptured `
            -Arguments @(
                'build',
                $helperProjectPath,
                '--configuration',
                'Release',
                '--artifacts-path',
                $temporaryArtifactsRoot,
                '--nologo',
                '--verbosity',
                'quiet') `
            -StandardOutputPath $buildOutputPath `
            -StandardErrorPath $buildErrorPath
        $helperBuildSucceeded = $buildExitCode -eq 0

        if ($helperBuildSucceeded) {
            $helperBinaryRoot = Join-Path $temporaryArtifactsRoot 'bin'
            if (Test-Path -LiteralPath $helperBinaryRoot -PathType Container) {
                $helperDll = Get-ChildItem `
                    -LiteralPath $helperBinaryRoot `
                    -Filter 'ArcProbeRealFormatVerifier.dll' `
                    -File `
                    -Recurse |
                    Select-Object -First 1
                if ($null -ne $helperDll) {
                    $helperDllPath = $helperDll.FullName
                }
            }
        }

        if ($helperBuildSucceeded -and
            $null -ne $helperDllPath -and
            (Test-Path -LiteralPath $helperDllPath -PathType Leaf)) {
            $helperExitCode = Invoke-DotnetCaptured `
                -Arguments @($helperDllPath, $fullArchivePath, $temporaryRoot) `
                -StandardOutputPath $helperOutputPath `
                -StandardErrorPath $helperErrorPath
            Write-SanitizedHelperOutput -Path $helperOutputPath
            $helperExecutionSucceeded = $helperExitCode -eq 0
        }
        else {
            $helperBuildSucceeded = $false
        }
    }
    finally {
        Pop-Location
    }
}
catch {
    $helperExecutionSucceeded = $false
}
finally {
    if ($temporaryDirectoryCreated) {
        try {
            if (Test-Path -LiteralPath $temporaryRoot) {
                Remove-Item -LiteralPath $temporaryRoot -Recurse -Force
            }

            $temporaryCleanupSucceeded = -not (Test-Path -LiteralPath $temporaryRoot)
        }
        catch {
            $temporaryCleanupSucceeded = $false
        }

        Write-BooleanLine -Name 'helper.temporary_output_removed' -Value $temporaryCleanupSucceeded
    }
}

Write-BooleanLine -Name 'helper.build_succeeded' -Value $helperBuildSucceeded
Write-BooleanLine -Name 'helper.execution_succeeded' -Value $helperExecutionSucceeded

$lengthUnchanged = $false
$timestampUnchanged = $false
$hashUnchanged = $false
try {
    $after = Get-Item -LiteralPath $fullArchivePath
    $afterHash = (Get-FileHash -LiteralPath $fullArchivePath -Algorithm SHA256).Hash.ToLowerInvariant()
    $lengthUnchanged = [long] $after.Length -eq $beforeLength
    $timestampUnchanged = [long] $after.LastWriteTimeUtc.Ticks -eq $beforeTimestampTicks
    $hashUnchanged = [string]::Equals($afterHash, $beforeHash, [StringComparison]::Ordinal)
    Write-BooleanLine -Name 'input.readable_after' -Value $true
    Write-BooleanLine -Name 'input.length_unchanged' -Value $lengthUnchanged
    Write-BooleanLine -Name 'input.last_write_time_utc_unchanged' -Value $timestampUnchanged
    Write-Host ('input.sha256_after=' + $afterHash)
    Write-BooleanLine -Name 'input.sha256_unchanged' -Value $hashUnchanged
}
catch {
    Write-BooleanLine -Name 'input.readable_after' -Value $false
}

$verificationPassed = $helperBuildSucceeded -and
    $helperExecutionSucceeded -and
    $temporaryCleanupSucceeded -and
    $lengthUnchanged -and
    $timestampUnchanged -and
    $hashUnchanged
if ($verificationPassed) {
    Write-Host 'verification.result=PASS'
    exit 0
}

Write-Host 'verification.result=FAIL'
exit 1
