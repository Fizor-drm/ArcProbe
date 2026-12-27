using System.Diagnostics;
using System.Text;
using ArcProbe.Adapters.Processes;

namespace ArcProbe.Adapters.Tests.Processes;

public sealed class ExternalProcessRunnerTests
{
    [Fact]
    public async Task StartSessionAsync_ExchangesInteractiveInputAndHasIdempotentTermination()
    {
        var directory = CreateTemporaryDirectory();
        try
        {
            var scriptPath = await CreateScriptAsync(
                directory,
                "$line = [Console]::In.ReadLine()\n" +
                "[Console]::Out.WriteLine('echo:' + $line)\n" +
                "[Console]::Out.Flush()\n" +
                "Start-Sleep -Seconds 30\n",
                "IFS= read -r line\nprintf 'echo:%s\\n' \"$line\"\nsleep 30\n");
            var specification = CreateSpecification(
                scriptPath,
                TimeSpan.FromSeconds(10),
                maxCapturedBytes: 1024);
            var runner = new ExternalProcessRunner();

            await using var session = await runner.StartSessionAsync(specification);
            string? response;
            using (var input = new StreamWriter(
                       session.StandardInput,
                       new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
                       bufferSize: 1024,
                       leaveOpen: true)
            {
                AutoFlush = true,
                NewLine = "\n",
            })
            using (var output = new StreamReader(
                       session.StandardOutput,
                       Encoding.UTF8,
                       detectEncodingFromByteOrderMarks: false,
                       bufferSize: 1024,
                       leaveOpen: true))
            {
                await input.WriteLineAsync("interactive-value");
                response = await output.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(5));
            }

            var firstTermination = session.TerminateAsync();
            var secondTermination = session.TerminateAsync();
            await Task.WhenAll(firstTermination, secondTermination);

            Assert.Equal("echo:interactive-value", response);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task RunAsync_PreservesSeparateArgumentsAndCapturesExitCodeAndStreams()
    {
        var directory = CreateTemporaryDirectory();
        try
        {
            var scriptPath = await CreateScriptAsync(
                directory,
                "[Console]::Out.Write(($args -join '|'))\n[Console]::Error.Write('stderr-value')\nexit 7\n",
                "printf '%s' \"$1|$2\"\nprintf '%s' 'stderr-value' >&2\nexit 7\n");
            var specification = CreateSpecification(
                scriptPath,
                TimeSpan.FromSeconds(10),
                maxCapturedBytes: 1024,
                "alpha beta",
                "literal;value");

            var result = await new ExternalProcessRunner().RunAsync(specification);

            Assert.Equal("alpha beta|literal;value", result.StandardOutput);
            Assert.Equal("stderr-value", result.StandardError);
            Assert.Equal(7, result.ExitCode);
            Assert.False(result.TimedOut);
            Assert.False(result.OutputTruncated);
            Assert.True(result.Duration >= TimeSpan.Zero);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task RunAsync_CompletesShortLivedProcessWithoutContainmentRace()
    {
        var specification = OperatingSystem.IsWindows()
            ? new ProcessSpec(
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "cmd.exe"),
                ["/d", "/c", "echo", "%ARCPROBE_TEST_VALUE%"],
                environmentOverrides: new Dictionary<string, string>
                {
                    ["ARCPROBE_TEST_VALUE"] = "short-lived-output",
                },
                timeout: TimeSpan.FromSeconds(10),
                maxCapturedBytes: 1024)
            : new ProcessSpec(
                "/usr/bin/printenv",
                ["ARCPROBE_TEST_VALUE"],
                environmentOverrides: new Dictionary<string, string>
                {
                    ["ARCPROBE_TEST_VALUE"] = "short-lived-output",
                },
                timeout: TimeSpan.FromSeconds(10),
                maxCapturedBytes: 1024);

        var result = await new ExternalProcessRunner().RunAsync(specification);

        Assert.Equal(0, result.ExitCode);
        Assert.False(result.TimedOut);
        Assert.Equal("short-lived-output", result.StandardOutput.Trim());
    }

    [Fact]
    public async Task RunAsync_TerminatesProcessAfterTimeout()
    {
        var directory = CreateTemporaryDirectory();
        try
        {
            var scriptPath = await CreateScriptAsync(
                directory,
                "Start-Sleep -Seconds 10\n",
                "sleep 10\n");
            var specification = CreateSpecification(
                scriptPath,
                TimeSpan.FromMilliseconds(50),
                maxCapturedBytes: 1024);

            var result = await new ExternalProcessRunner().RunAsync(specification);

            Assert.True(result.TimedOut);
            Assert.True(result.Duration < TimeSpan.FromSeconds(5));
            Assert.Equal(string.Empty, result.StandardOutput);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task RunAsync_CapsCapturedStandardOutputWhileDrainingTheStream()
    {
        var directory = CreateTemporaryDirectory();
        try
        {
            var scriptPath = await CreateScriptAsync(
                directory,
                "[Console]::Out.Write(('x' * 4096))\n",
                "i=0\nwhile [ \"$i\" -lt 4096 ]; do printf x; i=$((i+1)); done\n");
            var specification = CreateSpecification(
                scriptPath,
                TimeSpan.FromSeconds(10),
                maxCapturedBytes: 64);

            var result = await new ExternalProcessRunner().RunAsync(specification);

            Assert.Equal(0, result.ExitCode);
            Assert.False(result.TimedOut);
            Assert.True(result.OutputTruncated);
            Assert.Equal(64, Encoding.UTF8.GetByteCount(result.StandardOutput));
            Assert.Equal(new string('x', 64), result.StandardOutput);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task RunAsync_TimeoutTerminatesDescendantHoldingRedirectedStreamAndDrainsOutput()
    {
        var directory = CreateTemporaryDirectory();
        int? descendantProcessId = null;
        try
        {
            var fixture = await CreateDescendantFixtureAsync(directory);
            var specification = CreateSpecification(
                fixture.ParentScriptPath,
                TimeSpan.FromSeconds(5),
                maxCapturedBytes: 4096,
                fixture.ChildScriptPath,
                fixture.PidFilePath,
                fixture.ReadyFilePath,
                fixture.ParentPidFilePath);

            var result = await new ExternalProcessRunner().RunAsync(specification);
            descendantProcessId = ReadProcessId(fixture.PidFilePath);

            Assert.True(result.TimedOut);
            Assert.Contains("parent-output", result.StandardOutput);
            Assert.Contains("descendant-output", result.StandardOutput);
            Assert.False(IsProcessRunning(descendantProcessId.Value));
        }
        finally
        {
            if (descendantProcessId is not null)
            {
                TerminateProcessForCleanup(descendantProcessId.Value);
            }

            Directory.Delete(directory, recursive: true);
        }
    }

    [Fact]
    public async Task RunAsync_CallerCancellationTerminatesDescendantHoldingRedirectedStream()
    {
        var directory = CreateTemporaryDirectory();
        int? descendantProcessId = null;
        try
        {
            var fixture = await CreateDescendantFixtureAsync(directory);
            var specification = CreateSpecification(
                fixture.ParentScriptPath,
                TimeSpan.FromSeconds(30),
                maxCapturedBytes: 4096,
                fixture.ChildScriptPath,
                fixture.PidFilePath,
                fixture.ReadyFilePath,
                fixture.ParentPidFilePath);
            using var cancellationSource = new CancellationTokenSource();

            var runTask = new ExternalProcessRunner().RunAsync(specification, cancellationSource.Token);
            descendantProcessId = await WaitForProcessIdAsync(fixture.PidFilePath);
            var parentProcessId = await WaitForProcessIdAsync(fixture.ParentPidFilePath);
            await WaitForFileAsync(fixture.ReadyFilePath);
            await WaitForProcessExitAsync(parentProcessId);
            cancellationSource.Cancel();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => runTask);
            Assert.False(IsProcessRunning(descendantProcessId.Value));
        }
        finally
        {
            if (descendantProcessId is not null)
            {
                TerminateProcessForCleanup(descendantProcessId.Value);
            }

            Directory.Delete(directory, recursive: true);
        }
    }

    private static string CreateTemporaryDirectory()
    {
        var path = Path.Combine(
            Path.GetTempPath(),
            $"ArcProbe.ProcessTests.{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
    }

    private static async Task<string> CreateScriptAsync(
        string directory,
        string windowsContents,
        string unixContents)
    {
        var isWindows = OperatingSystem.IsWindows();
        var path = Path.Combine(directory, isWindows ? "process-test.ps1" : "process-test.sh");
        await File.WriteAllTextAsync(
            path,
            isWindows ? windowsContents : unixContents,
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        return path;
    }

    private static async Task<DescendantFixture> CreateDescendantFixtureAsync(string directory)
    {
        var isWindows = OperatingSystem.IsWindows();
        var parentScriptPath = Path.Combine(
            directory,
            isWindows ? "descendant-parent.ps1" : "descendant-parent.sh");
        var childScriptPath = Path.Combine(
            directory,
            isWindows ? "descendant-child.ps1" : "descendant-child.sh");
        var pidFilePath = Path.Combine(directory, "descendant.pid");
        var parentPidFilePath = Path.Combine(directory, "parent.pid");
        var readyFilePath = Path.Combine(directory, "descendant.ready");

        var windowsParent =
            "param([string]$ChildScript, [string]$PidFile, [string]$ReadyFile, [string]$ParentPidFile)\n" +
            "$childArguments = @('-NoLogo', '-NoProfile', '-NonInteractive', '-File', " +
            "('\"' + $ChildScript + '\"'), $ReadyFile)\n" +
            "$child = Start-Process -FilePath (Join-Path $PSHOME 'powershell.exe') " +
            "-ArgumentList $childArguments -PassThru -NoNewWindow\n" +
            "[IO.File]::WriteAllText($PidFile, [string]$child.Id)\n" +
            "[IO.File]::WriteAllText($ParentPidFile, [string]$PID)\n" +
            "while (-not (Test-Path -LiteralPath $ReadyFile)) { Start-Sleep -Milliseconds 20 }\n" +
            "[Console]::Out.Write('parent-output')\n" +
            "[Console]::Out.Flush()\n" +
            "exit 0\n";
        var windowsChild =
            "param([string]$ReadyFile)\n" +
            "[Console]::Out.Write('descendant-output')\n" +
            "[Console]::Out.Flush()\n" +
            "[IO.File]::WriteAllText($ReadyFile, 'ready')\n" +
            "Start-Sleep -Seconds 60\n";
        var unixParent =
            "child_script=$1\n" +
            "pid_file=$2\n" +
            "ready_file=$3\n" +
            "parent_pid_file=$4\n" +
            "/bin/sh \"$child_script\" \"$ready_file\" &\n" +
            "printf '%s' \"$!\" > \"$pid_file\"\n" +
            "printf '%s' \"$$\" > \"$parent_pid_file\"\n" +
            "while [ ! -f \"$ready_file\" ]; do sleep 0.02; done\n" +
            "printf '%s' 'parent-output'\n" +
            "exit 0\n";
        var unixChild =
            "ready_file=$1\n" +
            "printf '%s' 'descendant-output'\n" +
            "printf '%s' 'ready' > \"$ready_file\"\n" +
            "sleep 60\n";

        await File.WriteAllTextAsync(
            parentScriptPath,
            isWindows ? windowsParent : unixParent,
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        await File.WriteAllTextAsync(
            childScriptPath,
            isWindows ? windowsChild : unixChild,
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        return new DescendantFixture(
            parentScriptPath,
            childScriptPath,
            pidFilePath,
            readyFilePath,
            parentPidFilePath);
    }

    private static async Task<int> WaitForProcessIdAsync(string pidFilePath)
    {
        await WaitForFileAsync(pidFilePath);
        return ReadProcessId(pidFilePath);
    }

    private static async Task WaitForFileAsync(string path)
    {
        var deadline = Stopwatch.GetTimestamp() + Stopwatch.Frequency * 5;
        while (!File.Exists(path))
        {
            if (Stopwatch.GetTimestamp() >= deadline)
            {
                throw new TimeoutException($"Timed out waiting for test fixture file '{path}'.");
            }

            await Task.Delay(20);
        }
    }

    private static async Task WaitForProcessExitAsync(int processId)
    {
        var deadline = Stopwatch.GetTimestamp() + Stopwatch.Frequency * 5;
        while (IsProcessRunning(processId))
        {
            if (Stopwatch.GetTimestamp() >= deadline)
            {
                throw new TimeoutException($"Timed out waiting for process {processId} to exit.");
            }

            await Task.Delay(20);
        }
    }

    private static int ReadProcessId(string pidFilePath)
    {
        var text = File.ReadAllText(pidFilePath).Trim();
        Assert.True(int.TryParse(text, out var processId), $"Invalid descendant process id '{text}'.");
        return processId;
    }

    private static bool IsProcessRunning(int processId)
    {
        try
        {
            using var process = Process.GetProcessById(processId);
            return !process.HasExited;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    private static void TerminateProcessForCleanup(int processId)
    {
        try
        {
            using var process = Process.GetProcessById(processId);
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                process.WaitForExit(5000);
            }
        }
        catch (ArgumentException)
        {
        }
        catch (InvalidOperationException)
        {
        }
    }

    private static ProcessSpec CreateSpecification(
        string scriptPath,
        TimeSpan timeout,
        int maxCapturedBytes,
        params string[] arguments)
    {
        string executablePath;
        var processArguments = new List<string>();

        if (OperatingSystem.IsWindows())
        {
            executablePath = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.System),
                "WindowsPowerShell",
                "v1.0",
                "powershell.exe");
            processArguments.AddRange(
            [
                "-NoLogo",
                "-NoProfile",
                "-NonInteractive",
                "-ExecutionPolicy",
                "Bypass",
                "-File",
                scriptPath,
            ]);
        }
        else
        {
            executablePath = "/bin/sh";
            processArguments.Add(scriptPath);
        }

        processArguments.AddRange(arguments);
        return new ProcessSpec(
            executablePath,
            processArguments,
            timeout: timeout,
            maxCapturedBytes: maxCapturedBytes);
    }

    private sealed record DescendantFixture(
        string ParentScriptPath,
        string ChildScriptPath,
        string PidFilePath,
        string ReadyFilePath,
        string ParentPidFilePath);
}
