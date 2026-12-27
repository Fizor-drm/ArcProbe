using System.CommandLine;
using ArcProbe.Application.Composition;
using ArcProbe.Application.Workspace;
using ArcProbe.Cli.Commands;
using ArcProbe.Domain.Contracts;
using ArcProbe.Vfs.Archives;

var rootCommand = CommandFactory.CreateRootCommand(CreateApplicationServicesAsync);
return await rootCommand.InvokeAsync(args);

static async Task<ApplicationServices> CreateApplicationServicesAsync(
    string profilePath,
    CancellationToken cancellationToken)
{
    var profile = await new WorkspaceProfileLoader().LoadAsync(profilePath, cancellationToken);
    var archiveBytes = await File.ReadAllBytesAsync(
        profile.Paths.VanillaFaPath,
        cancellationToken);
    IReadOnlyVfs baseVfs = IsXpckArchive(archiveBytes)
        ? new XpckVfsReader(archiveBytes)
        : new Arc0VfsReader(archiveBytes);

    return ApplicationServices.CreateProduction(
        profile,
        baseVfs,
        _ => throw new InvalidOperationException(
            "Static inspection requires an IStaticAnalyzer adapter in the CLI composition."));
}

static bool IsXpckArchive(ReadOnlySpan<byte> bytes) =>
    bytes.Length >= 4 &&
    bytes[0] == (byte)'X' &&
    bytes[1] == (byte)'P' &&
    bytes[2] == (byte)'C' &&
    bytes[3] == (byte)'K';
