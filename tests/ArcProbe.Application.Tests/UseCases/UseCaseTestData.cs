using ArcProbe.Domain.Workspace;

namespace ArcProbe.Application.Tests.UseCases;

internal static class UseCaseTestData
{
    public static WorkspaceContext CreateWorkspace(
        int timeoutSeconds = 30,
        string? modCodeIpsPath = "synthetic/code.ips",
        string? armGdbExe = "synthetic-gdb.exe",
        string? rizinExe = "synthetic-rizin.exe",
        string vanillaCodeBinPath = "synthetic/code.bin")
    {
        var profile = new WorkspaceProfile(
            "synthetic",
            ["0004000000000000"],
            new WorkspacePaths(
                "synthetic/vanilla.fa",
                vanillaCodeBinPath,
                "synthetic/code.exheader",
                null,
                modCodeIpsPath,
                "synthetic/cache",
                "synthetic/schema"),
            new ExternalToolPaths(rizinExe, null, armGdbExe, null),
            new GdbStubSettings("127.0.0.1", 2345, timeoutSeconds));

        return new WorkspaceContext(
            profile,
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["profile"] = "synthetic-sha256",
            });
    }
}
