using System.Diagnostics;
using ArcProbe.Adapters.Processes;
using ArcProbe.Adapters.Rizin;
using ArcProbe.Domain.Addresses;
using ArcProbe.Vfs.Ips;

namespace ArcProbe.Adapters.Tests.Rizin;

public sealed class RizinCliAdapterTests
{
    [Fact]
    public async Task DisassembleAsync_MapsPatchedSnapshotReadOnlyAndParsesJson()
    {
        var original = new byte[] { 0x00, 0xBF, 0x70, 0x47, 0x04, 0xE0, 0x2D, 0xE5 };
        var memoryMap = new IpsMemoryMap(
            [new MemorySegment(0, Address3DS.FromUInt32(0x00100000), original)],
            [new IpsRecord(2, new byte[] { 0xAA, 0xBB }, isFromPatchFile: true)]);
        byte[]? snapshotBytes = null;
        var runner = new FakeExternalProcessRunner(
            [CreateResult(DisassemblyJson)],
            async specification =>
            {
                var firstSegment = specification.Arguments[^1];
                snapshotBytes = await File.ReadAllBytesAsync(
                    Path.Combine(specification.WorkingDirectory!, firstSegment));
            });
        var adapter = new RizinCliAdapter("rizin.exe", runner);

        var result = await adapter.DisassembleAsync(
            memoryMap,
            Address3DS.FromUInt32(0x00100000),
            count: 2,
            thumb: true);

        Assert.Equal(2, result.Instructions.Count);
        Assert.Equal(0x00100000u, result.Instructions[0].Offset);
        Assert.Equal("nop", result.Instructions[0].Disassembly);
        Assert.Equal("00bfaabb", result.Instructions[0].Bytes);
        Assert.Equal(0x00100004u, result.Instructions[1].Offset);
        Assert.Equal(0x00100000u, result.Instructions[1].Jump);

        Assert.Equal(new byte[] { 0x00, 0xBF, 0xAA, 0xBB, 0x04, 0xE0, 0x2D, 0xE5 }, snapshotBytes);
        Assert.Equal(original, memoryMap.Segments[0].OriginalBytes.ToArray());
        Assert.Equal((byte)0xAA, memoryMap.ReadByte(Address3DS.FromUInt32(0x00100002)));

        var specification = Assert.Single(runner.Specifications);
        var command = GetCommand(specification);
        Assert.Contains("-NN", specification.Arguments);
        Assert.Contains("-b", specification.Arguments);
        Assert.Contains("16", specification.Arguments);
        Assert.Contains("om-*;", command);
        Assert.Contains("om 3 0x00100000 0x8 0x00000000 7 segment-00000", command);
        Assert.Contains("pdj 2 @ 0x00100000", command);
        Assert.Equal("segment-00000.bin", specification.Arguments[^1]);
        Assert.False(Directory.Exists(specification.WorkingDirectory));
    }

    [Fact]
    public async Task SearchImmediateValuesAsync_RunsValueAndXrefCommandsAndAssociatesHits()
    {
        var memoryMap = new IpsMemoryMap(
            [
                new MemorySegment(
                    0,
                    Address3DS.FromUInt32(0x00100000),
                    new byte[] { 0x5A, 0x06, 0x00, 0x00 }),
                new MemorySegment(
                    0x100,
                    Address3DS.FromUInt32(0x00200000),
                    new byte[] { 0x00, 0x00, 0x00, 0x00 }),
            ],
            []);
        var runner = new FakeExternalProcessRunner(
            [
                CreateResult("\u001b[2K\r[{\"address\":1048576,\"size\":2,\"flag\":\"hit.value.0\"},\n" +
                    "{\"address\":2097152,\"size\":2,\"flag\":\"hit.value.1\"}]\r\n"),
                CreateResult("\u001b[2K\r[{\"from\":1048576,\"to\":1048576,\"type\":\"CALL\"}]\r\n" +
                    "[{\"from\":1048580,\"to\":2097152,\"type\":\"DATA\"}]\r\n"),
            ]);
        var adapter = new RizinCliAdapter("rizin.exe", runner);

        var hits = await adapter.SearchImmediateValuesAsync(
            memoryMap,
            value: 0x065A,
            byteWidth: 2);

        Assert.Equal(2, hits.Count);
        Assert.Equal(0x00100000u, hits[0].Address);
        Assert.Single(hits[0].Xrefs);
        Assert.Equal(RizinXrefType.Call, hits[0].Xrefs[0].Type);
        Assert.Equal(0x00200000u, hits[1].Address);
        Assert.Single(hits[1].Xrefs);
        Assert.Equal(RizinXrefType.Data, hits[1].Xrefs[0].Type);

        Assert.Equal(2, runner.Specifications.Count);
        var searchCommand = GetCommand(runner.Specifications[0]);
        Assert.Contains("o segment-00001.bin;", searchCommand);
        Assert.Contains("om 4 0x00200000 0x4 0x00000000 7 segment-00001", searchCommand);
        Assert.Contains(
            "/vj 2le 0x065A \"[0x00100000,0x00100003]\" \"[0x00200000,0x00200003]\"",
            searchCommand);

        var xrefCommand = GetCommand(runner.Specifications[1]);
        Assert.Contains("aac;", xrefCommand);
        Assert.Contains("axtj @ 0x00100000", xrefCommand);
        Assert.Contains("axtj @ 0x00200000", xrefCommand);
        Assert.False(Directory.Exists(runner.Specifications[0].WorkingDirectory));
    }

