using System.Diagnostics;
using System.Text;
using ArcProbe.Adapters.Processes;

namespace ArcProbe.Adapters.Tests.Processes;

public sealed class ExternalProcessRunnerTests
{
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
}
