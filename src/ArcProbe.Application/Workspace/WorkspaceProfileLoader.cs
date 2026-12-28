using ArcProbe.Domain.Contracts;
using ArcProbe.Domain.Workspace;

namespace ArcProbe.Application.Workspace;

public sealed class WorkspaceProfileLoader : IWorkspaceLoader
{
    private static readonly HashSet<string> RootPropertyNames = new(StringComparer.Ordinal)
    {
        "profileName",
        "titleIds",
        "paths",
        "externalTools",
        "gdbStub",
    };

    private static readonly HashSet<string> PathPropertyNames = new(StringComparer.Ordinal)
    {
        "vanillaFaPath",
        "vanillaCodeBinPath",
        "vanillaExheaderPath",
        "modFaPath",
        "modCodeIpsPath",
        "cacheDir",
        "schemaDir",
    };

    private static readonly HashSet<string> ExternalToolPropertyNames = new(StringComparer.Ordinal)
    {
        "rizinExe",
        "ghidraHeadlessBat",
        "armGdbExe",
        "xtractQueryExe",
    };

    private static readonly HashSet<string> GdbStubPropertyNames = new(StringComparer.Ordinal)
    {
        "host",
        "port",
        "defaultTimeoutSec",
    };

    public async Task<WorkspaceProfile> LoadAsync(
        string profilePath,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(profilePath))
        {
            throw new ArgumentException("A profile path is required.", nameof(profilePath));
        }

        JsonDocument document;
        try
        {
            await using var stream = new FileStream(
                profilePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                bufferSize: 4096,
                FileOptions.Asynchronous | FileOptions.SequentialScan);

            document = await JsonDocument.ParseAsync(
                stream,
                new JsonDocumentOptions
                {
                    AllowTrailingCommas = false,
                    CommentHandling = JsonCommentHandling.Disallow,
                },
                cancellationToken).ConfigureAwait(false);
        }
        catch (JsonException exception)
        {
            throw new WorkspaceProfileValidationException(
                "$",
                "The profile must contain one valid JSON object without comments or trailing content.",
                exception);
        }

