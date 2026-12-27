using System.CommandLine;
using ArcProbe.Application.Composition;
using ArcProbe.Application.Workspace;
using ArcProbe.Cli.Commands;
using ArcProbe.Vfs.Archives;

var rootCommand = CommandFactory.CreateRootCommand(CreateApplicationServicesAsync);
return await rootCommand.InvokeAsync(args);

static async Task<ApplicationServices> CreateApplicationServicesAsync(
    string profilePath,
    CancellationToken cancellationToken)
{
    var profile = await new WorkspaceProfileLoader().LoadAsync(profilePath, cancellationToken);

    return ApplicationServices.CreateProductionWithRizin(
        profile,
        new ArchiveFileVfs(profile.Paths.VanillaFaPath));
}
