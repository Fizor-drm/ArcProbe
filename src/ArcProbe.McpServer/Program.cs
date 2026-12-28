using ArcProbe.Application.Composition;
using ArcProbe.Application.Mcp;
using ArcProbe.Application.Workspace;
using ArcProbe.McpServer;
using ArcProbe.McpServer.Transport;
using ArcProbe.Vfs.Archives;

return await RunAsync(args);

static async Task<int> RunAsync(string[] arguments)
{
    if (arguments.Contains("--help", StringComparer.Ordinal))
    {
        Console.Error.WriteLine(Usage);
        return 0;
    }

    McpServerOptions options;
    try
    {
        options = McpServerOptions.Parse(arguments);
    }
    catch (ArgumentException exception)
    {
        Console.Error.WriteLine(exception.Message);
        Console.Error.WriteLine(Usage);
        return 2;
    }

    using var cancellation = new CancellationTokenSource();
    ConsoleCancelEventHandler cancelHandler = (_, eventArguments) =>
    {
        eventArguments.Cancel = true;
        cancellation.Cancel();
    };
    Console.CancelKeyPress += cancelHandler;
    try
    {
        var profile = await new WorkspaceProfileLoader().LoadAsync(
            options.ProfilePath,
            cancellation.Token);
        var services = ApplicationServices.CreateProductionWithRizin(
            profile,
            new ArchiveFileVfs(profile.Paths.VanillaFaPath));
        var facade = new ArcProbeToolFacade(services, options.ProfilePath);
        var server = new McpServerHost(facade, Console.Error);

        switch (options.Transport)
        {
            case McpTransportKind.Stdio:
                {
                    var stdio = new StdioTransport(
                        server,
                        Console.OpenStandardInput(),
                        Console.OpenStandardOutput(),
                        Console.Error);
                    await stdio.RunAsync(cancellation.Token);
                    break;
                }
            case McpTransportKind.Sse:
                {
                    var sse = new SseTransport(server);
                    await using var application = sse.BuildApplication(options.ListenAddresses);
                    await application.RunAsync(cancellation.Token);
                    break;
                }
            default:
                throw new InvalidOperationException($"Unsupported MCP transport '{options.Transport}'.");
        }

        return 0;
    }
    catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
    {
        return 0;
    }
    catch (Exception exception)
    {
        Console.Error.WriteLine($"ArcProbe MCP server failed: {exception.Message}");
        return 2;
    }
    finally
    {
        Console.CancelKeyPress -= cancelHandler;
    }
}

partial class Program
{
    private const string Usage =
        "Usage: ArcProbe.McpServer --transport stdio --profile <profile>\n" +
        "       ArcProbe.McpServer --transport sse --profile <profile> --url <http-or-https-origin> [--url ...]";
}
