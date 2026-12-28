using System.Text;
using System.Text.Json;
using ArcProbe.Domain.Addresses;

namespace ArcProbe.DynamicProbe.Watch;

public static class WatchExporter
{
    public static string ExportJson(IEnumerable<Address3DS> addresses)
    {
        ArgumentNullException.ThrowIfNull(addresses);
        return ExportJson(addresses.Select(address => new WatchEntry(address)));
    }

    public static string ExportJson(IEnumerable<WatchEntry> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);

        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true }))
        {
            writer.WriteStartArray();
            foreach (var entry in entries)
            {
                ArgumentNullException.ThrowIfNull(entry);
                writer.WriteStartObject();
                writer.WriteString("address", FormatAddress(entry.Address));
                if (!string.IsNullOrWhiteSpace(entry.SymbolName))
                {
                    writer.WriteString("symbol", entry.SymbolName);
                }

                writer.WriteEndObject();
            }

            writer.WriteEndArray();
        }

        return Encoding.UTF8.GetString(stream.ToArray());
    }

    public static string ExportCheatFormat(IEnumerable<Address3DS> addresses)
    {
        ArgumentNullException.ThrowIfNull(addresses);
        return ExportCheatFormat(addresses.Select(address => new WatchEntry(address)));
    }

    public static string ExportCheatFormat(IEnumerable<WatchEntry> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);

        var builder = new StringBuilder();
        foreach (var entry in entries)
        {
            ArgumentNullException.ThrowIfNull(entry);
            builder.Append(entry.Address.ToUInt32().ToString("X8"));
            builder.Append(" 00000000\n");
        }

        return builder.ToString();
    }

    private static string FormatAddress(Address3DS address) =>
        $"0x{address.ToUInt32():X8}";
}
