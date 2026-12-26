using System.Text.Json;
using System.Text.Json.Nodes;

namespace ArcProbe.Tests.Synthetic.Profiles;

public sealed class ProfileJsonBuilder
{
    private readonly JsonObject _root = CreateDefault();

    public ProfileJsonBuilder WithProfileName(string? value)
    {
        _root["profileName"] = ToNode(value);
        return this;
    }

    public ProfileJsonBuilder WithTitleIds(params string[] values)
    {
        ArgumentNullException.ThrowIfNull(values);

        var titleIds = new JsonArray();
        foreach (var value in values)
        {
            titleIds.Add(JsonValue.Create(value));
        }

        _root["titleIds"] = titleIds;
        return this;
    }

    public ProfileJsonBuilder WithPath(string propertyName, string? value)
    {
        GetSection("paths")[propertyName] = ToNode(value);
        return this;
    }

    public ProfileJsonBuilder WithoutPath(string propertyName)
    {
        GetSection("paths").Remove(propertyName);
        return this;
    }

    public ProfileJsonBuilder WithExternalTool(string propertyName, string? value)
    {
        GetSection("externalTools")[propertyName] = ToNode(value);
        return this;
    }

    public ProfileJsonBuilder WithGdbHost(string? value)
    {
        GetSection("gdbStub")["host"] = ToNode(value);
        return this;
    }

    public ProfileJsonBuilder WithGdbPort(int value)
    {
        GetSection("gdbStub")["port"] = JsonValue.Create(value);
        return this;
    }

    public ProfileJsonBuilder WithGdbTimeoutSeconds(int value)
    {
        GetSection("gdbStub")["defaultTimeoutSec"] = JsonValue.Create(value);
        return this;
    }

    public ProfileJsonBuilder WithoutSection(string sectionName)
    {
        _root.Remove(sectionName);
        return this;
    }

    public string Build()
    {
        return _root.ToJsonString(new JsonSerializerOptions
        {
            WriteIndented = true,
        });
    }

    private JsonObject GetSection(string sectionName)
    {
        return _root[sectionName] as JsonObject
            ?? throw new InvalidOperationException($"Section '{sectionName}' is not an object.");
    }

    private static JsonNode? ToNode(string? value)
    {
        return value is null ? null : JsonValue.Create(value);
    }

    private static JsonObject CreateDefault()
    {
        var root = new JsonObject
        {
            ["profileName"] = "synthetic",
            ["titleIds"] = new JsonArray(
                JsonValue.Create("0004000000123400"),
                JsonValue.Create("0004000000999900")),
            ["paths"] = new JsonObject
            {
                ["vanillaFaPath"] = "vanilla/title.fa",
                ["vanillaCodeBinPath"] = "vanilla/code.bin",
                ["vanillaExheaderPath"] = "vanilla/exheader.bin",
                ["modFaPath"] = "mods/title.fa",
                ["modCodeIpsPath"] = null,
                ["cacheDir"] = "cache",
                ["schemaDir"] = "schema",
            },
            ["externalTools"] = new JsonObject
            {
                ["rizinExe"] = null,
                ["ghidraHeadlessBat"] = "tools/analyzeHeadless.bat",
                ["armGdbExe"] = "tools/arm-none-eabi-gdb.exe",
                ["xtractQueryExe"] = null,
            },
            ["gdbStub"] = new JsonObject
            {
                ["host"] = "127.0.0.1",
                ["port"] = 24680,
                ["defaultTimeoutSec"] = 15,
            },
        };

        return root;
    }
}
