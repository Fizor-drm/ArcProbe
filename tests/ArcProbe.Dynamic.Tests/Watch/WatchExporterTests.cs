using System.Text.Json;
using ArcProbe.Domain.Addresses;
using ArcProbe.DynamicProbe.Watch;

namespace ArcProbe.Dynamic.Tests.Watch;

public sealed class WatchExporterTests
{
    [Fact]
    public void Exporters_PreserveAddressOrderAndUseUppercaseHex()
    {
        var entries = new[]
        {
            new WatchEntry(Address3DS.FromUInt32(0x004EBA0Cu), "Handler \"main\"\nnext"),
            new WatchEntry(Address3DS.FromUInt32(0x08001234u)),
            new WatchEntry(Address3DS.FromUInt32(0x00000010u), "Menu\\row"),
        };

        var json = WatchExporter.ExportJson(entries);
        var cheat = WatchExporter.ExportCheatFormat(entries);

        using var document = JsonDocument.Parse(json);
        var rows = document.RootElement.EnumerateArray().ToArray();
        Assert.Equal(3, rows.Length);
        Assert.Equal("0x004EBA0C", rows[0].GetProperty("address").GetString());
        Assert.Equal("Handler \"main\"\nnext", rows[0].GetProperty("symbol").GetString());
        Assert.Equal("0x08001234", rows[1].GetProperty("address").GetString());
        Assert.False(rows[1].TryGetProperty("symbol", out _));
        Assert.Equal("0x00000010", rows[2].GetProperty("address").GetString());
        Assert.Equal("Menu\\row", rows[2].GetProperty("symbol").GetString());

        var lines = cheat.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(
            [
                "004EBA0C 00000000",
                "08001234 00000000",
                "00000010 00000000",
            ],
            lines);
        AssertJsonEscapesSymbols(json);
    }

    [Fact]
    public void Exporters_AreStableAndIndependentOfCallOrder()
    {
        var entries = new[]
        {
            new WatchEntry(Address3DS.FromUInt32(0x20u), "second"),
            new WatchEntry(Address3DS.FromUInt32(0x10u), "first"),
        };

        var jsonBeforeCheat = WatchExporter.ExportJson(entries);
        var cheatFirst = WatchExporter.ExportCheatFormat(entries);
        var cheatSecond = WatchExporter.ExportCheatFormat(entries);
        var jsonAfterCheat = WatchExporter.ExportJson(entries);

        Assert.Equal(cheatFirst, cheatSecond);
        Assert.Equal(jsonBeforeCheat, jsonAfterCheat);
        Assert.True(jsonBeforeCheat.IndexOf("0x00000020", StringComparison.Ordinal) <
                    jsonBeforeCheat.IndexOf("0x00000010", StringComparison.Ordinal));
        Assert.True(cheatFirst.IndexOf("00000020", StringComparison.Ordinal) <
                    cheatFirst.IndexOf("00000010", StringComparison.Ordinal));
    }

    [Fact]
    public void Exporters_AcceptAddressOnlyListsInInputOrder()
    {
        Address3DS[] addresses =
        [
            Address3DS.FromUInt32(0x30u),
            Address3DS.FromUInt32(0x20u),
        ];

        var json = WatchExporter.ExportJson(addresses);
        var cheat = WatchExporter.ExportCheatFormat(addresses);

        using var document = JsonDocument.Parse(json);
        Assert.Equal(
            ["0x00000030", "0x00000020"],
            document.RootElement.EnumerateArray()
                .Select(row => row.GetProperty("address").GetString()!)
                .ToArray());
        Assert.Equal(
            ["00000030 00000000", "00000020 00000000"],
            cheat.Split('\n', StringSplitOptions.RemoveEmptyEntries));
    }

    private static void AssertJsonEscapesSymbols(string json)
    {
        Assert.Contains("\\nnext", json, StringComparison.Ordinal);
        Assert.Contains("Menu\\\\row", json, StringComparison.Ordinal);
    }
}