        using (document)
        {
            return ParseProfile(document.RootElement);
        }
    }

    async Task<WorkspaceContext> IWorkspaceLoader.LoadAsync(
        string profilePath,
        CancellationToken cancellationToken)
    {
        var profile = await LoadAsync(profilePath, cancellationToken).ConfigureAwait(false);
        return new WorkspaceContext(
            profile,
            new Dictionary<string, string>(StringComparer.Ordinal));
    }

    private static WorkspaceProfile ParseProfile(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object)
        {
            throw Validation("$", "The profile root must be a JSON object.");
        }

        var profileName = RequireNonEmptyString(root, "profileName", "profileName");
        var titleIds = ParseTitleIds(root);
        var paths = ParsePaths(RequireObject(root, "paths", "paths"));
        var externalTools = ParseExternalTools(RequireObject(root, "externalTools", "externalTools"));
        var gdbStub = ParseGdbStub(RequireObject(root, "gdbStub", "gdbStub"));

        RejectUnknownProperties(root, RootPropertyNames, parentPath: null);

        return new WorkspaceProfile(profileName, titleIds, paths, externalTools, gdbStub);
    }

    private static IReadOnlyList<string> ParseTitleIds(JsonElement root)
    {
        var value = RequireProperty(root, "titleIds", "titleIds");
        if (value.ValueKind != JsonValueKind.Array)
        {
            throw Validation("titleIds", "The titleIds field must be an array of non-empty strings.");
        }

        if (value.GetArrayLength() == 0)
        {
            throw Validation("titleIds", "The titleIds field must contain at least one title ID.");
        }

        var titleIds = new List<string>(value.GetArrayLength());
        var index = 0;
        foreach (var item in value.EnumerateArray())
        {
            var fieldName = $"titleIds[{index}]";
            if (item.ValueKind != JsonValueKind.String)
            {
                throw Validation(fieldName, "Each title ID must be a string.");
            }

            var titleId = item.GetString();
            if (string.IsNullOrWhiteSpace(titleId))
            {
                throw Validation(fieldName, "Each title ID must be non-empty.");
            }

            titleIds.Add(titleId);
            index++;
        }

        return titleIds;
    }

    private static WorkspacePaths ParsePaths(JsonElement paths)
    {
        var vanillaFaPath = RequireNonEmptyString(paths, "vanillaFaPath", "paths.vanillaFaPath");
        var vanillaCodeBinPath = RequireNonEmptyString(paths, "vanillaCodeBinPath", "paths.vanillaCodeBinPath");
        var vanillaExheaderPath = RequireNonEmptyString(paths, "vanillaExheaderPath", "paths.vanillaExheaderPath");
        var modFaPath = ReadOptionalNonEmptyString(paths, "modFaPath", "paths.modFaPath");
        var modCodeIpsPath = ReadOptionalNonEmptyString(paths, "modCodeIpsPath", "paths.modCodeIpsPath");
        var cacheDir = RequireNonEmptyString(paths, "cacheDir", "paths.cacheDir");
        var schemaDir = RequireNonEmptyString(paths, "schemaDir", "paths.schemaDir");

        RejectUnknownProperties(paths, PathPropertyNames, "paths");

        return new WorkspacePaths(
            vanillaFaPath,
            vanillaCodeBinPath,
            vanillaExheaderPath,
            modFaPath,
            modCodeIpsPath,
            cacheDir,
            schemaDir);
    }

    private static ExternalToolPaths ParseExternalTools(JsonElement externalTools)
    {
        var rizinExe = ReadOptionalNonEmptyString(externalTools, "rizinExe", "externalTools.rizinExe");
        var ghidraHeadlessBat = ReadOptionalNonEmptyString(
            externalTools,
            "ghidraHeadlessBat",
            "externalTools.ghidraHeadlessBat");
        var armGdbExe = ReadOptionalNonEmptyString(externalTools, "armGdbExe", "externalTools.armGdbExe");
        var xtractQueryExe = ReadOptionalNonEmptyString(
            externalTools,
            "xtractQueryExe",
            "externalTools.xtractQueryExe");

        RejectUnknownProperties(externalTools, ExternalToolPropertyNames, "externalTools");

        return new ExternalToolPaths(rizinExe, ghidraHeadlessBat, armGdbExe, xtractQueryExe);
    }

    private static GdbStubSettings ParseGdbStub(JsonElement gdbStub)
    {
        var host = RequireNonEmptyString(gdbStub, "host", "gdbStub.host");
        var port = RequireInt32(gdbStub, "port", "gdbStub.port");
        if (port is < 1 or > 65535)
        {
            throw Validation("gdbStub.port", "The gdbStub.port field must be between 1 and 65535.");
        }

        var defaultTimeoutSec = RequireInt32(gdbStub, "defaultTimeoutSec", "gdbStub.defaultTimeoutSec");
        if (defaultTimeoutSec <= 0)
        {
            throw Validation("gdbStub.defaultTimeoutSec", "The gdbStub.defaultTimeoutSec field must be positive.");
        }

        RejectUnknownProperties(gdbStub, GdbStubPropertyNames, "gdbStub");

        return new GdbStubSettings(host, port, defaultTimeoutSec);
    }

    private static JsonElement RequireObject(JsonElement parent, string propertyName, string fieldName)
    {
        var value = RequireProperty(parent, propertyName, fieldName);
        if (value.ValueKind != JsonValueKind.Object)
        {
            throw Validation(fieldName, $"The {fieldName} field must be a JSON object.");
        }

        return value;
    }

    private static JsonElement RequireProperty(JsonElement parent, string propertyName, string fieldName)
    {
        if (!parent.TryGetProperty(propertyName, out var value))
        {
            throw Validation(fieldName, $"The required field '{fieldName}' is missing.");
        }

        return value;
    }

    private static string RequireNonEmptyString(JsonElement parent, string propertyName, string fieldName)
    {
        var value = RequireProperty(parent, propertyName, fieldName);
        if (value.ValueKind != JsonValueKind.String)
        {
            throw Validation(fieldName, $"The {fieldName} field must be a non-empty string.");
        }

        var result = value.GetString();
        if (string.IsNullOrWhiteSpace(result))
        {
            throw Validation(fieldName, $"The {fieldName} field must be non-empty.");
        }

        return result;
    }

    private static string? ReadOptionalNonEmptyString(
        JsonElement parent,
        string propertyName,
        string fieldName)
    {
        if (!parent.TryGetProperty(propertyName, out var value) || value.ValueKind == JsonValueKind.Null)
        {
            return null;
        }

        if (value.ValueKind != JsonValueKind.String)
        {
            throw Validation(fieldName, $"The {fieldName} field must be a string or null.");
        }

        var result = value.GetString();
        if (string.IsNullOrWhiteSpace(result))
        {
            throw Validation(fieldName, $"The optional {fieldName} field must be non-empty when present.");
        }

        return result;
    }

    private static int RequireInt32(JsonElement parent, string propertyName, string fieldName)
    {
        var value = RequireProperty(parent, propertyName, fieldName);
        if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out var result))
        {
            throw Validation(fieldName, $"The {fieldName} field must be a 32-bit integer.");
        }

        return result;
    }

    private static void RejectUnknownProperties(
        JsonElement value,
        HashSet<string> allowedPropertyNames,
        string? parentPath)
    {
        foreach (var property in value.EnumerateObject())
        {
            if (allowedPropertyNames.Contains(property.Name))
            {
                continue;
            }

            var fieldName = parentPath is null
                ? property.Name
                : $"{parentPath}.{property.Name}";
            throw Validation(fieldName, $"The field '{fieldName}' is not recognized.");
        }
    }

    private static WorkspaceProfileValidationException Validation(string fieldName, string message)
    {
        return new WorkspaceProfileValidationException(fieldName, message);
    }
}
