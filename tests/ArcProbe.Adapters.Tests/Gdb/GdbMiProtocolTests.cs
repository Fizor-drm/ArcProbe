using ArcProbe.Adapters.Gdb;

namespace ArcProbe.Adapters.Tests.Gdb;

public sealed class GdbMiProtocolTests
{
    [Fact]
    public void CommandSerialization_UsesTokenAndQuotesExpressionsWithoutLineInjection()
    {
        var command = GdbMiCommand.BreakCondition(3, "$r0 == 0x2A && $r1 != \"bad\"");

        var serialized = command.Serialize(token: 12);

        Assert.Equal(
            "12-break-condition 3 \"$r0 == 0x2A && $r1 != \\\"bad\\\"\"",
            serialized);
        Assert.Throws<ArgumentException>(() => new GdbMiCommand("-data-evaluate-expression", "$r0\nquit"));
    }

    [Fact]
    public void TargetSelect_SerializesConfiguredEndpoint()
    {
        var command = GdbMiCommand.TargetSelectRemote("127.0.0.1", 24689);

        Assert.Equal("7-target-select remote 127.0.0.1:24689", command.Serialize(7));
    }

    [Fact]
    public void ResponseParser_PreservesRawRecordAndProvidesTypedValues()
    {
        const string line =
            "19^done,register-values=[{number=\"0\",value=\"0x20000100\"}," +
            "{number=\"15\",value=\"0x004EBA0C\"}]," +
            "memory=[{begin=\"0x20000100\",offset=\"0\",contents=\"00112233\"}]";

        var parsed = GdbMiResponse.TryParse(line, out var response);

        Assert.True(parsed);
        Assert.NotNull(response);
        Assert.Equal(19, response.Token);
        Assert.Equal(GdbMiRecordKind.Result, response.Kind);
        Assert.Equal("done", response.RecordClass);
        Assert.Equal(line, response.RawText);
        Assert.True(response.IsSuccess);
        Assert.Equal(
            [new GdbMiRegisterValue(0, "0x20000100"), new GdbMiRegisterValue(15, "0x004EBA0C")],
            response.GetRegisterValues());
        var memory = Assert.Single(response.GetMemoryValues());
        Assert.Equal(0x20000100UL, memory.Begin);
        Assert.Equal(0UL, memory.Offset);
        Assert.Equal("00112233", memory.Contents);
        Assert.Equal(new byte[] { 0x00, 0x11, 0x22, 0x33 }, memory.Bytes);
    }

    [Fact]
    public void ResponseParser_ExposesErrorMessageAndAsyncStopReason()
    {
        Assert.True(GdbMiResponse.TryParse(
            "4^error,msg=\"target detached\"",
            out var error));
        Assert.NotNull(error);
        Assert.True(error.IsError);
        Assert.Equal("target detached", error.Message);

        Assert.True(GdbMiResponse.TryParse(
            "*stopped,reason=\"exited\",exit-code=\"01\"",
            out var stop));
        Assert.NotNull(stop);
        Assert.Equal(GdbMiRecordKind.ExecutionAsync, stop.Kind);
        Assert.Equal("stopped", stop.RecordClass);
        Assert.Equal("exited", stop.GetString("reason"));
        Assert.Equal("01", stop.GetString("exit-code"));
    }
}
