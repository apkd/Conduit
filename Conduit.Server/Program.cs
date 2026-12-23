using System.CommandLine;
using System.ComponentModel;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using Conduit;
using ModelContextProtocol.Protocol;
using ZLogger;

const string AgentInstructionsText =
    """
    # Unity MCP usage instructions
    Use the Unity MCP tools to prototype solutions, validate code compilation and run tests.
    Invoke the `restart` tool in case of instability.
    Don't build the Unity solution manually; simply call `refresh_asset_database` after making any code changes.
    When dealing with assets and GameObjects, `search`, `show`, `to_json`, `from_json_overwrite`, `find_missing_scripts`, `get_dependencies`, `find_references_to` and `reimport_assets` are your friends.
    When working with code, you can use `reflect` to browse types and members, and `view_burst_asm` to validate Burst-compiled code.
    Use `help` once to get instructions about the common query format used in `search`, `show`, `Search<T>` calls in `execute_code`, etc.
    Prototyping with `detour`: Use this tool to replace a method's implementation at runtime. You can *patch a method without reloading the domain*, and then `execute_code` to check whether the intended behavior works. This is extremely useful for prototyping, validating ideas without committing to them, and debugging.
    Never run the Unity executable manually. Never kill the Unity process. Use the `restart` command instead, this tool is robust and creates the correct environment for Unity MCP.
    Never build the Unity solution manually. Never `dotnet build Assembly-CSharp.csproj` to validate your changes. Call `refresh_asset_database` after making code changes instead, this is the correct way to import changed assets and trigger script compilation.
    """;

var httpOption = new Option<bool>("--http")
{
    Description = "Run the MCP server over HTTP instead of stdio.",
};

var urlOption = new Option<string?>("--url")
{
    Description = "HTTP listen URL when running with --http.",
};

var portOption = new Option<ushort?>("--port")
{
    Description = "HTTP port when running with --http. Uses 127.0.0.1 unless --url is provided.",
};

var logFileOption = new Option<string?>("--log-file")
{
    Description = "Write the server log to this file (stdio or HTTP).",
};

var clientSideTimeoutOption = new Option<int?>("--client-side-timeout")
{
    Description = "Client tool-call timeout in seconds. Return progress before a long operation exceeds it.",
};

var tokenFileOption = new Option<string?>("--token-file")
{
    Description = "Enable HTTP bearer token authentication using a token file; read once at startup.",
};

var tokenSha256FileOption = new Option<string?>("--token-sha256-file")
{
    Description = "Enable HTTP bearer token authentication using a SHA-256 fingerprint file (hex). Alternative to --token-file.",
};

var protectProcessOption = new Option<bool>("--protect-process")
{
    Description = "Block ordinary memory inspection and crash dumps on Linux. Requires --http and DOTNET_EnableDiagnostics=0 at startup.",
};

var updateOption = new Option<bool>("--update", "-U")
{
    Description = "Download the latest GitHub release executable and replace the current one.",
};

var printAgentInstructionsOption = new Option<bool>("--print-agent-instructions")
{
    Description = "Print Unity MCP usage instructions when run from a Unity project.",
};

var rootCommand = new RootCommand("Conduit MCP server")
{
    httpOption,
    urlOption,
    portOption,
    logFileOption,
    clientSideTimeoutOption,
    tokenFileOption,
    tokenSha256FileOption,
    protectProcessOption,
    updateOption,
    printAgentInstructionsOption,
};

rootCommand.SetAction(async parseResult =>
    {
        if (parseResult.GetValue(printAgentInstructionsOption))
        {
            if (LooksLikeUnityProject(Environment.CurrentDirectory))
                Console.Out.WriteLine(AgentInstructionsText);

            return 0;
        }

        if (parseResult.GetValue(updateOption))
        {
            try
            {
                var result = await SelfUpdater.UpdateAsync(CancellationToken.None);
                Console.Out.WriteLine(result.Message);
                return 0;
            }
            catch (Exception exception)
            {
                Console.Error.WriteLine($"Update failed: {exception.Message}");
                return 1;
            }
        }

        var http = parseResult.GetValue(httpOption);
        var url = parseResult.GetValue(urlOption);
        var port = parseResult.GetValue(portOption);
        var tokenFile = parseResult.GetValue(tokenFileOption);
        var tokenSha256File = parseResult.GetValue(tokenSha256FileOption);
        var protectProcess = parseResult.GetValue(protectProcessOption);
        var logFile = parseResult.GetValue(logFileOption);
        var clientTimeout = parseResult.GetValue(clientSideTimeoutOption);
        if (!http && (tokenFile is not null || tokenSha256File is not null || protectProcess))
        {
            Console.Error.WriteLine("--token-file, --token-sha256-file and --protect-process require --http.");
            return 1;
        }

        try
        {
            if (OperatingSystem.IsWindows() && Environment.ProcessPath is { } executablePath)
                SelfUpdater.DeleteReplacedExecutables(executablePath);

            if (http)
                return await RunHttpAsync(url, port, tokenFile, tokenSha256File, protectProcess, logFile, clientTimeout);

            await RunStdioAsync(logFile, clientTimeout);
            return 0;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            Console.Error.WriteLine($"Server startup failed: {exception.Message}");
            return 1;
        }
    }
);

return await rootCommand.Parse(args).InvokeAsync();

static bool LooksLikeUnityProject(string path) =>
    Directory.Exists(Path.Combine(path, "Assets"))
    && Directory.Exists(Path.Combine(path, "Packages"))
    && File.Exists(Path.Combine(path, "ProjectSettings", "ProjectVersion.txt"));

