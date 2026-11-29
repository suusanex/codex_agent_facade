#:sdk Microsoft.NET.Sdk.Web
#:property TargetFramework=net10.0
#:property OutputType=WinExe
#:property Nullable=enable
#:property ImplicitUsings=enable
#:property PublishAot=false
#:property PackAsTool=false
#:property NoWarn=CA2266
#:package ModelContextProtocol.AspNetCore@2.2.0
#:package NLog.Extensions.Logging@6.2.0
#:include AgentFacade.cs
#:include ProcessRunner.cs
#:include AgentRunLog.cs
#:include SecretRedactor.cs
#:include FacadeLogging.cs
#:include GitHubCopilotDriver.cs
#:include GrokInternalLog.cs
#:include GrokPlanSession.cs
#:include GrokBuildDriver.cs
#:include CursorCliDriver.cs
#:include CodexCliDriver.cs
#:include AntigravityCliDriver.cs
#:include JulesApiClient.cs
#:include JulesDriver.cs
#:include AgentTools.cs
#:include McpPublicContract.cs
#:include AgentJob.cs
#:include AgentJobService.cs
#:include RunLogViewerLauncher.cs
#:include FacadeUserConfig.cs
#:include McpHttpHost.cs

using Microsoft.Extensions.Logging;

var logDirectory = FacadeLogging.GetDefaultDirectory();
using var nlogFactory = FacadeLogging.CreateNLogFactory(logDirectory);
using var loggerFactory = FacadeLogging.CreateLoggerFactory(nlogFactory);
using var loggerScope = FacadeLog.UseLoggerFactory(loggerFactory);
var logger = loggerFactory.CreateLogger(FacadeLogging.LoggerCategory);

try
{
    logger.LogInformation("Starting Codex Agent Facade.");
    var envOptions = McpHttpHost.FromEnvironment();
    var options = new McpHttpHostOptions
    {
        Token = envOptions.Token,
        Port = envOptions.Port,
        LogFactory = nlogFactory,
        ServerLogDirectory = logDirectory,
        RunLogViewerLauncher = new WindowsRunLogViewerLauncher(
            new FileRunLogViewerSettingsSource(FacadeUserConfig.GetDefaultPath())),
    };
    await using var app = McpHttpHost.Create(args, options);
    await app.StartAsync();
    logger.LogInformation("Listening on {Endpoint}", McpHttpHost.GetMcpEndpoint(app));
    await app.WaitForShutdownAsync();
    logger.LogInformation("Stopped.");
}
catch (Exception ex)
{
    CliJson.TraceException(ex);
    throw;
}
