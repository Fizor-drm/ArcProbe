using System.Text;
using System.Text.Json;
using ArcProbe.Adapters.Processes;
using ArcProbe.Application.Composition;
using ArcProbe.Application.Mcp;
using ArcProbe.Application.Workspace;
using ArcProbe.Domain.Contracts;
using ArcProbe.Tests.Synthetic.Archives;
using ArcProbe.Tests.Synthetic.Ips;
using ArcProbe.Tests.Synthetic.Profiles;
using ArcProbe.Vfs.Archives;

namespace ArcProbe.Application.Tests.Composition;

public sealed class GhidraMcpCompositionTests
{
    private const string RizinJson =
        "[{\"offset\":1048576,\"size\":4,\"bytes\":\"11223344\",\"opcode\":\"nop\"," +
        "\"disasm\":\"nop\",\"family\":\"cpu\",\"type\":\"nop\"}]";
    private const string GhidraJson =
        "{" +
        "\"address\":\"0x004EBA0C\"," +
        "\"function\":{\"name\":\"MenuIcon_Update\",\"signature\":\"void MenuIcon_Update(void)\"," +
        "\"returnType\":\"void\",\"callingConvention\":\"__cdecl\",\"isThunk\":false}," +
        "\"pseudocode\":\"void MenuIcon_Update(void)\\n{\\n}\"," +
        "\"localTypes\":[{\"name\":\"MenuIconState\",\"declaration\":\"struct MenuIconState;\"}]" +
        "}";

    [Fact]
    public async Task McpStaticFunctionUsesConfiguredGhidraCacheAndCleansOverlayBinary()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var cacheDirectory = Path.Combine(root, "cache");
            var profilePath = await WriteProfileAsync(
                root,
                ghidraExecutable: "synthetic-ghidra.bat");
            var profile = await new WorkspaceProfileLoader().LoadAsync(
                profilePath,
                CancellationToken.None);
            var baseBytes = new byte[] { 0x00, 0x00, 0x00, 0x00 };
            var overlayBytes = new byte[] { 0x11, 0x22, 0x33, 0x44 };
            var patchBytes = new SyntheticIpsBuilder()
                .AddReplacement(0, overlayBytes)
                .Build();
            var runner = new CompositionProcessRunner();
            var services = ApplicationServices.CreateProductionWithRizin(
                profile,
                new CodeVfs(baseBytes),
                runner,
                ipsReader: (_, _) => Task.FromResult(patchBytes));
            var facade = new ArcProbeToolFacade(services, profilePath);
            var request = CreateStaticRequest();

            var first = await facade.InvokeAsync(request, CancellationToken.None);
            var second = await facade.InvokeAsync(request, CancellationToken.None);

            Assert.False(first.IsError);
            Assert.False(second.IsError);
            Assert.Equal(
                "void MenuIcon_Update(void)\n{\n}",
                first.Result!.Value.GetProperty("decompilation").GetString());
            Assert.Equal(
                first.Result.Value.GetProperty("decompilation").GetString(),
                second.Result!.Value.GetProperty("decompilation").GetString());
            Assert.Equal(overlayBytes, runner.GhidraInputBytes);
            Assert.NotNull(runner.GhidraBinaryPath);
            Assert.False(File.Exists(runner.GhidraBinaryPath));
            Assert.Single(runner.GhidraSpecifications);
            Assert.Equal(2, runner.RizinSpecifications.Count);
            Assert.Equal(
                Path.GetFullPath(cacheDirectory),
                Path.GetFullPath(runner.GhidraSpecifications[0].Arguments[0]));
            Assert.Single(Directory.EnumerateFiles(cacheDirectory, "*.json"));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task McpStaticFunctionUsesProfileCodeFallbackForRizinAndGhidraAndPreservesCache()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var profilePath = await WriteProfileAsync(
                root,
                ghidraExecutable: "synthetic-ghidra.bat",
                modCodeIpsPath: null);
            var profile = await new WorkspaceProfileLoader().LoadAsync(
                profilePath,
                CancellationToken.None);
            var fallbackBytes = new byte[] { 0x11, 0x22, 0x33, 0x44 };
            await File.WriteAllBytesAsync(profile.Paths.VanillaCodeBinPath, fallbackBytes);
            await File.WriteAllBytesAsync(
                profile.Paths.VanillaFaPath,
                new SyntheticArc0Builder()
                    .AddFile("data/menu.xa", [0x01, 0x02, 0x03])
                    .Build());
            var runner = new CompositionProcessRunner();
            var services = ApplicationServices.CreateProductionWithRizin(
                profile,
                new ArchiveFileVfs(profile.Paths.VanillaFaPath),
                runner);
            var facade = new ArcProbeToolFacade(services, profilePath);
            var request = CreateStaticRequest();

            var first = await facade.InvokeAsync(request, CancellationToken.None);
            var second = await facade.InvokeAsync(request, CancellationToken.None);

            Assert.False(first.IsError);
            Assert.False(second.IsError);
            Assert.Equal(2, runner.RizinSpecifications.Count);
            Assert.Single(runner.GhidraSpecifications);
            Assert.Equal(fallbackBytes, runner.RizinInputBytes);
            Assert.Equal(fallbackBytes, runner.GhidraInputBytes);
            Assert.Equal(fallbackBytes, await File.ReadAllBytesAsync(profile.Paths.VanillaCodeBinPath));
            Assert.Single(Directory.EnumerateFiles(profile.Paths.CacheDir, "*.json"));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task McpStaticFunctionFailsClosedWhenGhidraIsNotConfigured()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var profilePath = await WriteProfileAsync(
                root,
                ghidraExecutable: null,
                modCodeIpsPath: null);
            var profile = await new WorkspaceProfileLoader().LoadAsync(
                profilePath,
                CancellationToken.None);
            var runner = new CompositionProcessRunner();
            var services = ApplicationServices.CreateProductionWithRizin(
                profile,
                new CodeVfs([0x00, 0x00, 0x00, 0x00]),
                runner);
            var facade = new ArcProbeToolFacade(services, profilePath);

