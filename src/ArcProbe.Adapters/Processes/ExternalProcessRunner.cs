using System.ComponentModel;
using System.Diagnostics;
using System.Text;

namespace ArcProbe.Adapters.Processes;

public sealed class ExternalProcessRunner : IExternalProcessRunner
{
    private const int ReadBufferSize = 8192;

    public async Task<ProcessResult> RunAsync(
        ProcessSpec specification,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(specification);
        cancellationToken.ThrowIfCancellationRequested();

        var startInfo = CreateStartInfo(specification);
        using var process = new Process { StartInfo = startInfo };
        var stopwatch = Stopwatch.StartNew();
        if (!process.Start())
        {
            throw new InvalidOperationException($"Could not start process '{specification.ExecutablePath}'.");
        }

        using var timeoutSource = new CancellationTokenSource();
        timeoutSource.CancelAfter(specification.Timeout);
        using var linkedSource = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken,
            timeoutSource.Token);

        var standardOutputTask = CaptureAsync(
            process.StandardOutput.BaseStream,
            specification.MaxCapturedBytes,
            linkedSource.Token);
        var standardErrorTask = CaptureAsync(
            process.StandardError.BaseStream,
            specification.MaxCapturedBytes,
            linkedSource.Token);

        var timedOut = false;
        try
        {
            await process.WaitForExitAsync(linkedSource.Token);
        }
        catch (OperationCanceledException) when (linkedSource.IsCancellationRequested)
        {
            timedOut = timeoutSource.IsCancellationRequested && !cancellationToken.IsCancellationRequested;
            TerminateProcessTree(process);
            await WaitForTerminationAsync(process);
        }

        var standardOutput = await standardOutputTask;
        var standardError = await standardErrorTask;
        stopwatch.Stop();

        timedOut = timedOut ||
            (timeoutSource.IsCancellationRequested && !cancellationToken.IsCancellationRequested);

        if (cancellationToken.IsCancellationRequested)
        {
            throw new OperationCanceledException(cancellationToken);
        }

        return new ProcessResult(
            process.ExitCode,
            Encoding.UTF8.GetString(standardOutput.Bytes),
            Encoding.UTF8.GetString(standardError.Bytes),
            stopwatch.Elapsed,
            timedOut,
            standardOutput.Truncated || standardError.Truncated);
    }

    private static ProcessStartInfo CreateStartInfo(ProcessSpec specification)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = specification.ExecutablePath,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };

        if (specification.WorkingDirectory is not null)
        {
            startInfo.WorkingDirectory = specification.WorkingDirectory;
        }

        foreach (var argument in specification.Arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        foreach (var entry in specification.EnvironmentOverrides)
        {
            startInfo.Environment[entry.Key] = entry.Value;
        }

        return startInfo;
    }

    private static async Task<CapturedOutput> CaptureAsync(
        Stream stream,
        int maxCapturedBytes,
        CancellationToken cancellationToken)
    {
        using var captured = new MemoryStream();
        var readBuffer = new byte[ReadBufferSize];
        var truncated = false;

        while (true)
        {
            int bytesRead;
            try
            {
                bytesRead = await stream.ReadAsync(readBuffer.AsMemory(), cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }

            if (bytesRead == 0)
            {
                break;
            }

            var remaining = maxCapturedBytes - checked((int)captured.Length);
            var bytesToCapture = Math.Min(bytesRead, remaining);
            if (bytesToCapture > 0)
            {
                captured.Write(readBuffer, 0, bytesToCapture);
            }

            if (bytesToCapture < bytesRead)
            {
                truncated = true;
            }
        }

        return new CapturedOutput(captured.ToArray(), truncated);
    }

    private static void TerminateProcessTree(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch (InvalidOperationException)
        {
        }
        catch (Win32Exception)
        {
            TryKillProcess(process);
        }
        catch (NotSupportedException)
        {
            TryKillProcess(process);
        }
    }

    private static void TryKillProcess(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill();
            }
        }
        catch (InvalidOperationException)
        {
        }
        catch (Win32Exception)
        {
        }
    }

    private static async Task WaitForTerminationAsync(Process process)
    {
        try
        {
            await process.WaitForExitAsync();
        }
        catch (InvalidOperationException)
        {
        }
    }

    private sealed record CapturedOutput(byte[] Bytes, bool Truncated);
}
