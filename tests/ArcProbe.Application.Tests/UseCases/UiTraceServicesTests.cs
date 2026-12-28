using ArcProbe.Application.UseCases;
using ArcProbe.Domain.Workspace;
using ArcProbe.Tests.Synthetic.Archives;

namespace ArcProbe.Application.Tests.UseCases;

public sealed class UiTraceServicesTests
{
    [Fact]
    public async Task AssetSourceRoutesRealXpckThroughBoundedMemberReader()
    {
        var archiveBytes = new Level5XpckArchiveBuilder()
            .AddFile("ui/layout.xa", [0x11, 0x12])
            .AddFile("ui/texture.xi", [0x13, 0x14, 0x15])
            .AddFile("scripts/menu.xq", [0x16])
            .Build();
        var archivePath = Path.Combine(
            Path.GetTempPath(),
            $"arcprobe-ui-xpck-{Guid.NewGuid():N}.xpck");
        await File.WriteAllBytesAsync(archivePath, archiveBytes);
        try
        {
            var workspace = UseCaseTestData.CreateWorkspace(modCodeIpsPath: null);
            var paths = workspace.Profile.Paths with
            {
                VanillaFaPath = archivePath,
                ModFaPath = null,
            };
            var configured = new WorkspaceContext(
                new WorkspaceProfile(
                    workspace.Profile.ProfileName,
                    workspace.Profile.TitleIds,
                    paths,
                    workspace.Profile.ExternalTools,
                    workspace.Profile.GdbStub),
                workspace.InputSha256);

            var assets = await new WorkspaceArchiveUiTraceAssetSource().GetAssetsAsync(
                configured,
                CancellationToken.None);
            var read = await ReadAssetsAsync(assets);

            Assert.Equal(
                [UiTraceAssetKind.Xq, UiTraceAssetKind.Anmc, UiTraceAssetKind.Imgc],
                read.Select(asset => asset.Kind));
            Assert.All(assets, asset => Assert.StartsWith("xpck://", asset.Uri, StringComparison.Ordinal));
            Assert.Equal(
                [new byte[] { 0x16 }, new byte[] { 0x11, 0x12 }, new byte[] { 0x13, 0x14, 0x15 }],
                read.Select(asset => asset.Bytes));
        }
        finally
        {
            File.Delete(archivePath);
        }
    }

    [Fact]
    public async Task AssetSourceLoadsCompressedLevel5ArchiveAndOpensEachPayloadSlice()
    {
        var archiveBytes = new Level5Arc0ArchiveBuilder()
            .AddFile("ui", "layout.xa", [0x01, 0x02])
            .AddFile("ui", "texture.xi", [0x03, 0x04, 0x05])
            .AddFile("scripts", "menu.xq", [0x06])
            .AddFile("data", "ignored.bin", [0x07])
            .WithMethods(3, 0, 2, 1)
            .Build();
        var archivePath = Path.Combine(
            Path.GetTempPath(),
            $"arcprobe-ui-level5-{Guid.NewGuid():N}.fa");
        await File.WriteAllBytesAsync(archivePath, archiveBytes);
        try
        {
            var workspace = UseCaseTestData.CreateWorkspace(modCodeIpsPath: null);
            var paths = workspace.Profile.Paths with
            {
                VanillaFaPath = archivePath,
                ModFaPath = null,
            };
            var configured = new WorkspaceContext(
                new WorkspaceProfile(
                    workspace.Profile.ProfileName,
                    workspace.Profile.TitleIds,
                    paths,
                    workspace.Profile.ExternalTools,
                    workspace.Profile.GdbStub),
                workspace.InputSha256);
            var source = new WorkspaceArchiveUiTraceAssetSource();

            var assets = await source.GetAssetsAsync(configured, CancellationToken.None);
            var read = await ReadAssetsAsync(assets);

            Assert.Equal(
                [UiTraceAssetKind.Xq, UiTraceAssetKind.Anmc, UiTraceAssetKind.Imgc],
                read.Select(asset => asset.Kind));
            Assert.Equal(
                ["scripts/menu.xq", "ui/layout.xa", "ui/texture.xi"],
                read.Select(asset => asset.VirtualPath));
            Assert.Equal(new byte[] { 0x06 }, read[0].Bytes);
            Assert.Equal(new byte[] { 0x01, 0x02 }, read[1].Bytes);
            Assert.Equal(new byte[] { 0x03, 0x04, 0x05 }, read[2].Bytes);

            using (new FileStream(archivePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
            }
        }
        finally
        {
            File.Delete(archivePath);
        }
    }

    private static async Task<(UiTraceAssetKind Kind, string VirtualPath, byte[] Bytes)[]> ReadAssetsAsync(
        IReadOnlyList<UiTraceAsset> assets)
    {
        var result = new List<(UiTraceAssetKind, string, byte[])>();
        foreach (var asset in assets)
        {
            await using var stream = await asset.OpenReadAsync(CancellationToken.None);
            using var copy = new MemoryStream();
            await stream.CopyToAsync(copy, CancellationToken.None);
            result.Add((asset.Kind, asset.VirtualPath, copy.ToArray()));
        }

        return result.ToArray();
    }
}