static async Task RunStdioAsync(string? logFile, int? clientTimeout)
{
    var builder = Host.CreateApplicationBuilder(
        new HostApplicationBuilderSettings
        {
            Args = GetHostArguments(),
        }
    );
    ConfigureCommon(builder.Configuration, builder.Logging, builder.Services, logFile, clientTimeout);
    builder.Services
        .AddMcpServer()
        .WithRequestFilters(filters =>
        {
            filters.AddCallToolFilter(ReplyLimitFilter.Apply);
            filters.AddCallToolFilter(ToolCallArgumentValidationFilter.Apply);
            filters.AddCallToolFilter(EditorIdleCloseToolFilter.Apply);
        })
        .WithStdioServerTransport()
        .WithTools<UnityTools>(CreateToolSerializerOptions());

    var host = builder.Build();
    // a closed input means that the client is gone. nobody waits for its calls anymore, so cancel them and exit.
    _ = host.Services.GetRequiredService<ITransport>().MessageReader.Completion.ContinueWith(
        _ => host.Services.GetRequiredService<IHostApplicationLifetime>().StopApplication(),
        TaskScheduler.Default
    );
    await host.RunAsync();
}

static async Task<int> RunHttpAsync(
    string? url,
    ushort? port,
    string? tokenFile,
    string? tokenSha256File,
    bool protectProcess,
    string? logFile,
    int? clientTimeout)
{
    Func<HttpContext, RequestDelegate, Task> authenticate;
    try
    {
        if (protectProcess)
            ProcessProtection.Enable();

        authenticate = HttpTokenAuthentication.Load(tokenFile, tokenSha256File);
    }
    catch (Exception exception) when (exception is ArgumentException or IOException or UnauthorizedAccessException
        or PlatformNotSupportedException or Win32Exception)
    {
        Console.Error.WriteLine($"HTTP startup failed: {exception.Message}");
        return 1;
    }

    var builder = WebApplication.CreateBuilder(
        new WebApplicationOptions
        {
            Args = GetHostArguments(),
        }
    );
    if (ResolveHttpUrl(url, port) is { Length: > 0 } resolvedUrl)
        builder.WebHost.UseUrls(resolvedUrl);
    // the token is checked before the body is read, and large snippets or JSON patches must work as they do over stdio.
    builder.WebHost.ConfigureKestrel(static options => options.Limits.MaxRequestBodySize = null);

    ConfigureCommon(builder.Configuration, builder.Logging, builder.Services, logFile, clientTimeout);
    builder.Services
        .AddHttpContextAccessor()
        .AddMcpServer()
        .WithRequestFilters(filters =>
        {
            filters.AddCallToolFilter(HttpSessions.HandleCancellation);
            filters.AddCallToolFilter(ReplyLimitFilter.Apply);
            filters.AddCallToolFilter(ToolCallArgumentValidationFilter.Apply);
            filters.AddCallToolFilter(EditorIdleCloseToolFilter.Apply);
        })
        .WithHttpTransport(options => options.SessionMigrationHandler = new HttpSessions())
        .WithTools<UnityTools>(CreateToolSerializerOptions());

    var app = builder.Build();
    app.Use(authenticate);
    app.Use(HttpJsonRpcError.HandleParseErrorsAsync);
    app.Use(HttpSessions.EndCancelledRequestsAsync);
    app.MapMcp();
    await app.RunAsync();
    return 0;
}

static string? ResolveHttpUrl(string? url, ushort? port)
{
    if (url is { Length: > 0 })
        return url;

    if (port is > 0)
        return $"http://127.0.0.1:{port.Value}";

    return Environment.GetEnvironmentVariable("ASPNETCORE_URLS");
}

static string[] GetHostArguments() =>
[
    // configuration is read once at startup; a recursive working-tree watcher provides no value.
    "--hostBuilder:reloadConfigOnChange=false",
];

static void ConfigureCommon(
    ConfigurationManager configuration,
    ILoggingBuilder logging,
    IServiceCollection services,
    string? logFile,
    int? clientTimeout
)
{
    configuration.AddEnvironmentVariables(prefix: ConduitEnvironment.Prefix);

    logging.ClearProviders();
    logging.AddConsole(options => options.LogToStandardErrorThreshold = LogLevel.Trace);
    var serverLogPath = ConduitHostPaths.GetServerLogPath(logFile);
    if (Path.GetDirectoryName(serverLogPath) is { Length: > 0 } logDirectoryPath)
        Directory.CreateDirectory(logDirectoryPath);

    logging.AddZLoggerFile(serverLogPath);

    var hostConfiguration = configuration.Get<ConduitHostConfiguration>() ?? new();
    services.AddSingleton(hostConfiguration);
    var options = hostConfiguration.ToOptions(clientTimeout);
    if (hostConfiguration.TimingDirectory is { Length: > 0 } directory)
        services.AddSingleton(_ => new TimingWriter(directory));
    services.AddSingleton(provider =>
    {
        options.Timings = provider.GetService<TimingWriter>();
        return options;
    });
    services.AddSingleton(TimeProvider.System);
    services.AddSingleton<RecentProjectStore>();
    services.AddSingleton<UnityProjectRegistry>();
    services.AddSingleton<UnityPlayerDiscovery>();
    services.AddSingleton<UnityBridgeClient>();
    services.AddHostedService<SnippetCompilerWarmup>();
    services.AddSingleton<SnippetCompiler>();
    services.AddSingleton<DetourCompiler>();
    services.AddSingleton<UnityProjectEnvironmentInspector>();
    services.AddSingleton<UnityEditorProcessController>();
    services.AddSingleton<UnitySceneReloadPromptRecovery>();
    services.AddSingleton<UnityProjectOperations>();
}

static JsonSerializerOptions CreateToolSerializerOptions()
    => new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        WriteIndented = true,
        TypeInfoResolver = ConduitJsonContext.Default,
    };