    [Fact]
    public async Task DisassembleAsync_MapsNonZeroExitToTypedAdapterError()
    {
        var runner = new FakeExternalProcessRunner(
            [new ProcessResult(17, string.Empty, "rizin failed", TimeSpan.FromMilliseconds(4), false)]);
        var adapter = new RizinCliAdapter("rizin.exe", runner);

        var exception = await Assert.ThrowsAsync<RizinAdapterException>(
            () => adapter.DisassembleAsync(CreateMinimalMap(), Address3DS.FromUInt32(0x00100000), 1));

        Assert.Equal(RizinAdapterFailureKind.NonZeroExit, exception.FailureKind);
        Assert.Equal(17, exception.ExitCode);
        Assert.Equal("rizin failed", exception.StandardError);
        Assert.Equal("rizin.exe", exception.ExecutablePath);
    }

    [Fact]
    public async Task DisassembleAsync_MapsMalformedJsonToTypedAdapterError()
    {
        var runner = new FakeExternalProcessRunner([CreateResult("[{\"offset\":")]);
        var adapter = new RizinCliAdapter("rizin.exe", runner);

        var exception = await Assert.ThrowsAsync<RizinAdapterException>(
            () => adapter.DisassembleAsync(CreateMinimalMap(), Address3DS.FromUInt32(0x00100000), 1));

        Assert.Equal(RizinAdapterFailureKind.MalformedJson, exception.FailureKind);
        Assert.Equal("[{\"offset\":", exception.RawOutput);
    }

    [Fact]
    public async Task DisassembleAsync_MapsNullInstructionElementToTypedAdapterError()
    {
        var runner = new FakeExternalProcessRunner([CreateResult("[null]")]);
        var adapter = new RizinCliAdapter("rizin.exe", runner);

        var exception = await Assert.ThrowsAsync<RizinAdapterException>(
            () => adapter.DisassembleAsync(CreateMinimalMap(), Address3DS.FromUInt32(0x00100000), 1));

        Assert.Equal(RizinAdapterFailureKind.MalformedJson, exception.FailureKind);
        Assert.Equal("[null]", exception.RawOutput);
    }

    [Fact]
    public async Task SearchImmediateValuesAsync_MapsNullSearchHitElementToTypedAdapterError()
    {
        var runner = new FakeExternalProcessRunner([CreateResult("[null]")]);
        var adapter = new RizinCliAdapter("rizin.exe", runner);

        var exception = await Assert.ThrowsAsync<RizinAdapterException>(
            () => adapter.SearchImmediateValuesAsync(CreateMinimalMap(), value: 0x065A, byteWidth: 2));

        Assert.Equal(RizinAdapterFailureKind.MalformedJson, exception.FailureKind);
        Assert.Equal("[null]", exception.RawOutput);
    }

    [Fact]
    public async Task SearchImmediateValuesAsync_MapsNullXrefElementToTypedAdapterError()
    {
        var runner = new FakeExternalProcessRunner(
            [
                CreateResult("[{\"address\":1048576,\"size\":4,\"flag\":\"hit.value.0\"}]"),
                CreateResult("[null]"),
            ]);
        var adapter = new RizinCliAdapter("rizin.exe", runner);

        var exception = await Assert.ThrowsAsync<RizinAdapterException>(
            () => adapter.SearchImmediateValuesAsync(CreateMinimalMap(), value: 0x065A, byteWidth: 2));

        Assert.Equal(RizinAdapterFailureKind.MalformedJson, exception.FailureKind);
        Assert.Equal("[null]", exception.RawOutput);
    }

    private const string DisassemblyJson =
        "[{\"offset\":1048576,\"size\":4,\"bytes\":\"00bfaabb\",\"opcode\":\"nop\",\"disasm\":\"nop\"," +
        "\"esil\":\"\",\"family\":\"cpu\",\"type\":\"nop\",\"fcn_addr\":0}," +
        "{\"offset\":1048580,\"size\":4,\"bytes\":\"04e02de5\",\"opcode\":\"b 0x100000\",\"disasm\":\"b 0x100000\"," +
        "\"jump\":1048576,\"family\":\"cpu\",\"type\":\"jump\",\"fcn_addr\":0}]\r\n";

    private static IpsMemoryMap CreateMinimalMap()
    {
        return new IpsMemoryMap(
            [new MemorySegment(0, Address3DS.FromUInt32(0x00100000), new byte[] { 0x00, 0xBF, 0x70, 0x47 })],
            []);
    }

    private static ProcessResult CreateResult(string standardOutput)
    {
        return new ProcessResult(0, standardOutput, string.Empty, TimeSpan.FromMilliseconds(5), false);
    }

    private static string GetCommand(ProcessSpec specification)
    {
        var commandIndex = specification.Arguments.ToList().IndexOf("-c");
        Assert.InRange(commandIndex, 0, specification.Arguments.Count - 2);
        return specification.Arguments[commandIndex + 1];
    }

    private sealed class FakeExternalProcessRunner : IExternalProcessRunner
    {
        private readonly Queue<ProcessResult> _results;
        private readonly Func<ProcessSpec, Task>? _onRun;

        public FakeExternalProcessRunner(
            IEnumerable<ProcessResult> results,
            Func<ProcessSpec, Task>? onRun = null)
        {
            _results = new Queue<ProcessResult>(results);
            _onRun = onRun;
        }

        public List<ProcessSpec> Specifications { get; } = [];

        public async Task<ProcessResult> RunAsync(
            ProcessSpec specification,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Specifications.Add(specification);
            if (_onRun is not null)
            {
                await _onRun(specification);
            }

            return _results.Dequeue();
        }
    }
}
