using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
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
        using var containment = CreateContainment(startInfo);
        using var process = new Process { StartInfo = startInfo };
        using var timeoutSource = new CancellationTokenSource();
        using var linkedSource = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken,
            timeoutSource.Token);
        using var drainSource = new CancellationTokenSource();

        Task<CapturedOutput>? standardOutputTask = null;
        Task<CapturedOutput>? standardErrorTask = null;
        CapturedOutput? standardOutputCapture = null;
        CapturedOutput? standardErrorCapture = null;
        Exception? operationFailure = null;
        Exception? cleanupFailure = null;
        var processStarted = false;
        var containmentAttached = false;
        var waitInterrupted = false;
        var stopwatch = Stopwatch.StartNew();

        try
        {
            try
            {
                if (!process.Start())
                {
                    throw new InvalidOperationException(
                        $"Could not start process '{specification.ExecutablePath}'.");
                }

                processStarted = true;
                containment.Attach(process);
                containmentAttached = true;
                timeoutSource.CancelAfter(specification.Timeout);

                standardOutputTask = CaptureAsync(
                    process.StandardOutput.BaseStream,
                    specification.MaxCapturedBytes,
                    drainSource.Token);
                standardErrorTask = CaptureAsync(
                    process.StandardError.BaseStream,
                    specification.MaxCapturedBytes,
                    drainSource.Token);

                try
                {
                    await process.WaitForExitAsync(linkedSource.Token);
                    await Task.WhenAll(standardOutputTask, standardErrorTask)
                        .WaitAsync(linkedSource.Token);
                }
                catch (OperationCanceledException) when (linkedSource.IsCancellationRequested)
                {
                    waitInterrupted = true;
                }
            }
            catch (Exception exception)
            {
                operationFailure = exception;
            }
        }
        finally
        {
            if (processStarted)
            {
                cleanupFailure = containmentAttached
                    ? containment.Terminate()
                    : TerminateUncontainedProcess(process);

                if (cleanupFailure is null)
                {
                    await WaitForProcessExitAsync(process);
                }
            }

            if (cleanupFailure is not null)
            {
                drainSource.Cancel();
            }

            if (standardOutputTask is not null && standardErrorTask is not null)
            {
                try
                {
                    var captures = await Task.WhenAll(standardOutputTask, standardErrorTask);
                    standardOutputCapture = captures[0];
                    standardErrorCapture = captures[1];
                }
                catch (Exception exception)
                {
                    operationFailure ??= exception;
                }
            }

            stopwatch.Stop();
        }

        if (cleanupFailure is not null)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                throw new OperationCanceledException(
                    "Caller cancellation completed, but process-tree cleanup failed.",
                    cleanupFailure,
                    cancellationToken);
            }

            if (operationFailure is not null)
            {
                throw new AggregateException(
                    "Process execution and process-tree cleanup both failed.",
                    operationFailure,
                    cleanupFailure);
            }

            throw new InvalidOperationException("Process-tree cleanup failed.", cleanupFailure);
        }

        if (cancellationToken.IsCancellationRequested)
        {
            throw new OperationCanceledException(cancellationToken);
        }

        if (operationFailure is not null)
        {
            ExceptionDispatchInfo.Capture(operationFailure).Throw();
        }

        var timedOut = waitInterrupted &&
            timeoutSource.IsCancellationRequested &&
            !cancellationToken.IsCancellationRequested;
        return new ProcessResult(
            process.ExitCode,
            Encoding.UTF8.GetString(
                (standardOutputCapture ?? throw new InvalidOperationException("Standard output was not captured."))
                    .Bytes),
            Encoding.UTF8.GetString(
                (standardErrorCapture ?? throw new InvalidOperationException("Standard error was not captured."))
                    .Bytes),
            stopwatch.Elapsed,
            timedOut,
            standardOutputCapture.Truncated || standardErrorCapture.Truncated);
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

    private static IProcessContainment CreateContainment(ProcessStartInfo startInfo)
    {
        return OperatingSystem.IsWindows()
            ? WindowsJobContainment.Create()
            : new UnixProcessGroupContainment(startInfo);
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

    private static Exception? TerminateUncontainedProcess(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }

            return null;
        }
        catch (Exception exception)
        {
            return exception;
        }
    }

    private static async Task WaitForProcessExitAsync(Process process)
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

    private interface IProcessContainment : IDisposable
    {
        void Attach(Process process);

        Exception? Terminate();
    }

    private sealed class WindowsJobContainment : IProcessContainment
    {
        private const uint KillOnJobClose = 0x00002000;
        private IntPtr _jobHandle;

        private WindowsJobContainment(IntPtr jobHandle)
        {
            _jobHandle = jobHandle;
        }

        public static WindowsJobContainment Create()
        {
            var jobHandle = NativeMethods.CreateJobObject(IntPtr.Zero, null);
            if (jobHandle == IntPtr.Zero)
            {
                throw new Win32Exception(
                    Marshal.GetLastPInvokeError(),
                    "Could not create the process job object.");
            }

            var information = new JobObjectExtendedLimitInformation();
            information.BasicLimitInformation.LimitFlags = KillOnJobClose;
            if (!NativeMethods.SetInformationJobObject(
                    jobHandle,
                    JobObjectExtendedLimitInformation.InfoClass,
                    ref information,
                    (uint)Marshal.SizeOf<JobObjectExtendedLimitInformation>()))
            {
                var error = Marshal.GetLastPInvokeError();
                NativeMethods.CloseHandle(jobHandle);
                throw new Win32Exception(error, "Could not configure the process job object.");
            }

            return new WindowsJobContainment(jobHandle);
        }

        public void Attach(Process process)
        {
            if (!NativeMethods.AssignProcessToJobObject(_jobHandle, process.Handle))
            {
                throw new Win32Exception(
                    Marshal.GetLastPInvokeError(),
                    "Could not assign the process to its job object.");
            }
        }

        public Exception? Terminate()
        {
            if (_jobHandle == IntPtr.Zero)
            {
                return null;
            }

            var jobHandle = _jobHandle;
            _jobHandle = IntPtr.Zero;
            if (NativeMethods.CloseHandle(jobHandle))
            {
                return null;
            }

            return new Win32Exception(
                Marshal.GetLastPInvokeError(),
                "Could not close the process job object.");
        }

        public void Dispose()
        {
            _ = Terminate();
        }
    }

    private sealed class UnixProcessGroupContainment : IProcessContainment
    {
        private const int SigKill = 9;
        private const int NoSuchProcess = 3;
        private int _processGroupId;

        public UnixProcessGroupContainment(ProcessStartInfo startInfo)
        {
            var setsidPath = new[] { "/usr/bin/setsid", "/bin/setsid" }
                .FirstOrDefault(File.Exists)
                ?? throw new PlatformNotSupportedException(
                    "Process-tree containment requires the setsid executable on Unix.");

            var originalExecutable = startInfo.FileName;
            startInfo.FileName = setsidPath;
            startInfo.ArgumentList.Insert(0, originalExecutable);
        }

        public void Attach(Process process)
        {
            _processGroupId = process.Id;
        }

        public Exception? Terminate()
        {
            if (_processGroupId == 0)
            {
                return null;
            }

            var processGroupId = _processGroupId;
            _processGroupId = 0;
            if (NativeMethods.Kill(-processGroupId, SigKill) == 0)
            {
                return null;
            }

            var error = Marshal.GetLastPInvokeError();
            return error == NoSuchProcess
                ? null
                : new Win32Exception(error, "Could not terminate the process group.");
        }

        public void Dispose()
        {
            _ = Terminate();
        }
    }

    private static class NativeMethods
    {
        [DllImport("kernel32.dll", EntryPoint = "CreateJobObjectW", ExactSpelling = true, SetLastError = true)]
        internal static extern IntPtr CreateJobObject(IntPtr jobAttributes, string? name);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool SetInformationJobObject(
            IntPtr jobHandle,
            int informationClass,
            ref JobObjectExtendedLimitInformation information,
            uint informationLength);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool AssignProcessToJobObject(IntPtr jobHandle, IntPtr processHandle);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool CloseHandle(IntPtr handle);

        [DllImport("libc", EntryPoint = "kill", SetLastError = true)]
        internal static extern int Kill(int processId, int signal);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JobObjectBasicLimitInformation
    {
        internal long PerProcessUserTimeLimit;
        internal long PerJobUserTimeLimit;
        internal uint LimitFlags;
        internal UIntPtr MinimumWorkingSetSize;
        internal UIntPtr MaximumWorkingSetSize;
        internal uint ActiveProcessLimit;
        internal UIntPtr Affinity;
        internal uint PriorityClass;
        internal uint SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IoCounters
    {
        internal ulong ReadOperationCount;
        internal ulong WriteOperationCount;
        internal ulong OtherOperationCount;
        internal ulong ReadTransferCount;
        internal ulong WriteTransferCount;
        internal ulong OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JobObjectExtendedLimitInformation
    {
        internal const int InfoClass = 9;

        internal JobObjectBasicLimitInformation BasicLimitInformation;
        internal IoCounters IoInfo;
        internal UIntPtr ProcessMemoryLimit;
        internal UIntPtr JobMemoryLimit;
        internal UIntPtr PeakProcessMemoryUsed;
        internal UIntPtr PeakJobMemoryUsed;
    }
}