            var response = await facade.InvokeAsync(
                CreateStaticRequest(),
                CancellationToken.None);

            Assert.True(response.IsError);
            Assert.Null(response.Result);
            Assert.Equal(
                "L5-GHIDRA-001",
                response.Error?.DiagnosticCode);
            Assert.Empty(runner.RizinSpecifications);
            Assert.Empty(runner.GhidraSpecifications);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task McpStaticFunctionCleansTemporaryBinaryWhenGhidraCancels()
    {
        var root = CreateTemporaryDirectory();
        try
        {
            var profilePath = await WriteProfileAsync(
                root,
                ghidraExecutable: "synthetic-ghidra.bat",
                modCodeIpsPath: null);
            var profile = await new WorkspaceProfileLoader().LoadAsync(
                profilePath,
                CancellationToken.None);
            using var cancellation = new CancellationTokenSource();
            var runner = new CompositionProcessRunner(cancellation.Cancel);
            var services = ApplicationServices.CreateProductionWithRizin(
                profile,
                new CodeVfs([0x00, 0x00, 0x00, 0x00]),
                runner);
            var facade = new ArcProbeToolFacade(services, profilePath);

            var response = await facade.InvokeAsync(
                CreateStaticRequest(),
                cancellation.Token);

            Assert.True(response.IsError);
            Assert.Equal("L5-CANCEL-001", response.Error?.DiagnosticCode);
            Assert.NotNull(runner.GhidraBinaryPath);
            Assert.False(File.Exists(runner.GhidraBinaryPath));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private static async Task<string> WriteProfileAsync(
        string root,
        string? ghidraExecutable,
        string? modCodeIpsPath = "synthetic/code.ips")
    {
        var profilePath = Path.Combine(root, "workspace.profile.json");
        var json = new ProfileJsonBuilder()
            .WithProfileName("phase3-ghidra-mcp")
            .WithPath("vanillaFaPath", Path.Combine(root, "vanilla.fa"))
            .WithPath("vanillaCodeBinPath", Path.Combine(root, "vanilla-code.bin"))
            .WithPath("vanillaExheaderPath", Path.Combine(root, "vanilla.exheader"))
            .WithPath("modFaPath", null)
            .WithPath("modCodeIpsPath", modCodeIpsPath)
            .WithPath("cacheDir", Path.Combine(root, "cache"))
            .WithPath("schemaDir", Path.Combine(root, "schema"))
            .WithExternalTool("rizinExe", "synthetic-rizin.exe")
            .WithExternalTool("ghidraHeadlessBat", ghidraExecutable)
            .WithExternalTool("armGdbExe", null)
            .WithExternalTool("xtractQueryExe", null)
            .Build();
        await File.WriteAllTextAsync(
            profilePath,
            json,
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        return profilePath;
    }

    private static McpToolRequest CreateStaticRequest()
    {
        using var document = JsonDocument.Parse(
            "{\"virtualAddress\":\"0x004EBA0C\",\"decompile\":true}");
        return new McpToolRequest(
            "arcprobe_static_function",
            document.RootElement.Clone());
    }

    private static string CreateTemporaryDirectory()
    {
        var path = Path.Combine(
            Path.GetTempPath(),
            $"arcprobe-ghidra-mcp-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
    }

    private sealed class CodeVfs(byte[] bytes) : IReadOnlyVfs
    {
        public Task<Stream> OpenReadAsync(
            string virtualPath,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (virtualPath != "code.bin")
            {
                return Task.FromException<Stream>(new FileNotFoundException(virtualPath, virtualPath));
            }

            Stream stream = new MemoryStream(bytes, writable: false);
            return Task.FromResult(stream);
        }
    }

    private sealed class CompositionProcessRunner(Action? onGhidraInvocation = null)
        : IExternalProcessRunner
    {
        public List<ProcessSpec> RizinSpecifications { get; } = [];

        public List<ProcessSpec> GhidraSpecifications { get; } = [];

        public byte[]? GhidraInputBytes { get; private set; }

        public byte[]? RizinInputBytes { get; private set; }

        public string? GhidraBinaryPath { get; private set; }

        public async Task<ProcessResult> RunAsync(
            ProcessSpec specification,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (specification.ExecutablePath == "synthetic-ghidra.bat")
            {
                GhidraSpecifications.Add(specification);
                GhidraBinaryPath = specification.Arguments[3];
                GhidraInputBytes = await File.ReadAllBytesAsync(
                    GhidraBinaryPath,
                    cancellationToken);
                onGhidraInvocation?.Invoke();
                cancellationToken.ThrowIfCancellationRequested();
                return Success(GhidraJson);
            }

            Assert.Equal("synthetic-rizin.exe", specification.ExecutablePath);
            RizinSpecifications.Add(specification);
            var inputPath = Path.Combine(
                specification.WorkingDirectory
                    ?? throw new InvalidOperationException("Rizin requires a working directory."),
                specification.Arguments[^1]);
            RizinInputBytes = await File.ReadAllBytesAsync(inputPath, cancellationToken);
            return Success(RizinJson);
        }

        private static ProcessResult Success(string output) =>
            new(
                0,
                output,
                string.Empty,
                TimeSpan.FromMilliseconds(1),
                timedOut: false);
    }
}
