using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace ArcProbe.Adapters.Processes;

public sealed class ExternalProcessRunner : IExternalProcessRunner, IExternalProcessSessionFactory
{
    private const int ReadBufferSize = 8192;

    public async Task<ProcessResult> RunAsync(
        ProcessSpec specification,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(specification);
        cancellationToken.ThrowIfCancellationRequested();

        var startInfo = CreateStartInfo(specification, redirectStandardInput: false);
        using var timeoutSource = new CancellationTokenSource();
        using var linkedSource = CancellationTokenSource.CreateLinkedTokenSource(
            cancellationToken,
            timeoutSource.Token);
        using var drainSource = new CancellationTokenSource();

        IContainedProcess? process = null;
        Task<CapturedOutput>? standardOutputTask = null;
        Task<CapturedOutput>? standardErrorTask = null;
        CapturedOutput? standardOutputCapture = null;
        CapturedOutput? standardErrorCapture = null;
        int? exitCode = null;
        Exception? operationFailure = null;
        Exception? cleanupFailure = null;
        var waitInterrupted = false;
        var stopwatch = Stopwatch.StartNew();

        try
        {
            try
            {
                process = StartContainedProcess(startInfo);
                timeoutSource.CancelAfter(specification.Timeout);

                standardOutputTask = CaptureAsync(
                    process.StandardOutput,
                    specification.MaxCapturedBytes,
                    drainSource.Token);
                standardErrorTask = CaptureAsync(
                    process.StandardError,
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
            if (process is not null)
            {
                cleanupFailure = process.Terminate();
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

            if (process is not null && cleanupFailure is null)
            {
                try
                {
                    exitCode = process.ExitCode;
                }
                catch (Exception exception)
                {
                    operationFailure ??= exception;
                }
            }

            if (process is not null)
            {
                try
                {
                    process.Dispose();
                }
                catch (Exception exception)
                {
                    cleanupFailure ??= exception;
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
            exitCode ?? throw new InvalidOperationException("The process exit code was not captured."),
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

    public Task<IExternalProcessSession> StartSessionAsync(
        ProcessSpec specification,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(specification);
        cancellationToken.ThrowIfCancellationRequested();

        var process = StartContainedProcess(
            CreateStartInfo(specification, redirectStandardInput: true));
        return Task.FromResult<IExternalProcessSession>(new ContainedProcessSession(process));
    }

    private static ProcessStartInfo CreateStartInfo(
        ProcessSpec specification,
        bool redirectStandardInput)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = specification.ExecutablePath,
            UseShellExecute = false,
            RedirectStandardInput = redirectStandardInput,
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

    private static IContainedProcess StartContainedProcess(ProcessStartInfo startInfo)
    {
        return OperatingSystem.IsWindows()
            ? WindowsContainedProcess.Start(startInfo)
            : UnixProcessGroupContainedProcess.Start(startInfo);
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

    private static async Task WaitForProcessExitAsync(IContainedProcess process)
    {
        try
        {
            await process.WaitForExitAsync(CancellationToken.None);
        }
        catch (InvalidOperationException)
        {
        }
    }

    private sealed record CapturedOutput(byte[] Bytes, bool Truncated);

    private interface IContainedProcess : IDisposable
    {
        Stream StandardInput { get; }

        Stream StandardOutput { get; }

        Stream StandardError { get; }

        int ExitCode { get; }

        Task WaitForExitAsync(CancellationToken cancellationToken);

        Exception? Terminate();
    }

    private sealed class ContainedProcessSession : IExternalProcessSession
    {
        private readonly object _terminationGate = new();
        private IContainedProcess? _process;
        private Task? _terminationTask;

        public ContainedProcessSession(IContainedProcess process)
        {
            _process = process;
            StandardInput = process.StandardInput;
            StandardOutput = process.StandardOutput;
            StandardError = process.StandardError;
        }

        public Stream StandardInput { get; }

        public Stream StandardOutput { get; }

        public Stream StandardError { get; }

        public Task TerminateAsync()
        {
            lock (_terminationGate)
            {
                return _terminationTask ??= TerminateCoreAsync();
            }
        }

        public ValueTask DisposeAsync()
        {
            return new ValueTask(TerminateAsync());
        }

        private async Task TerminateCoreAsync()
        {
            var process = Interlocked.Exchange(ref _process, null)
                ?? throw new InvalidOperationException("The process session is unavailable.");
            var cleanupFailure = process.Terminate();
            if (cleanupFailure is null)
            {
                await WaitForProcessExitAsync(process);
            }

            process.Dispose();
            if (cleanupFailure is not null)
            {
                ExceptionDispatchInfo.Capture(cleanupFailure).Throw();
            }
        }
    }

    private sealed class UnixProcessGroupContainedProcess : IContainedProcess
    {
        private const int SigKill = 9;
        private const int NoSuchProcess = 3;
        private readonly Process _process;
        private readonly Stream _standardInput;
        private int _processGroupId;

        private UnixProcessGroupContainedProcess(
            Process process,
            int processGroupId,
            Stream standardInput)
        {
            _process = process;
            _processGroupId = processGroupId;
            _standardInput = standardInput;
        }

        public Stream StandardOutput => _process.StandardOutput.BaseStream;

        public Stream StandardInput => _standardInput;

        public Stream StandardError => _process.StandardError.BaseStream;

        public int ExitCode => _process.ExitCode;

        public static UnixProcessGroupContainedProcess Start(ProcessStartInfo startInfo)
        {
            var setsidPath = new[] { "/usr/bin/setsid", "/bin/setsid" }
                .FirstOrDefault(File.Exists)
                ?? throw new PlatformNotSupportedException(
                    "Process-tree containment requires the setsid executable on Unix.");

            var originalExecutable = startInfo.FileName;
            startInfo.FileName = setsidPath;
            startInfo.ArgumentList.Insert(0, originalExecutable);

            var process = new Process { StartInfo = startInfo };
            try
            {
                if (!process.Start())
                {
                    throw new InvalidOperationException(
                        $"Could not start process '{originalExecutable}'.");
                }

                var standardInput = startInfo.RedirectStandardInput
                    ? process.StandardInput.BaseStream
                    : Stream.Null;
                return new UnixProcessGroupContainedProcess(process, process.Id, standardInput);
            }
            catch
            {
                process.Dispose();
                throw;
            }
        }

        public Task WaitForExitAsync(CancellationToken cancellationToken)
        {
            return _process.WaitForExitAsync(cancellationToken);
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
            _process.Dispose();
        }
    }

    private sealed class WindowsContainedProcess : IContainedProcess
    {
        private const uint CreateSuspended = 0x00000004;
        private const uint CreateUnicodeEnvironment = 0x00000400;
        private const uint CreateNoWindow = 0x08000000;
        private const uint HandleFlagInherit = 0x00000001;
        private const uint GenericRead = 0x80000000;
        private const uint FileShareRead = 0x00000001;
        private const uint FileShareWrite = 0x00000002;
        private const uint OpenExisting = 3;
        private const uint StartfUseShowWindow = 0x00000001;
        private const uint StartfUseStdHandles = 0x00000100;
        private const uint WaitObject0 = 0;
        private const uint WaitTimeout = 0x00000102;
        private const uint WaitFailed = 0xFFFFFFFF;
        private const uint KillOnJobClose = 0x00002000;
        private const int PollIntervalMilliseconds = 50;
        private readonly Stream _standardOutput;
        private readonly Stream _standardError;
        private readonly Stream _standardInput;
        private IntPtr _processHandle;
        private IntPtr _jobHandle;

        private WindowsContainedProcess(
            IntPtr jobHandle,
            IntPtr processHandle,
            Stream standardInput,
            Stream standardOutput,
            Stream standardError)
        {
            _jobHandle = jobHandle;
            _processHandle = processHandle;
            _standardInput = standardInput;
            _standardOutput = standardOutput;
            _standardError = standardError;
        }

        public Stream StandardOutput => _standardOutput;

        public Stream StandardInput => _standardInput;

        public Stream StandardError => _standardError;

        public int ExitCode
        {
            get
            {
                if (!NativeMethods.GetExitCodeProcess(_processHandle, out var exitCode))
                {
                    throw new Win32Exception(
                        Marshal.GetLastPInvokeError(),
                        "Could not read the process exit code.");
                }

                return unchecked((int)exitCode);
            }
        }

        public static WindowsContainedProcess Start(ProcessStartInfo startInfo)
        {
            var jobHandle = IntPtr.Zero;
            var standardInputRead = IntPtr.Zero;
            var standardInputWrite = IntPtr.Zero;
            var standardOutputRead = IntPtr.Zero;
            var standardOutputWrite = IntPtr.Zero;
            var standardErrorRead = IntPtr.Zero;
            var standardErrorWrite = IntPtr.Zero;
            var nullDevice = IntPtr.Zero;
            var environmentHandle = default(GCHandle);
            var processInformation = default(ProcessInformation);
            Stream? standardInputStream = null;
            FileStream? standardOutputStream = null;
            FileStream? standardErrorStream = null;
            try
            {
                jobHandle = CreateJobObject();
                var securityAttributes = new SecurityAttributes
                {
                    Length = (uint)Marshal.SizeOf<SecurityAttributes>(),
                    InheritHandle = 1,
                };

                if (startInfo.RedirectStandardInput)
                {
                    if (!NativeMethods.CreatePipe(
                            out standardInputRead,
                            out standardInputWrite,
                            ref securityAttributes,
                            0))
                    {
                        throw new Win32Exception(
                            Marshal.GetLastPInvokeError(),
                            "Could not create the standard input pipe.");
                    }

                    SetHandleNonInheritable(standardInputWrite);
                }
                else
                {
                    nullDevice = NativeMethods.CreateFile(
                        "NUL",
                        GenericRead,
                        FileShareRead | FileShareWrite,
                        ref securityAttributes,
                        OpenExisting,
                        0,
                        IntPtr.Zero);
                    if (nullDevice == new IntPtr(-1))
                    {
                        throw new Win32Exception(
                            Marshal.GetLastPInvokeError(),
                            "Could not open the NUL input device.");
                    }
                }

                if (!NativeMethods.CreatePipe(
                        out standardOutputRead,
                        out standardOutputWrite,
                        ref securityAttributes,
                        0))
                {
                    throw new Win32Exception(
                        Marshal.GetLastPInvokeError(),
                        "Could not create the standard output pipe.");
                }

                SetHandleNonInheritable(standardOutputRead);

                if (!NativeMethods.CreatePipe(
                        out standardErrorRead,
                        out standardErrorWrite,
                        ref securityAttributes,
                        0))
                {
                    throw new Win32Exception(
                        Marshal.GetLastPInvokeError(),
                        "Could not create the standard error pipe.");
                }

                SetHandleNonInheritable(standardErrorRead);

                var environmentBlock = BuildEnvironmentBlock(startInfo.Environment);
                environmentHandle = GCHandle.Alloc(environmentBlock, GCHandleType.Pinned);
                var environmentPointer = environmentHandle.AddrOfPinnedObject();
                var startupInfo = new StartupInfo
                {
                    Size = (uint)Marshal.SizeOf<StartupInfo>(),
                    Flags = StartfUseStdHandles | StartfUseShowWindow,
                    StandardInput = startInfo.RedirectStandardInput ? standardInputRead : nullDevice,
                    StandardOutput = standardOutputWrite,
                    StandardError = standardErrorWrite,
                };
                var currentDirectory = string.IsNullOrEmpty(startInfo.WorkingDirectory)
                    ? null
                    : Path.GetFullPath(startInfo.WorkingDirectory);
                var applicationName = ResolveApplicationName(
                    startInfo.FileName,
                    currentDirectory);
                var commandLine = BuildCommandLine(
                    applicationName ?? startInfo.FileName,
                    startInfo.ArgumentList);

                if (!NativeMethods.CreateProcess(
                        applicationName,
                        commandLine,
                        IntPtr.Zero,
                        IntPtr.Zero,
                        true,
                        CreateSuspended | CreateUnicodeEnvironment | CreateNoWindow,
                        environmentPointer,
                        currentDirectory,
                        ref startupInfo,
                        out processInformation))
                {
                    throw new Win32Exception(
                        Marshal.GetLastPInvokeError(),
                        $"Could not start process '{startInfo.FileName}'.");
                }

                CloseAndClear(ref standardInputRead);
                CloseAndClear(ref standardOutputWrite);
                CloseAndClear(ref standardErrorWrite);
                CloseAndClear(ref nullDevice);

                if (!NativeMethods.AssignProcessToJobObject(jobHandle, processInformation.ProcessHandle))
                {
                    var error = Marshal.GetLastPInvokeError();
                    var terminationError = TerminateSuspendedProcess(processInformation.ProcessHandle);
                    if (terminationError is not null)
                    {
                        throw new AggregateException(
                            new Win32Exception(error, "Could not assign the process to its job object."),
                            terminationError);
                    }

                    throw new Win32Exception(error, "Could not assign the process to its job object.");
                }

                if (NativeMethods.ResumeThread(processInformation.ThreadHandle) == uint.MaxValue)
                {
                    throw new Win32Exception(
                        Marshal.GetLastPInvokeError(),
                        "Could not resume the contained process.");
                }

                CloseAndClear(ref processInformation.ThreadHandle);
                standardInputStream = startInfo.RedirectStandardInput
                    ? CreateWriteStream(ref standardInputWrite)
                    : Stream.Null;
                standardOutputStream = CreateReadStream(ref standardOutputRead);
                standardErrorStream = CreateReadStream(ref standardErrorRead);
                var containedProcess = new WindowsContainedProcess(
                    jobHandle,
                    processInformation.ProcessHandle,
                    standardInputStream,
                    standardOutputStream,
                    standardErrorStream);
                standardInputStream = null;
                standardOutputStream = null;
                standardErrorStream = null;
                jobHandle = IntPtr.Zero;
                processInformation.ProcessHandle = IntPtr.Zero;
                return containedProcess;
            }
            finally
            {
                if (environmentHandle.IsAllocated)
                {
                    environmentHandle.Free();
                }

                CloseAndClear(ref standardOutputWrite);
                CloseAndClear(ref standardErrorWrite);
                CloseAndClear(ref nullDevice);
                CloseAndClear(ref standardInputRead);
                CloseAndClear(ref standardInputWrite);
                CloseAndClear(ref standardOutputRead);
                CloseAndClear(ref standardErrorRead);
                CloseAndClear(ref processInformation.ThreadHandle);
                CloseAndClear(ref processInformation.ProcessHandle);
                CloseAndClear(ref jobHandle);
                standardInputStream?.Dispose();
                standardOutputStream?.Dispose();
                standardErrorStream?.Dispose();
            }
        }

        public Task WaitForExitAsync(CancellationToken cancellationToken)
        {
            return Task.Run(
                () =>
                {
                    while (true)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        var waitResult = NativeMethods.WaitForSingleObject(
                            _processHandle,
                            PollIntervalMilliseconds);
                        if (waitResult == WaitObject0)
                        {
                            return;
                        }

                        if (waitResult != WaitTimeout)
                        {
                            throw new Win32Exception(
                                Marshal.GetLastPInvokeError(),
                                "Could not wait for the process to exit.");
                        }
                    }
                },
                CancellationToken.None);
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
            Exception? disposeFailure = null;
            try
            {
                _standardInput.Dispose();
            }
            catch (Exception exception)
            {
                disposeFailure = exception;
            }

            try
            {
                _standardOutput.Dispose();
            }
            catch (Exception exception)
            {
                disposeFailure = exception;
            }

            try
            {
                _standardError.Dispose();
            }
            catch (Exception exception)
            {
                disposeFailure ??= exception;
            }

            CloseAndClear(ref _processHandle);
            CloseAndClear(ref _jobHandle);
            if (disposeFailure is not null)
            {
                ExceptionDispatchInfo.Capture(disposeFailure).Throw();
            }
        }

        private static IntPtr CreateJobObject()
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

            return jobHandle;
        }

        private static void SetHandleNonInheritable(IntPtr handle)
        {
            if (!NativeMethods.SetHandleInformation(handle, HandleFlagInherit, 0))
            {
                throw new Win32Exception(
                    Marshal.GetLastPInvokeError(),
                    "Could not make a process output handle non-inheritable.");
            }
        }

        private static char[] BuildEnvironmentBlock(IDictionary<string, string?> environment)
        {
            var entries = new List<string>();
            foreach (var entry in environment)
            {
                if (entry.Value is not null)
                {
                    entries.Add($"{entry.Key}={entry.Value}");
                }
            }

            entries.Sort(StringComparer.OrdinalIgnoreCase);
            var builder = new StringBuilder();
            foreach (var entry in entries)
            {
                builder.Append(entry);
                builder.Append('\0');
            }

            builder.Append('\0');
            return builder.ToString().ToCharArray();
        }

        private static StringBuilder BuildCommandLine(
            string executable,
            IEnumerable<string> arguments)
        {
            var commandLine = new StringBuilder();
            AppendQuotedArgument(commandLine, executable);
            foreach (var argument in arguments)
            {
                commandLine.Append(' ');
                AppendQuotedArgument(commandLine, argument);
            }

            return commandLine;
        }

        private static void AppendQuotedArgument(StringBuilder builder, string argument)
        {
            if (argument.Length == 0)
            {
                builder.Append("\"\"");
                return;
            }

            if (!argument.Any(character => char.IsWhiteSpace(character) || character == '"'))
            {
                builder.Append(argument);
                return;
            }

            builder.Append('"');
            var backslashCount = 0;
            foreach (var character in argument)
            {
                if (character == '\\')
                {
                    backslashCount++;
                }
                else if (character == '"')
                {
                    builder.Append('\\', backslashCount * 2 + 1);
                    builder.Append('"');
                    backslashCount = 0;
                }
                else
                {
                    builder.Append('\\', backslashCount);
                    builder.Append(character);
                    backslashCount = 0;
                }
            }

            builder.Append('\\', backslashCount * 2);
            builder.Append('"');
        }

        private static string? ResolveApplicationName(string fileName, string? workingDirectory)
        {
            if (Path.IsPathFullyQualified(fileName))
            {
                return fileName;
            }

            if (fileName.Contains(Path.DirectorySeparatorChar) ||
                fileName.Contains(Path.AltDirectorySeparatorChar))
            {
                var baseDirectory = string.IsNullOrEmpty(workingDirectory)
                    ? Environment.CurrentDirectory
                    : workingDirectory;
                return Path.GetFullPath(fileName, baseDirectory);
            }

            var searchDirectories = (Environment.GetEnvironmentVariable("PATH") ?? string.Empty)
                .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
                .Select(directory => directory.Trim().Trim('"'))
                .Where(directory => directory.Length > 0);
            var extensions = Path.HasExtension(fileName)
                ? new[] { string.Empty }
                : new[] { string.Empty }
                    .Concat((Environment.GetEnvironmentVariable("PATHEXT") ?? ".exe")
                        .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
                    .ToArray();
            foreach (var directory in searchDirectories)
            {
                foreach (var extension in extensions)
                {
                    var candidate = Path.Combine(directory, fileName + extension);
                    if (File.Exists(candidate))
                    {
                        return candidate;
                    }
                }
            }

            return null;
        }

        private static FileStream CreateReadStream(ref IntPtr handle)
        {
            var safeHandle = new SafeFileHandle(handle, ownsHandle: true);
            handle = IntPtr.Zero;
            return new FileStream(safeHandle, FileAccess.Read, bufferSize: 4096, isAsync: false);
        }

        private static FileStream CreateWriteStream(ref IntPtr handle)
        {
            var safeHandle = new SafeFileHandle(handle, ownsHandle: true);
            handle = IntPtr.Zero;
            return new FileStream(safeHandle, FileAccess.Write, bufferSize: 4096, isAsync: false);
        }

        private static Exception? TerminateSuspendedProcess(IntPtr processHandle)
        {
            if (!NativeMethods.TerminateProcess(processHandle, 1))
            {
                return new Win32Exception(
                    Marshal.GetLastPInvokeError(),
                    "Could not terminate the suspended process after containment setup failed.");
            }

            var waitResult = NativeMethods.WaitForSingleObject(processHandle, 5000);
            if (waitResult == WaitObject0)
            {
                return null;
            }

            return waitResult == WaitTimeout
                ? new TimeoutException(
                    "The suspended process did not exit after containment setup failed.")
                : new Win32Exception(
                    waitResult == WaitFailed ? Marshal.GetLastPInvokeError() : 0,
                    "Could not wait for the suspended process after containment setup failed.");
        }

        private static void CloseAndClear(ref IntPtr handle)
        {
            if (handle == IntPtr.Zero)
            {
                return;
            }

            _ = NativeMethods.CloseHandle(handle);
            handle = IntPtr.Zero;
        }
    }

    private static class NativeMethods
    {
        [DllImport(
            "kernel32.dll",
            EntryPoint = "CreateJobObjectW",
            CharSet = CharSet.Unicode,
            ExactSpelling = true,
            SetLastError = true)]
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
        internal static extern bool CreatePipe(
            out IntPtr readPipe,
            out IntPtr writePipe,
            ref SecurityAttributes pipeAttributes,
            uint size);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool SetHandleInformation(IntPtr handle, uint mask, uint flags);

        [DllImport(
            "kernel32.dll",
            EntryPoint = "CreateFileW",
            CharSet = CharSet.Unicode,
            ExactSpelling = true,
            SetLastError = true)]
        internal static extern IntPtr CreateFile(
            string fileName,
            uint desiredAccess,
            uint shareMode,
            ref SecurityAttributes securityAttributes,
            uint creationDisposition,
            uint flagsAndAttributes,
            IntPtr templateFile);

        [DllImport(
            "kernel32.dll",
            EntryPoint = "CreateProcessW",
            CharSet = CharSet.Unicode,
            ExactSpelling = true,
            SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool CreateProcess(
            string? applicationName,
            StringBuilder commandLine,
            IntPtr processAttributes,
            IntPtr threadAttributes,
            [MarshalAs(UnmanagedType.Bool)] bool inheritHandles,
            uint creationFlags,
            IntPtr environment,
            string? currentDirectory,
            ref StartupInfo startupInfo,
            out ProcessInformation processInformation);

        [DllImport("kernel32.dll", SetLastError = true)]
        internal static extern uint ResumeThread(IntPtr threadHandle);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool TerminateProcess(IntPtr processHandle, uint exitCode);

        [DllImport("kernel32.dll", SetLastError = true)]
        internal static extern uint WaitForSingleObject(IntPtr handle, uint milliseconds);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool GetExitCodeProcess(IntPtr processHandle, out uint exitCode);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool CloseHandle(IntPtr handle);

        [DllImport("libc", EntryPoint = "kill", SetLastError = true)]
        internal static extern int Kill(int processId, int signal);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SecurityAttributes
    {
        internal uint Length;
        internal IntPtr SecurityDescriptor;
        internal int InheritHandle;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct StartupInfo
    {
        internal uint Size;
        internal IntPtr Reserved;
        internal IntPtr Desktop;
        internal IntPtr Title;
        internal uint X;
        internal uint Y;
        internal uint XSize;
        internal uint YSize;
        internal uint XCountChars;
        internal uint YCountChars;
        internal uint FillAttribute;
        internal uint Flags;
        internal ushort ShowWindow;
        internal ushort Reserved2Size;
        internal IntPtr Reserved2;
        internal IntPtr StandardInput;
        internal IntPtr StandardOutput;
        internal IntPtr StandardError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInformation
    {
        internal IntPtr ProcessHandle;
        internal IntPtr ThreadHandle;
        internal uint ProcessId;
        internal uint ThreadId;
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
