#:sdk Microsoft.NET.Sdk.Web
#:property TargetFramework=net10.0
#:property Nullable=enable
#:property ImplicitUsings=enable
#:property PublishAot=false
#:property PackAsTool=false
#:property NoWarn=CA2266
#:package Ardalis.SingleFileTestRunner.xUnitV3@1.1.0
#:package Microsoft.Extensions.TimeProvider.Testing@9.0.0
#:package ModelContextProtocol.AspNetCore@2.2.0
#:package NLog.Extensions.Logging@6.2.0
#:include ../src/AgentFacade.cs
#:include ../src/ProcessRunner.cs
#:include ../src/AgentRunLog.cs
#:include ../src/SecretRedactor.cs
#:include ../src/FacadeLogging.cs
#:include ../src/GitHubCopilotDriver.cs
#:include ../src/GrokInternalLog.cs
#:include ../src/GrokPlanSession.cs
#:include ../src/GrokBuildDriver.cs
#:include ../src/CursorCliDriver.cs
#:include ../src/CodexCliDriver.cs
#:include ../src/AntigravityCliDriver.cs
#:include ../src/JulesApiClient.cs
#:include ../src/JulesDriver.cs
#:include ../src/AgentTools.cs
#:include ../src/McpPublicContract.cs
#:include ../src/AgentJob.cs
#:include ../src/AgentJobService.cs
#:include ../src/RunLogViewerLauncher.cs
#:include ../src/FacadeUserConfig.cs
#:include ../src/RunLogViewerSession.cs
#:include ../src/McpHttpHost.cs
#:include ../src/AgentCli.cs
#:include GrokInternalCompletionTests.cs
#:include GrokPlanTests.cs
#:include AntigravityJulesTests.cs
#:include SessionBindingTests.cs

using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using System.Net;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Ardalis.SingleFileTestRunner;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using NLog.Targets;
using Xunit;

return await TestRunner.RunTestsAsync();

internal static class TestRunLogs
{
    public static AgentRunLogFactory CreateFactory(TimeProvider? timeProvider = null)
    {
        var directory = Directory.CreateTempSubdirectory("caf-runlog-").FullName;
        return new AgentRunLogFactory(directory, timeProvider ?? TimeProvider.System);
    }

    public static IAgentRunLog CreateLog(TimeProvider? timeProvider = null)
    {
        return CreateFactory(timeProvider).Start(
            new AgentRunRequest(AgentFacade.GrokBuildAgent, "go", Path.GetTempPath(), null, null));
    }

    public static string ReadShared(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    public static string RequiredArgument(IReadOnlyList<string> args, string name)
    {
        var index = args.ToList().IndexOf(name);
        if (index < 0 || index + 1 >= args.Count)
        {
            throw new InvalidOperationException("Missing argument " + name + ".");
        }

        return args[index + 1];
    }
}

public sealed class StubProcessLifetime : IProcessLifetime
{
    public int Id { get; set; } = 42;
    public bool HasExited { get; set; }
    public DateTimeOffset StartedAt { get; set; }
}

public sealed class RecordingProcessRunner : IProcessRunner
{
    internal const string CursorCatalogFixture = """
        composer-2.5 - Composer 2.5
        composer-2.5-fast - Composer 2.5 Fast
        composer-2.5-medium - Composer 2.5 Medium
        grok-4.7-medium - Grok 4.7 Medium
        claude-opus-4-8-high - Claude Opus 4.8 1M
        claude-opus-4-8-high-fast - Claude Opus 4.8 1M Fast
        claude-opus-4-8-thinking-high - Claude Opus 4.8 1M Thinking
        gpt-5.3-codex - Codex 5.3
        gpt-5.3-codex-fast - Codex 5.3 Fast
        gpt-5.3-codex-high - Codex 5.3 High
        gpt-5.5-extra-high - GPT-5.5 Extra High
        gpt-5.5-extra-high-fast - GPT-5.5 Extra High Fast
        alpha-turbo - Alpha Turbo
        alpha-turbo-fast - Alpha Turbo Fast
        beta-turbo - Beta Turbo
        beta-turbo-fast - Beta Turbo Fast

        """;
    public ProcessRunRequest? LastRequest { get; private set; }

    /// <summary>
    /// スタブは引数を解釈しない。新規実行の <c>--session-id</c> を CLI が採用した体で、stdout の session フィールドを合わせる。
    /// 不一致を見るテストは false にする。
    /// </summary>
    public bool HonorPreallocatedSessionId { get; set; } = true;

    private static readonly Regex SessionFieldPattern = new(
        "(\"(?:sessionId|session_id|sessionID)\"\\s*:\\s*\")[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}(\")",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly Regex ResumeHintPattern = new(
        "(--resume(?:=|\\s+))[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);
    public ProcessRunResult Result { get; set; } = new(0, "{}", "");
    public Exception? ExceptionToThrow { get; set; }
    public TaskCompletionSource<bool>? Gate { get; set; }
    public CancellationToken LastCancellationToken { get; private set; }
    public bool HoldForCompletion { get; set; }
    public ProcessRunResult? CompletionResult { get; set; }
    public IReadOnlyList<string> LinesAfterSignal { get; set; } = Array.Empty<string>();
    public Exception? ExceptionAfterSignal { get; set; }
    public Task StartedTask => _started.Task;
    private TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource<ProcessRunResult> _natural = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Action<string>? _stdout;
    private Action<string>? _stderr;

    public void EmitStdout(string line)
    {
        _stdout?.Invoke(AdaptStdout(line, _stdoutSessionId));
    }

    public void EmitStderr(string line)
    {
        _stderr?.Invoke(line);
    }

    public void CompleteNaturally(ProcessRunResult result)
    {
        foreach (var line in SplitLines(result.StandardOutput))
        {
            _stdout?.Invoke(AdaptStdout(line, _stdoutSessionId));
        }

        foreach (var line in SplitLines(result.StandardError))
        {
            _stderr?.Invoke(line);
        }

        _natural.TrySetResult(result);
    }
    private int _callCount;
    public int CallCount => _callCount;
    public StubProcessLifetime ProcessLifetime { get; } = new();
    public Func<DateTimeOffset> StartedAtClock { get; set; } = static () => TimeProvider.System.GetUtcNow();

    public async Task<ProcessRunResult> RunAsync(ProcessRunRequest request, CancellationToken cancellationToken)
    {
        if (request.Arguments.Count == 1 && request.Arguments[0] == "models")
        {
            Interlocked.Increment(ref _callCount);
            LastCancellationToken = cancellationToken;
            cancellationToken.ThrowIfCancellationRequested();
            return new ProcessRunResult(0, CursorCatalogFixture, "");
        }

        LastRequest = request;
        var stdoutSessionId = FindPreallocatedSessionId(request.Arguments);
        _stdoutSessionId = stdoutSessionId;
        Interlocked.Increment(ref _callCount);
        LastCancellationToken = cancellationToken;
        cancellationToken.ThrowIfCancellationRequested();
        if (ExceptionToThrow is not null)
        {
            throw ExceptionToThrow;
        }

        ProcessLifetime.StartedAt = StartedAtClock();
        request.OnProcessStarted?.Invoke(ProcessLifetime);
        request.OnLaunchResolved?.Invoke(new ProcessLaunchInfo(
            request.FileName,
            request.FileName,
            request.FileName,
            request.Arguments,
            request.Arguments,
            UsedWindowsCmdWrapper: false));
        _stdout = request.StdoutLineCallback;
        _stderr = request.StderrLineCallback;
        _started.TrySetResult();

        if (HoldForCompletion)
        {
            using var registration = cancellationToken.Register(() => _natural.TrySetCanceled(cancellationToken));
            var signal = request.Completion?.Task ?? Task.Delay(Timeout.Infinite, cancellationToken);
            while (true)
            {
                await Task.WhenAny(signal, _natural.Task).ConfigureAwait(false);
                if (_natural.Task.IsCompleted)
                {
                    return await _natural.Task.ConfigureAwait(false);
                }

                if (request.Completion?.IsSignaled == true)
                {
                    if (ExceptionAfterSignal is not null)
                    {
                        throw ExceptionAfterSignal;
                    }

                    foreach (var line in LinesAfterSignal)
                    {
                        request.StdoutLineCallback?.Invoke(AdaptStdout(line, stdoutSessionId));
                    }

                    return CompletionResult ?? Result;
                }

                cancellationToken.ThrowIfCancellationRequested();
            }
        }

        if (Gate is not null)
        {
            using var registration = cancellationToken.Register(() => Gate.TrySetCanceled(cancellationToken));
            await Gate.Task.ConfigureAwait(false);
        }

        foreach (var line in SplitLines(Result.StandardOutput))
        {
            request.StdoutLineCallback?.Invoke(AdaptStdout(line, stdoutSessionId));
        }

        foreach (var line in SplitLines(Result.StandardError))
        {
            request.StderrLineCallback?.Invoke(line);
        }

        return Result;
    }

    internal static IEnumerable<string> SplitLines(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            yield break;
        }

        var normalized = text.Replace("\r\n", "\n", StringComparison.Ordinal);
        var lines = normalized.Split('\n');
        var count = lines.Length;
        if (count > 0 && lines[^1].Length == 0)
        {
            count--;
        }

        for (var i = 0; i < count; i++)
        {
            yield return lines[i];
        }
    }

    private string? _stdoutSessionId;

    private string? FindPreallocatedSessionId(IReadOnlyList<string> arguments)
    {
        if (!HonorPreallocatedSessionId)
        {
            return null;
        }

        for (var i = 0; i < arguments.Count - 1; i++)
        {
            if (string.Equals(arguments[i], "--session-id", StringComparison.Ordinal))
            {
                return arguments[i + 1];
            }
        }

        return null;
    }

    private static string AdaptStdout(string line, string? sessionId)
    {
        if (sessionId is null)
        {
            return line;
        }

        // ${n} にする。$1 の直後が UUID の数字だと、存在しないグループ番号として置換が壊れる。
        line = SessionFieldPattern.Replace(line, "${1}" + sessionId + "${2}");
        return ResumeHintPattern.Replace(line, "${1}" + sessionId);
    }
}

[CollectionDefinition("global-facade-logger", DisableParallelization = true)]
public sealed class GlobalFacadeLoggerCollection
{
}

internal static class TestCopilot
{
    public static string CreateExecutable()
    {
        var path = Path.Combine(Directory.CreateTempSubdirectory("caf-copilot-exe-").FullName, "copilot.exe");
        File.WriteAllBytes(path, []);
        return path;
    }

    public static IGitHubCopilotSettingsSource SettingsFor(string executable)
    {
        return new FixedGitHubCopilotSettingsSource(executable);
    }

    public static GitHubCopilotDriver CreateDriver(IProcessRunner runner, Func<string>? allocateSessionId = null)
    {
        return GitHubCopilotDriver.Create(runner, SettingsFor(CreateExecutable()), allocateSessionId);
    }
}

internal sealed class FixedGitHubCopilotSettingsSource(string executable) : IGitHubCopilotSettingsSource
{
    public GitHubCopilotSettings Load()
    {
        return new GitHubCopilotSettings(executable);
    }
}

[Collection("global-facade-logger")]
public class AgentFacadeTests
{
    [Fact]
    public async Task UnknownAgentThrows()
    {
        var facade = CreateFacade(out _);
        var ex = await Assert.ThrowsAsync<ArgumentException>(() => facade.RunAsync(
            new AgentRunRequest("unknown", "do work", Path.GetTempPath(), null, null),
            onStdoutLine: null,
            CancellationToken.None));
        Assert.Contains("Unknown agent", ex.Message, StringComparison.Ordinal);
        Assert.Contains(AgentFacade.GitHubCopilotAgent, ex.Message, StringComparison.Ordinal);
        Assert.Contains(AgentFacade.GrokBuildAgent, ex.Message, StringComparison.Ordinal);
        Assert.Contains(AgentFacade.CursorAgent, ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task EmptyPromptThrows()
    {
        var facade = CreateFacade(out _);
        await Assert.ThrowsAsync<ArgumentException>(() => facade.RunAsync(
            new AgentRunRequest(AgentFacade.GitHubCopilotAgent, "  ", Path.GetTempPath(), null, null),
            onStdoutLine: null,
            CancellationToken.None));
    }

    [Fact]
    public async Task EmptyWorkingDirectoryThrows()
    {
        var facade = CreateFacade(out _);
        await Assert.ThrowsAsync<ArgumentException>(() => facade.RunAsync(
            new AgentRunRequest(AgentFacade.GrokBuildAgent, "do work", " ", null, null),
            onStdoutLine: null,
            CancellationToken.None));
    }

    [Fact]
    public async Task ModelValidationErrorIsTracedOnDirectRunAsync()
    {
        var capturing = new CapturingLoggerFactory();
        using (FacadeLog.UseLoggerFactory(capturing))
        {
            var facade = CreateFacade(out var runner);
            var ex = await Assert.ThrowsAsync<ArgumentException>(() => facade.RunAsync(
                new AgentRunRequest(
                    AgentFacade.CursorAgent,
                    "hello",
                    Path.GetTempPath(),
                    null,
                    null,
                    Model: "a\nb"),
                onStdoutLine: null,
                CancellationToken.None));
            Assert.Contains("control characters", ex.Message, StringComparison.Ordinal);
            Assert.Equal(0, runner.CallCount);
            var trace = capturing.Logger.Buffer.ToString();
            Assert.Contains(nameof(ArgumentException), trace, StringComparison.Ordinal);
            Assert.Contains(ex.Message, trace, StringComparison.Ordinal);
            Assert.Contains("AgentFacade.Validate", trace, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task RoutesGitHubCopilot()
    {
        var facade = CreateFacade(out var runner);
        runner.Result = new ProcessRunResult(0, """{"type":"assistant","text":"ok","sessionId":"11111111-1111-1111-1111-111111111111"}""", "");
        var result = await facade.RunAsync(
            new AgentRunRequest(AgentFacade.GitHubCopilotAgent, "hello", Path.GetTempPath(), null, null),
            onStdoutLine: null,
            CancellationToken.None);
        Assert.True(Path.IsPathFullyQualified(runner.LastRequest!.FileName));
        Assert.True(File.Exists(runner.LastRequest.FileName));
        Assert.Equal(AgentFacade.GitHubCopilotAgent, result.Agent);
        Assert.Equal("ok", result.OutputText);
        Assert.False(string.IsNullOrWhiteSpace(result.RunId));
        Assert.True(File.Exists(result.EventsLogPath));
        Assert.True(File.Exists(result.TextLogPath));
    }

    [Fact]
    public async Task RoutesGrokBuild()
    {
        var facade = CreateFacade(out var runner);
        runner.Result = new ProcessRunResult(
            0,
            """
            {"type":"text","data":"hi"}
            {"type":"end","sessionId":"22222222-2222-2222-2222-222222222222"}
            """,
            "");
        var result = await facade.RunAsync(
            new AgentRunRequest(AgentFacade.GrokBuildAgent, "hello", Path.GetTempPath(), null, null),
            onStdoutLine: null,
            CancellationToken.None);
        Assert.Equal("grok", runner.LastRequest!.FileName);
        Assert.Equal(AgentFacade.GrokBuildAgent, result.Agent);
        Assert.Equal("hi", result.OutputText);
        Assert.Equal(TestRunLogs.RequiredArgument(runner.LastRequest.Arguments, "--session-id"), result.SessionId);
    }

    [Fact]
    public async Task RoutesCursor()
    {
        var facade = CreateFacade(out var runner);
        runner.Result = new ProcessRunResult(
            0,
            """
            {"type":"system","subtype":"init","session_id":"c6b62c6f-7ead-4fd6-9922-e952131177ff"}
            {"type":"assistant","message":{"role":"assistant","content":[{"type":"text","text":"pong"}]}}
            {"type":"result","subtype":"success","is_error":false,"result":"pong","session_id":"c6b62c6f-7ead-4fd6-9922-e952131177ff"}
            """,
            "");
        var result = await facade.RunAsync(
            new AgentRunRequest(AgentFacade.CursorAgent, "hello", Path.GetTempPath(), null, null),
            onStdoutLine: null,
            CancellationToken.None);
        Assert.Equal(CursorCliDriver.FileName, runner.LastRequest!.FileName);
        Assert.Equal(AgentFacade.CursorAgent, result.Agent);
        Assert.Equal("pong", result.OutputText);
        Assert.Equal("c6b62c6f-7ead-4fd6-9922-e952131177ff", result.SessionId);
        Assert.False(string.IsNullOrWhiteSpace(result.RunId));
        Assert.True(File.Exists(result.EventsLogPath));
        Assert.True(File.Exists(result.TextLogPath));
    }

    [Fact]
    public async Task ExplicitFastIsRejectedForCopilotAndGrokBeforeLaunch()
    {
        foreach (var agent in new[] { AgentFacade.GitHubCopilotAgent, AgentFacade.GrokBuildAgent })
        {
            var facade = CreateFacade(out var runner);
            var ex = await Assert.ThrowsAsync<ArgumentException>(() => facade.RunAsync(
                new AgentRunRequest(agent, "hello", Path.GetTempPath(), null, null, Fast: false),
                onStdoutLine: null,
                CancellationToken.None));
            Assert.Contains("does not support", ex.Message, StringComparison.Ordinal);
            Assert.Equal(0, runner.CallCount);
        }
    }

    private static AgentFacade CreateFacade(out RecordingProcessRunner runner)
    {
        return CreateFacade(out runner, out _);
    }

    internal static AgentFacade CreateFacade(out RecordingProcessRunner runner, out AgentRunLogFactory factory)
    {
        runner = new RecordingProcessRunner();
        factory = TestRunLogs.CreateFactory();
        return new AgentFacade(
            TestCopilot.CreateDriver(runner),
            new GrokBuildDriver(runner),
            new CursorCliDriver(runner),
            new CodexCliDriver(runner),
            factory);
    }
}

[Collection("global-facade-logger")]
public class CodexCliDriverTests
{
    [Fact]
    public void BuildArgumentsPreservesUnspecifiedOptionsAndMapsExplicitFalse()
    {
        var unspecified = CodexCliDriver.BuildArguments(new AgentRunRequest(
            AgentFacade.CodexAgent, "hello", @"C:\repo", null, null));
        Assert.DoesNotContain("service_tier=", unspecified);
        Assert.DoesNotContain("model_reasoning_effort=", unspecified);

        var specified = CodexCliDriver.BuildArguments(new AgentRunRequest(
            AgentFacade.CodexAgent, "continue", @"C:\repo", "thread-1", null,
            AutoApprove: false, Model: "gpt-6-luna", ReasoningEffort: "low", Fast: false));
        Assert.Contains("resume", specified);
        Assert.Contains("thread-1", specified);
        Assert.Contains("model_reasoning_effort=\"low\"", specified);
        Assert.Contains("service_tier=\"default\"", specified);
        Assert.Contains("sandbox_mode=\"read-only\"", specified);
        Assert.Contains("approval_policy=\"never\"", specified);
    }

    [Fact]
    public async Task ParsesCompletedJsonlAndUsesResumePromptOverStdin()
    {
        var runner = new RecordingProcessRunner
        {
            Result = new ProcessRunResult(0,
                "{\"type\":\"thread.started\",\"thread_id\":\"thread-2\"}\n"
                + "{\"type\":\"item.completed\",\"item\":{\"type\":\"agent_message\",\"text\":\"pong\"}}\n"
                + "{\"type\":\"turn.completed\"}", ""),
        };
        await using var log = TestRunLogs.CreateLog();
        var result = await new CodexCliDriver(runner).RunAsync(
            new AgentRunRequest(AgentFacade.CodexAgent, "say pong", @"C:\repo", "thread-2", null,
                ReasoningEffort: "low", Fast: false), log, onStdoutLine: null, CancellationToken.None);
        Assert.Equal("thread-2", result.SessionId);
        Assert.Equal("pong", result.OutputText);
        Assert.Equal("say pong", runner.LastRequest!.StandardInputText);
        Assert.Equal("resume", runner.LastRequest.Arguments[1]);
    }

    [Fact]
    public async Task NewCodexSessionUsesReturnedThreadId()
    {
        var runner = new RecordingProcessRunner
        {
            Result = new ProcessRunResult(0,
                "{\"type\":\"thread.started\",\"thread_id\":\"thread-new\"}\n"
                + "{\"type\":\"turn.completed\"}", ""),
        };
        await using var log = TestRunLogs.CreateLog();
        var result = await new CodexCliDriver(runner).RunAsync(
            new AgentRunRequest(AgentFacade.CodexAgent, "hello", @"C:\repo", null, null),
            log, onStdoutLine: null, CancellationToken.None);
        Assert.Equal("thread-new", result.SessionId);
        Assert.DoesNotContain("resume", runner.LastRequest!.Arguments);
    }

    [Fact]
    public async Task ResumeWithDifferentReturnedThreadIdFailsWithSessionMismatch()
    {
        var runner = new RecordingProcessRunner
        {
            Result = new ProcessRunResult(0,
                "{\"type\":\"thread.started\",\"thread_id\":\"thread-other\"}\n"
                + "{\"type\":\"turn.completed\"}", ""),
        };
        await using var log = TestRunLogs.CreateLog();
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => new CodexCliDriver(runner).RunAsync(
            new AgentRunRequest(AgentFacade.CodexAgent, "continue", @"C:\repo", "thread-requested", null),
            log, onStdoutLine: null, CancellationToken.None));

        Assert.Equal("session_mismatch", failure.Data[CliJson.FailureKindKey]);
        Assert.Contains("does not match the bound session", failure.Message, StringComparison.Ordinal);
        Assert.Contains("resume", runner.LastRequest!.Arguments);
        Assert.Contains("thread-requested", runner.LastRequest.Arguments);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RequestedFastFailsWhenCliOmitsUnsupportedPriorityEvenAfterCompletedTurn(bool resume)
    {
        const string warning = "Configured service tier `priority` is not advertised as supported for model `gpt-6-luna` and will be omitted from requests.";
        var runner = new RecordingProcessRunner
        {
            Result = new ProcessRunResult(0,
                "{\"type\":\"thread.started\",\"thread_id\":\"thread-fast\"}\n"
                + "{\"type\":\"item.completed\",\"item\":{\"type\":\"error\",\"message\":" + JsonSerializer.Serialize(warning) + "}}\n"
                + "{\"type\":\"turn.completed\"}", ""),
        };
        await using var log = TestRunLogs.CreateLog();

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => new CodexCliDriver(runner).RunAsync(
            new AgentRunRequest(AgentFacade.CodexAgent, "hello", Path.GetTempPath(), resume ? "thread-fast" : null, null,
                Model: "gpt-6-luna", Fast: true),
            log, onStdoutLine: null, CancellationToken.None));

        Assert.Equal("option_not_applied", failure.Data[CliJson.FailureKindKey]);
        Assert.Contains(warning, failure.Message, StringComparison.Ordinal);
        Assert.Equal(resume, runner.LastRequest!.Arguments.Contains("resume", StringComparer.Ordinal));
    }

    [Theory]
    [InlineData(null)]
    [InlineData(false)]
    public async Task UnsupportedPriorityWarningDoesNotFailWhenFastWasNotRequested(bool? fast)
    {
        const string warning = "Configured service tier `priority` is not advertised as supported for model `gpt-6-luna` and will be omitted from requests.";
        var runner = new RecordingProcessRunner
        {
            Result = new ProcessRunResult(0,
                "{\"type\":\"thread.started\",\"thread_id\":\"thread-fast\"}\n"
                + "{\"type\":\"item.completed\",\"item\":{\"type\":\"error\",\"message\":" + JsonSerializer.Serialize(warning) + "}}\n"
                + "{\"type\":\"turn.completed\"}", ""),
        };
        await using var log = TestRunLogs.CreateLog();

        var result = await new CodexCliDriver(runner).RunAsync(
            new AgentRunRequest(AgentFacade.CodexAgent, "hello", Path.GetTempPath(), null, null, Fast: fast),
            log, onStdoutLine: null, CancellationToken.None);

        Assert.Equal("thread-fast", result.SessionId);
    }

    [Fact]
    public async Task UnrelatedCodexErrorItemDoesNotFailRequestedFast()
    {
        var runner = new RecordingProcessRunner
        {
            Result = new ProcessRunResult(0,
                "{\"type\":\"thread.started\",\"thread_id\":\"thread-fast\"}\n"
                + "{\"type\":\"item.completed\",\"item\":{\"type\":\"error\",\"message\":\"An unrelated warning.\"}}\n"
                + "{\"type\":\"turn.completed\"}", ""),
        };
        await using var log = TestRunLogs.CreateLog();

        var result = await new CodexCliDriver(runner).RunAsync(
            new AgentRunRequest(AgentFacade.CodexAgent, "hello", Path.GetTempPath(), null, null, Fast: true),
            log, onStdoutLine: null, CancellationToken.None);

        Assert.Equal("thread-fast", result.SessionId);
    }

    [Theory]
    [InlineData("{\"type\":\"turn.failed\",\"error\":{\"message\":\"later turn failure\"}}", "later turn failure")]
    [InlineData("{\"type\":\"error\",\"message\":\"later stream failure\"}", "later stream failure")]
    public async Task FastOmissionWarningDoesNotMaskLaterCodexFailure(string failureEvent, string expectedReason)
    {
        const string warning = "Configured service tier `priority` is not advertised as supported for model `gpt-6-luna` and will be omitted from requests.";
        var runner = new RecordingProcessRunner
        {
            Result = new ProcessRunResult(0,
                "{\"type\":\"thread.started\",\"thread_id\":\"thread-fast\"}\n"
                + "{\"type\":\"item.completed\",\"item\":{\"type\":\"error\",\"message\":" + JsonSerializer.Serialize(warning) + "}}\n"
                + failureEvent + "\n{\"type\":\"turn.completed\"}", ""),
        };
        await using var log = TestRunLogs.CreateLog();

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => new CodexCliDriver(runner).RunAsync(
            new AgentRunRequest(AgentFacade.CodexAgent, "hello", Path.GetTempPath(), null, null, Fast: true),
            log, onStdoutLine: null, CancellationToken.None));

        Assert.Equal("output_parse_failed", failure.Data[CliJson.FailureKindKey]);
        Assert.Contains(expectedReason, failure.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("did not apply the requested Fast setting", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task InvalidJsonAfterFastOmissionWarningKeepsParseFailureClassification()
    {
        const string warning = "Configured service tier `priority` is not advertised as supported for model `gpt-6-luna` and will be omitted from requests.";
        var runner = new RecordingProcessRunner
        {
            Result = new ProcessRunResult(0,
                "{\"type\":\"thread.started\",\"thread_id\":\"thread-fast\"}\n"
                + "{\"type\":\"item.completed\",\"item\":{\"type\":\"error\",\"message\":" + JsonSerializer.Serialize(warning) + "}}\n"
                + "not-json\n{\"type\":\"turn.completed\"}", ""),
        };
        await using var log = TestRunLogs.CreateLog();

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => new CodexCliDriver(runner).RunAsync(
            new AgentRunRequest(AgentFacade.CodexAgent, "hello", Path.GetTempPath(), null, null, Fast: true),
            log, onStdoutLine: null, CancellationToken.None));

        Assert.Equal("output_parse_failed", failure.Data[CliJson.FailureKindKey]);
        Assert.Contains("invalid JSONL", failure.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("did not apply the requested Fast setting", failure.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("{\"type\":\"turn.failed\",\"error\":{\"message\":\"nested turn reason\"}}", "nested turn reason")]
    [InlineData("{\"type\":\"error\",\"message\":\"top-level error reason\"}", "top-level error reason")]
    [InlineData("{\"type\":\"error\",\"error\":\"legacy error reason\"}", "legacy error reason")]
    public async Task CodexFailureEventsPreserveTheirReportedReason(string failureEvent, string expectedReason)
    {
        var runner = new RecordingProcessRunner
        {
            Result = new ProcessRunResult(0,
                "{\"type\":\"thread.started\",\"thread_id\":\"thread-failed\"}\n"
                + failureEvent + "\n{\"type\":\"turn.completed\"}", ""),
        };
        await using var log = TestRunLogs.CreateLog();

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => new CodexCliDriver(runner).RunAsync(
            new AgentRunRequest(AgentFacade.CodexAgent, "hello", Path.GetTempPath(), null, null),
            log, onStdoutLine: null, CancellationToken.None));

        Assert.Contains(expectedReason, failure.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("not-json")]
    [InlineData("not-json\n{\"type\":\"thread.started\",\"thread_id\":\"thread-2\"}\n{\"type\":\"turn.completed\"}")]
    [InlineData("[]\n{\"type\":\"thread.started\",\"thread_id\":\"thread-2\"}\n{\"type\":\"turn.completed\"}")]
    [InlineData("{\"type\":\"thread.started\",\"thread_id\":\"thread-2\"}")]
    [InlineData("{\"type\":\"thread.started\",\"thread_id\":\"thread-2\"}\n{\"type\":\"turn.failed\",\"message\":\"failed\"}\n{\"type\":\"turn.completed\"}")]
    [InlineData("{\"type\":\"thread.started\",\"thread_id\":\"thread-2\"}\n{\"type\":\"error\",\"message\":\"failed\"}\n{\"type\":\"turn.completed\"}")]
    public async Task IncompleteOrInvalidJsonlFailsClosed(string stdout)
    {
        var runner = new RecordingProcessRunner { Result = new ProcessRunResult(0, stdout, "") };
        await using var log = TestRunLogs.CreateLog();
        await Assert.ThrowsAsync<InvalidOperationException>(() => new CodexCliDriver(runner).RunAsync(
            new AgentRunRequest(AgentFacade.CodexAgent, "hello", Path.GetTempPath(), null, null),
            log, onStdoutLine: null, CancellationToken.None));
    }

    [Fact]
    public async Task InvalidJsonStdoutIsTracedWhenProcessExitsNonZero()
    {
        var capturing = new CapturingLoggerFactory();
        using (FacadeLog.UseLoggerFactory(capturing))
        {
            var runner = new RecordingProcessRunner
            {
                Result = new ProcessRunResult(7, "{invalid json", "process failed"),
            };
            await using var log = TestRunLogs.CreateLog();

            var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => new CodexCliDriver(runner).RunAsync(
                new AgentRunRequest(AgentFacade.CodexAgent, "hello", Path.GetTempPath(), null, null),
                log, onStdoutLine: null, CancellationToken.None));

            Assert.Equal("non_zero_exit", failure.Data[CliJson.FailureKindKey]);
            var trace = capturing.Logger.Buffer.ToString();
            Assert.Contains(nameof(JsonException), trace, StringComparison.Ordinal);
            Assert.Contains("CodexJsonlAccumulator.OnStdoutLine", trace, StringComparison.Ordinal);
            Assert.Contains("Path:", trace, StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(0)]
    public async Task CodexStructuredUsageLimitIsClassified(int exitCode)
    {
        var runner = new RecordingProcessRunner
        {
            Result = new ProcessRunResult(
                exitCode,
                "{\"type\":\"thread.started\",\"thread_id\":\"thread-limit\"}\n"
                + "{\"type\":\"turn.failed\",\"error\":{\"codex_error_info\":\"usage_limit_exceeded\",\"message\":\"You have hit your usage limit.\"}}\n",
                ""),
        };
        await using var log = TestRunLogs.CreateLog();

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => new CodexCliDriver(runner).RunAsync(
            new AgentRunRequest(AgentFacade.CodexAgent, "hello", Path.GetTempPath(), null, null),
            log, onStdoutLine: null, CancellationToken.None));

        var info = CliJson.CreateFailure(failure);
        Assert.Equal(AgentFailureKind.UsageLimit, info.Kind);
    }

    [Theory]
    [InlineData("rate_limit_exceeded", "Too many requests (429)")]
    [InlineData("rate_limit_reached", "Rate limit reached; retry later")]
    [InlineData("server_overloaded", "Server is overloaded")]
    public async Task CodexTransientRateLimitOrOverloadIsNotUsageLimit(string errorInfo, string message)
    {
        var runner = new RecordingProcessRunner
        {
            Result = new ProcessRunResult(
                1,
                "{\"type\":\"thread.started\",\"thread_id\":\"thread-rate\"}\n"
                + "{\"type\":\"turn.failed\",\"error\":{\"codex_error_info\":\"" + errorInfo + "\",\"message\":\"" + message + "\"}}\n",
                ""),
        };
        await using var log = TestRunLogs.CreateLog();

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => new CodexCliDriver(runner).RunAsync(
            new AgentRunRequest(AgentFacade.CodexAgent, "hello", Path.GetTempPath(), null, null),
            log, onStdoutLine: null, CancellationToken.None));

        var info = CliJson.CreateFailure(failure);
        Assert.NotEqual(AgentFailureKind.UsageLimit, info.Kind);
    }

    [Fact]
    public async Task CodexStderrUsageLimitIsClassified()
    {
        var runner = new RecordingProcessRunner
        {
            Result = new ProcessRunResult(1, "", "Error: You have hit your usage limit."),
        };
        await using var log = TestRunLogs.CreateLog();

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => new CodexCliDriver(runner).RunAsync(
            new AgentRunRequest(AgentFacade.CodexAgent, "hello", Path.GetTempPath(), null, null),
            log, onStdoutLine: null, CancellationToken.None));

        var info = CliJson.CreateFailure(failure);
        Assert.Equal(AgentFailureKind.UsageLimit, info.Kind);
    }
}

public class AgentJobServiceTests
{
    [Fact]
    public void StartReturnsRunningBeforeProcessCompletes()
    {
        var service = CreateService(out var runner, grokText: "ok");
        runner.Gate = NewGate();
        var started = service.Start("req-1", Grok("hello"));
        Assert.Equal(AgentJobStatus.Running, started.Status);
        Assert.Equal("req-1", started.RequestId);
        Assert.False(string.IsNullOrWhiteSpace(started.JobId));
        Assert.Equal(1, runner.CallCount);
        runner.Gate.SetResult(true);
    }

    [Fact]
    public async Task SameRequestIdDoesNotStartSecondWorker()
    {
        var service = CreateService(out var runner, grokText: "ok");
        runner.Gate = NewGate();
        var first = service.Start("req-dup", Grok("hello"));
        var second = service.Start("req-dup", Grok("hello"));
        Assert.Equal(first.JobId, second.JobId);
        Assert.Equal(1, runner.CallCount);
        runner.Gate.SetResult(true);
        var completed = await WaitAsync(service, first.JobId);
        Assert.Equal(AgentJobStatus.Completed, completed.Status);
        Assert.Equal("ok", completed.Result!.OutputText);
        Assert.Equal(first.JobId, completed.Result.RunId);
        Assert.Equal(1, runner.CallCount);
    }

    [Fact]
    public async Task SameRequestIdWithDifferentPromptFailsAndKeepsOriginalJob()
    {
        var service = CreateService(out var runner, grokText: "ok");
        runner.Gate = NewGate();
        var first = service.Start("req-conflict", Grok("hello"));
        var ex = Assert.Throws<ArgumentException>(() => service.Start("req-conflict", Grok("other")));
        Assert.Contains("already bound", ex.Message, StringComparison.Ordinal);
        Assert.Equal(1, runner.CallCount);
        Assert.Equal(AgentJobStatus.Running, service.Get(first.JobId).Status);
        runner.Gate.SetResult(true);
        var completed = await WaitAsync(service, first.JobId);
        Assert.Equal(AgentJobStatus.Completed, completed.Status);
    }

    [Fact]
    public void UnspecifiedModelMatchesFingerprintFromBeforeModelField()
    {
        var request = new AgentRunRequest(
            AgentFacade.CursorAgent,
            "hello",
            @"C:\repo",
            "sess",
            ["review"],
            AutoApprove: false);
        var historical = HistoricalFingerprintWithoutModel(request);
        Assert.Equal(historical, AgentJobService.ComputeRequestFingerprint(request));
        Assert.Equal(historical, AgentJobService.ComputeRequestFingerprint(request with { Model = null }));
        Assert.Equal(historical, AgentJobService.ComputeRequestFingerprint(request with { Model = "" }));
        Assert.Equal(historical, AgentJobService.ComputeRequestFingerprint(request with { Model = " \t " }));
        var composer = AgentJobService.ComputeRequestFingerprint(request with { Model = "composer-2" });
        var gpt = AgentJobService.ComputeRequestFingerprint(request with { Model = "gpt-5" });
        Assert.NotEqual(historical, composer);
        Assert.NotEqual(composer, gpt);
    }

    [Fact]
    public void WhitespaceOnlyModelKeepsOmissionSemanticsWithNewOptions()
    {
        var request = new AgentRunRequest(
            AgentFacade.CodexAgent,
            "hello",
            @"C:\repo",
            null,
            null,
            Fast: false);
        var fingerprint = AgentJobService.ComputeRequestFingerprint(request);
        Assert.Equal(fingerprint, AgentJobService.ComputeRequestFingerprint(request with { Model = null }));
        Assert.Equal(fingerprint, AgentJobService.ComputeRequestFingerprint(request with { Model = "" }));
        Assert.Equal(fingerprint, AgentJobService.ComputeRequestFingerprint(request with { Model = " \t " }));
        Assert.Equal(
            AgentJobService.ComputeRequestFingerprint(request with { SessionId = null, Skills = null }),
            AgentJobService.ComputeRequestFingerprint(request with { SessionId = "", Skills = [] }));
    }

    [Fact]
    public void ModelFingerprintDoesNotMatchSkillTextThatLooksLikeModelMarker()
    {
        var baseRequest = new AgentRunRequest(
            AgentFacade.CursorAgent,
            "hello",
            @"C:\repo",
            null,
            null,
            AutoApprove: true);
        var specified = baseRequest with { Model = "composer-2" };
        var skillNamedLikeMarker = baseRequest with { Skills = ["model=composer-2"] };
        var skillNamedLikeSuffix = baseRequest with { Skills = ["\u0001model=composer-2"] };
        var skillAndModel = baseRequest with { Skills = ["review"], Model = "composer-2" };
        var skillsOnly = baseRequest with { Skills = ["review", "model=composer-2"] };

        var specifiedFingerprint = AgentJobService.ComputeRequestFingerprint(specified);
        Assert.NotEqual(specifiedFingerprint, AgentJobService.ComputeRequestFingerprint(skillNamedLikeMarker));
        Assert.NotEqual(specifiedFingerprint, AgentJobService.ComputeRequestFingerprint(skillNamedLikeSuffix));
        Assert.NotEqual(
            AgentJobService.ComputeRequestFingerprint(skillAndModel),
            AgentJobService.ComputeRequestFingerprint(skillsOnly));
        Assert.NotEqual(specifiedFingerprint, AgentJobService.ComputeRequestFingerprint(baseRequest));
    }

    [Fact]
    public void EffortAndFastUseVersionedFingerprintWhileUnspecifiedKeepsLegacyHash()
    {
        var request = Grok("hello");
        var legacy = HistoricalFingerprintWithoutModel(request);
        Assert.Equal(legacy, AgentJobService.ComputeRequestFingerprint(request));
        var effort = AgentJobService.ComputeRequestFingerprint(request with { ReasoningEffort = "medium" });
        var fastFalse = AgentJobService.ComputeRequestFingerprint(request with { Fast = false });
        var fastTrue = AgentJobService.ComputeRequestFingerprint(request with { Fast = true });
        Assert.NotEqual(legacy, effort);
        Assert.NotEqual(legacy, fastFalse);
        Assert.NotEqual(fastFalse, fastTrue);
        Assert.NotEqual(effort, AgentJobService.ComputeRequestFingerprint(request with { ReasoningEffort = "high" }));
    }

    [Fact]
    public void UnspecifiedRunModeKeepsExistingFingerprint()
    {
        var request = Grok("hello");
        var legacy = HistoricalFingerprintWithoutModel(request);
        Assert.Equal(legacy, AgentJobService.ComputeRequestFingerprint(request));
        Assert.Equal(legacy, AgentJobService.ComputeRequestFingerprint(request with { RunMode = null }));
        var effort = request with { ReasoningEffort = "medium" };
        Assert.Equal(
            AgentJobService.ComputeRequestFingerprint(effort),
            AgentJobService.ComputeRequestFingerprint(effort with { RunMode = null }));
        var plan = AgentJobService.ComputeRequestFingerprint(request with { RunMode = "plan" });
        Assert.NotEqual(legacy, plan);
        Assert.NotEqual(plan, AgentJobService.ComputeRequestFingerprint(effort with { RunMode = "plan" }));
    }

    [Fact]
    public async Task ExactRetryWithDifferentRunModeFailsWithoutSecondRun()
    {
        var service = CreateService(out var runner, grokText: "ok");
        runner.Gate = NewGate();
        var first = service.Start("req-run-mode", Grok("hello"));
        var ex = Assert.Throws<ArgumentException>(() => service.Start("req-run-mode", Grok("hello") with { RunMode = "plan" }));
        Assert.Contains("already bound", ex.Message, StringComparison.Ordinal);
        Assert.Equal(1, runner.CallCount);
        runner.Gate.SetResult(true);
        Assert.Equal(AgentJobStatus.Completed, (await WaitAsync(service, first.JobId)).Status);
    }

    [Fact]
    public void PlanRunModeIsRejectedBeforeLaunchForOtherAgentsAndInvalidValues()
    {
        var service = CreateService(out var runner, grokText: "ok");
        foreach (var agent in new[] { AgentFacade.GitHubCopilotAgent, AgentFacade.CursorAgent, AgentFacade.CodexAgent })
        {
            var ex = Assert.Throws<ArgumentException>(() => service.Start(
                "req-plan-" + agent,
                new AgentRunRequest(agent, "hello", Path.GetTempPath(), null, null, RunMode: "plan")));
            Assert.Contains("run_mode", ex.Message, StringComparison.Ordinal);
        }

        Assert.Equal(0, runner.CallCount);
        Assert.Throws<ArgumentException>(() => AgentFacade.Validate(Grok("hello") with { RunMode = "execute" }));
        Assert.Throws<ArgumentException>(() => AgentFacade.Validate(Grok("hello") with { RunMode = "" }));
        Assert.Throws<ArgumentException>(() => AgentFacade.Validate(Grok("hello") with { RunMode = " " }));
    }

    [Fact]
    public async Task ExactRetryWithDifferentEffortOrFastFailsWithoutSecondRun()
    {
        var facade = AgentFacadeTests.CreateFacade(out var runner, out _);
        runner.Result = new ProcessRunResult(0,
            "{\"type\":\"result\",\"subtype\":\"success\",\"result\":\"ok\",\"session_id\":\"cursor-session\"}", "");
        var service = new AgentJobService(facade, Directory.CreateTempSubdirectory("caf-option-retry-").FullName);
        runner.Gate = NewGate();
        var request = new AgentRunRequest(AgentFacade.CursorAgent, "hello", Path.GetTempPath(), null, null,
            Model: "composer-2.5", ReasoningEffort: "medium", Fast: false);
        var initial = service.Start("req-options-conflict", request);
        Assert.Throws<ArgumentException>(() => service.Start(
            "req-options-conflict", request with { ReasoningEffort = "high" }));
        Assert.Throws<ArgumentException>(() => service.Start(
            "req-options-conflict", request with { Fast = true }));
        Assert.Equal(2, runner.CallCount);
        runner.Gate.SetResult(true);
        Assert.Equal(AgentJobStatus.Completed, (await WaitAsync(service, initial.JobId)).Status);
    }

    [Fact]
    public async Task PersistedOptionRequestSupportsExactRetryAndRejectsChangedOptions()
    {
        var store = Directory.CreateTempSubdirectory("caf-option-persist-").FullName;
        var firstFacade = AgentFacadeTests.CreateFacade(out var firstRunner, out _);
        firstRunner.Result = new ProcessRunResult(0,
            "{\"type\":\"result\",\"subtype\":\"success\",\"result\":\"ok\",\"session_id\":\"cursor-option-session\"}", "");
        var request = new AgentRunRequest(AgentFacade.CursorAgent, "hello", Path.GetTempPath(), null, null,
            Model: "grok-4.7", ReasoningEffort: "medium", Fast: false);
        var firstService = new AgentJobService(firstFacade, store);
        var started = firstService.Start("req-option-persist", request);
        Assert.Equal(AgentJobStatus.Completed, (await WaitAsync(firstService, started.JobId)).Status);

        var secondFacade = AgentFacadeTests.CreateFacade(out var secondRunner, out _);
        var secondService = new AgentJobService(secondFacade, store);
        var retry = secondService.Start("req-option-persist", request);
        Assert.Equal(started.JobId, retry.JobId);
        Assert.Equal(AgentJobStatus.Completed, retry.Status);
        Assert.Equal(0, secondRunner.CallCount);
        Assert.Throws<ArgumentException>(() => secondService.Start(
            "req-option-persist", request with { ReasoningEffort = "high" }));
        Assert.Throws<ArgumentException>(() => secondService.Start(
            "req-option-persist", request with { Fast = true }));
        Assert.Equal(0, secondRunner.CallCount);
    }

    [Fact]
    public async Task ExactRetryWithSameModelDoesNotStartSecondWorker()
    {
        var service = CreateService(out var runner, grokText: "ok");
        runner.Gate = NewGate();
        var request = Grok("hello") with { Model = "grok-4" };
        var first = service.Start("req-model-retry", request);
        var second = service.Start("req-model-retry", request);
        Assert.Equal(first.JobId, second.JobId);
        Assert.Equal(1, runner.CallCount);
        runner.Gate.SetResult(true);
        await Task.CompletedTask;
    }

    [Fact]
    public async Task StoredRequestWithoutModelAcceptsUnspecifiedModelOnRetry()
    {
        var store = Directory.CreateTempSubdirectory("caf-jobs-model-").FullName;
        var first = CreateService(out _, grokText: "once", store);
        var started = first.Start("req-model-compat", Grok("hello"));
        var completed = await WaitAsync(first, started.JobId);
        Assert.Equal(AgentJobStatus.Completed, completed.Status);

        var second = CreateService(out var runner2, grokText: "other", store);
        foreach (var model in new string?[] { null, "", "   " })
        {
            var recovered = second.Start("req-model-compat", Grok("hello") with { Model = model });
            Assert.Equal(started.JobId, recovered.JobId);
            Assert.Equal(AgentJobStatus.Completed, recovered.Status);
            Assert.Equal("once", recovered.Result!.OutputText);
        }

        var conflict = Assert.Throws<ArgumentException>(() =>
            second.Start("req-model-compat", Grok("hello") with { Model = "grok-4" }));
        Assert.Contains("already bound", conflict.Message, StringComparison.Ordinal);
        Assert.Equal(0, runner2.CallCount);
    }

    [Fact]
    public void ModelLineBreakIsRejectedBeforeLaunch()
    {
        var service = CreateService(out var runner, grokText: "ok");
        var ex = Assert.Throws<ArgumentException>(() =>
            service.Start("req-model-nl", Grok("hello") with { Model = "a\nb" }));
        Assert.Contains("control characters", ex.Message, StringComparison.Ordinal);
        var whitespaceNewline = Assert.Throws<ArgumentException>(() =>
            service.Start("req-model-whitespace-nl", Grok("hello") with { Model = " \n " }));
        Assert.Contains("control characters", whitespaceNewline.Message, StringComparison.Ordinal);
        var newOptionsWhitespaceNewline = Assert.Throws<ArgumentException>(() =>
            AgentFacade.Validate(new AgentRunRequest(AgentFacade.CodexAgent, "hello", @"C:\repo", null, null, Fast: false, Model: "\n")));
        Assert.Contains("control characters", newOptionsWhitespaceNewline.Message, StringComparison.Ordinal);
        Assert.Equal(0, runner.CallCount);
    }

    [Fact]
    public async Task WhitespaceOnlyControlModelRetainsOmittedModelBehavior()
    {
        var service = CreateService(out var runner, grokText: "ok");
        var started = service.Start("req-model-whitespace", Grok("hello") with { Model = " \t " });
        Assert.Equal(AgentJobStatus.Completed, (await WaitAsync(service, started.JobId)).Status);
        Assert.DoesNotContain("--model", runner.LastRequest!.Arguments);
    }

    [Fact]
    public async Task ConcurrentSameRequestIdStartsOnce()
    {
        var service = CreateService(out var runner, grokText: "ok");
        runner.Gate = NewGate();
        var request = Grok("hello");
        var first = Task.Run(() => service.Start("req-race", request));
        var second = Task.Run(() => service.Start("req-race", request));
        await Task.WhenAll(first, second);
        Assert.Equal(first.Result.JobId, second.Result.JobId);
        Assert.Equal(1, runner.CallCount);
        runner.Gate.SetResult(true);
        await WaitAsync(service, first.Result.JobId);
    }

    [Fact]
    public async Task GetIsIdempotentAfterCompletion()
    {
        var service = CreateService(out var runner, grokText: "done");
        var started = service.Start("req-get", Grok("hello"));
        var first = await WaitAsync(service, started.JobId);
        var second = service.Get(started.JobId);
        Assert.Equal(AgentJobStatus.Completed, first.Status);
        Assert.Equal(first.Result!.OutputText, second.Result!.OutputText);
        Assert.Equal(1, runner.CallCount);
    }

    [Fact]
    public void UnknownJobThrows()
    {
        var service = CreateService(out _, grokText: "ok");
        var ex = Assert.Throws<KeyNotFoundException>(() => service.Get("missing"));
        Assert.Contains("Unknown job", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void EmptyRequestIdThrowsWithoutStarting()
    {
        var service = CreateService(out var runner, grokText: "ok");
        Assert.Throws<ArgumentException>(() => service.Start("  ", Grok("hello")));
        Assert.Equal(0, runner.CallCount);
    }

    [Fact]
    public async Task CancelStopsRunningJob()
    {
        var service = CreateService(out var runner, grokText: "ok");
        runner.Gate = NewGate();
        var started = service.Start("req-cancel", Grok("hello"));
        var cancelled = service.Cancel(started.JobId);
        Assert.Equal(AgentJobStatus.Cancelled, cancelled.Status);
        await WaitCanceledAsync(runner);
        var snapshot = service.Get(started.JobId);
        Assert.Equal(AgentJobStatus.Cancelled, snapshot.Status);
        Assert.True(runner.LastCancellationToken.IsCancellationRequested);
    }

    [Fact]
    public async Task StartDoesNotUseCallerCancellationToken()
    {
        var service = CreateService(out var runner, grokText: "ok");
        runner.Gate = NewGate();
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var started = service.Start("req-ct", Grok("hello"));
        Assert.Equal(AgentJobStatus.Running, started.Status);
        Assert.False(runner.LastCancellationToken.IsCancellationRequested);
        runner.Gate.SetResult(true);
        var completed = await WaitAsync(service, started.JobId);
        Assert.Equal(AgentJobStatus.Completed, completed.Status);
    }

    [Fact]
    public async Task RestartReturnsCompletedResultForSameRequestId()
    {
        var store = Directory.CreateTempSubdirectory("caf-jobs-").FullName;
        var first = CreateService(out var runner, grokText: "once", store);
        var started = first.Start("req-persist", Grok("hello"));
        var completed = await WaitAsync(first, started.JobId);
        Assert.Equal(AgentJobStatus.Completed, completed.Status);

        var second = CreateService(out var runner2, grokText: "other", store);
        var recovered = second.Start("req-persist", Grok("hello"));
        Assert.Equal(started.JobId, recovered.JobId);
        Assert.Equal(AgentJobStatus.Completed, recovered.Status);
        Assert.Equal("once", recovered.Result!.OutputText);
        Assert.Equal(0, runner2.CallCount);
        Assert.Equal("once", second.Get(started.JobId).Result!.OutputText);
    }

    [Fact]
    public async Task RestartIgnoresLegacyPollAfterMsInSavedJobRecord()
    {
        var store = Directory.CreateTempSubdirectory("caf-jobs-legacy-").FullName;
        var first = CreateService(out var runner, grokText: "legacy", store);
        var started = first.Start("req-legacy-poll", Grok("hello"));
        await WaitAsync(first, started.JobId);

        var path = Directory.EnumerateFiles(store, "req-*.json").Single();
        var json = File.ReadAllText(path);
        using var document = JsonDocument.Parse(json);
        var objectBuilder = new Dictionary<string, object?>();
        foreach (var property in document.RootElement.EnumerateObject())
        {
            objectBuilder[property.Name] = property.Value.Clone();
        }

        objectBuilder["pollAfterMs"] = 2000;
        File.WriteAllText(path, JsonSerializer.Serialize(objectBuilder, AgentJson.Options));

        var second = AgentFacadeTests.CreateFacade(out var runner2, out _);
        var recovered = new AgentJobService(second, store).Start("req-legacy-poll", Grok("hello"));
        Assert.Equal(AgentJobStatus.Completed, recovered.Status);
        Assert.Equal("legacy", recovered.Result!.OutputText);
        Assert.Equal(0, runner2.CallCount);
    }

    [Fact]
    public void RestartDoesNotRerunInterruptedJob()
    {
        var store = Directory.CreateTempSubdirectory("caf-jobs-").FullName;
        var first = CreateService(out var runner, grokText: "live", store);
        runner.Gate = NewGate();
        var started = first.Start("req-crash", Grok("hello"));
        Assert.Equal(AgentJobStatus.Running, started.Status);
        Assert.Equal(1, runner.CallCount);

        var second = CreateService(out var runner2, grokText: "rerun", store);
        var recovered = second.Start("req-crash", Grok("hello"));
        Assert.Equal(started.JobId, recovered.JobId);
        Assert.Equal(AgentJobStatus.Failed, recovered.Status);
        Assert.Equal(AgentJobService.InterruptedError, recovered.Error);
        Assert.Equal(0, runner2.CallCount);
        runner.Gate.TrySetResult(true);
    }

    [Fact]
    public async Task PersistFailureUnregistersJobSoRetryCanStart()
    {
        var parent = Directory.CreateTempSubdirectory("caf-jobs-parent-").FullName;
        var store = Path.Combine(parent, "jobs");
        var service = CreateService(out var runner, grokText: "ok", store);
        Directory.Delete(store, recursive: true);
        File.WriteAllText(store, "not-a-directory");

        var ex = Assert.ThrowsAny<Exception>(() => service.Start("req-persist-fail", Grok("hello")));
        Assert.False(ex is ArgumentException);
        Assert.Equal(0, runner.CallCount);

        File.Delete(store);
        Directory.CreateDirectory(store);
        var started = service.Start("req-persist-fail", Grok("hello"));
        var completed = started.Status == AgentJobStatus.Running
            ? await WaitAsync(service, started.JobId)
            : started;
        Assert.Equal(AgentJobStatus.Completed, completed.Status);
        Assert.Equal(1, runner.CallCount);
    }

    [Fact]
    public async Task TerminalPersistFailureKeepsTheJobRegistered()
    {
        var store = Directory.CreateTempSubdirectory("caf-jobs-").FullName;
        var service = CreateService(out var runner, grokText: "done", store);
        runner.Gate = NewGate();
        var started = service.Start("req-terminal-persist", Grok("hello"));
        var path = Directory.EnumerateFiles(store, "req-*.json").Single();
        File.Delete(path);
        Directory.CreateDirectory(path);
        runner.Gate.SetResult(true);

        var finished = await service.WaitAsync(started.JobId, 30, CancellationToken.None);
        Assert.Equal(AgentJobStatus.Failed, finished.Status);
        Assert.NotEqual(AgentJobService.InterruptedError, finished.Error);
        Assert.Equal(started.JobId, service.Get(started.JobId).JobId);

        var retry = service.Start("req-terminal-persist", Grok("hello"));
        Assert.Equal(started.JobId, retry.JobId);
        Assert.Equal(AgentJobStatus.Failed, retry.Status);
        Assert.Equal(1, runner.CallCount);
    }

    [Fact]
    public async Task CancelWithoutDiskRecordKeepsRequestFingerprint()
    {
        var store = Directory.CreateTempSubdirectory("caf-jobs-").FullName;
        var first = CreateService(out var runner, grokText: "ok", store);
        runner.Gate = NewGate();
        var started = first.Start("req-cancel-fp", Grok("hello"));
        foreach (var file in Directory.EnumerateFiles(store, "req-*.json"))
        {
            File.Delete(file);
        }

        var cancelled = first.Cancel(started.JobId);
        Assert.Equal(AgentJobStatus.Cancelled, cancelled.Status);

        var second = CreateService(out var runner2, grokText: "other", store);
        var recovered = second.Start("req-cancel-fp", Grok("hello"));
        Assert.Equal(started.JobId, recovered.JobId);
        Assert.Equal(AgentJobStatus.Cancelled, recovered.Status);
        Assert.Equal(0, runner2.CallCount);
        runner.Gate.TrySetCanceled();
        await Task.CompletedTask;
    }

    [Fact]
    public async Task TerminalJobIsReloadedFromDiskAfterEviction()
    {
        var store = Directory.CreateTempSubdirectory("caf-jobs-").FullName;
        var service = CreateService(out var runner, grokText: "done", store);
        var started = service.Start("req-evict", Grok("hello"));
        var completed = await WaitAsync(service, started.JobId);
        Assert.Equal(AgentJobStatus.Completed, completed.Status);

        var again = service.Start("req-evict", Grok("hello"));
        Assert.Equal(started.JobId, again.JobId);
        Assert.Equal("done", again.Result!.OutputText);
        Assert.Equal(1, runner.CallCount);
        Assert.Equal("done", service.Get(started.JobId).Result!.OutputText);
        Assert.False(string.IsNullOrEmpty(again.Result.RawOutput));
    }

    [Fact]
    public async Task WaitAsyncReleasesWhenRunningJobCompletes()
    {
        var service = CreateService(out var runner, grokText: "wait-ok");
        runner.Gate = NewGate();
        var started = service.Start("req-wait-complete", Grok("hello"));
        var wait = service.WaitAsync(started.JobId, 30, CancellationToken.None);
        Assert.False(wait.IsCompleted);
        runner.Gate.SetResult(true);
        var completed = await wait;
        Assert.Equal(AgentJobStatus.Completed, completed.Status);
        Assert.Equal("wait-ok", completed.Result!.OutputText);
        Assert.Equal(1, runner.CallCount);
    }

    [Fact]
    public async Task WaitAsyncReturnsImmediatelyWhenAlreadyTerminal()
    {
        var service = CreateService(out var runner, grokText: "already");
        var started = service.Start("req-wait-terminal", Grok("hello"));
        var completed = await WaitAsync(service, started.JobId);
        Assert.Equal(AgentJobStatus.Completed, completed.Status);

        var immediate = await service.WaitAsync(started.JobId, 30, CancellationToken.None);
        Assert.Equal(AgentJobStatus.Completed, immediate.Status);
        Assert.Equal("already", immediate.Result!.OutputText);
        Assert.Equal(1, runner.CallCount);
    }

    [Fact]
    public async Task WaitAsyncTimeoutReturnsRunningWithoutCancellingWorker()
    {
        var service = CreateService(out var runner, grokText: "later");
        runner.Gate = NewGate();
        var started = service.Start("req-wait-timeout", Grok("hello"));
        var timedOut = await service.WaitAsync(started.JobId, 1, CancellationToken.None);
        Assert.Equal(AgentJobStatus.Running, timedOut.Status);
        Assert.False(runner.LastCancellationToken.IsCancellationRequested);
        Assert.Equal(1, runner.CallCount);

        runner.Gate.SetResult(true);
        var completed = await WaitAsync(service, started.JobId);
        Assert.Equal(AgentJobStatus.Completed, completed.Status);
        Assert.Equal("later", completed.Result!.OutputText);
    }

    [Fact]
    public async Task WaitAsyncCallerCancelDoesNotCancelWorker()
    {
        var service = CreateService(out var runner, grokText: "kept");
        runner.Gate = NewGate();
        var started = service.Start("req-wait-ct", Grok("hello"));
        using var cts = new CancellationTokenSource();
        var wait = service.WaitAsync(started.JobId, 30, cts.Token);
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => wait);
        Assert.False(runner.LastCancellationToken.IsCancellationRequested);
        Assert.Equal(AgentJobStatus.Running, service.Get(started.JobId).Status);

        runner.Gate.SetResult(true);
        var completed = await WaitAsync(service, started.JobId);
        Assert.Equal(AgentJobStatus.Completed, completed.Status);
        Assert.Equal("kept", completed.Result!.OutputText);
    }

    [Fact]
    public async Task CancelReleasesWaitersAsTerminal()
    {
        var service = CreateService(out var runner, grokText: "nope");
        runner.Gate = NewGate();
        var started = service.Start("req-wait-cancel", Grok("hello"));
        var wait = service.WaitAsync(started.JobId, 30, CancellationToken.None);
        var cancelled = service.Cancel(started.JobId);
        Assert.Equal(AgentJobStatus.Cancelled, cancelled.Status);
        var waited = await wait;
        Assert.Equal(AgentJobStatus.Cancelled, waited.Status);
        await WaitCanceledAsync(runner);
        Assert.True(runner.LastCancellationToken.IsCancellationRequested);
    }

    [Fact]
    public async Task MultipleWaitersShareOneWorker()
    {
        var service = CreateService(out var runner, grokText: "shared");
        runner.Gate = NewGate();
        var started = service.Start("req-wait-multi", Grok("hello"));
        var first = service.WaitAsync(started.JobId, 30, CancellationToken.None);
        var second = service.WaitAsync(started.JobId, 30, CancellationToken.None);
        Assert.Equal(1, runner.CallCount);
        runner.Gate.SetResult(true);
        var results = await Task.WhenAll(first, second);
        Assert.All(results, snapshot => Assert.Equal(AgentJobStatus.Completed, snapshot.Status));
        Assert.All(results, snapshot => Assert.Equal("shared", snapshot.Result!.OutputText));
        Assert.Equal(1, runner.CallCount);
    }

    [Fact]
    public async Task WaitAsyncRejectsOutOfRangeTimeout()
    {
        var service = CreateService(out var runner, grokText: "ok");
        await Assert.ThrowsAsync<ArgumentException>(() => service.WaitAsync("job", 0, CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(() => service.WaitAsync("job", 86401, CancellationToken.None));
        Assert.Equal(0, runner.CallCount);
    }

    [Fact]
    public async Task WaitAsyncDefaultsTo300SecondsWhenOmitted()
    {
        var service = CreateService(out var runner, grokText: "default-timeout");
        var started = service.Start("req-default-timeout", Grok("hello"));
        var completed = await service.WaitAsync(started.JobId);
        Assert.Equal(AgentJobStatus.Completed, completed.Status);
        Assert.Equal("default-timeout", completed.Result!.OutputText);
        Assert.Equal(1, runner.CallCount);
        Assert.Equal(300, AgentJobService.DefaultWaitTimeoutSeconds);
    }

    [Fact]
    public async Task FailureProjectionClassifiesAndPersistsAllKinds()
    {
        var cases = new (string Kind, Func<RecordingProcessRunner, AgentRunRequest> Configure)[]
        {
            ("process_start_failed", runner =>
            {
                runner.ExceptionToThrow = new ProcessStartException(
                    "start xai-process-secret-value",
                    new InvalidOperationException("missing executable"));
                return Grok("start");
            }),
            ("non_zero_exit", runner =>
            {
                runner.Result = new ProcessRunResult(7, "stdout-secret", "stderr\r\nxai-01234567890123456789 " + new string('x', 700));
                return Grok("exit");
            }),
            ("output_parse_failed", runner =>
            {
                runner.Result = new ProcessRunResult(0, "not-json", "");
                return Grok("parse");
            }),
            ("option_not_applied", runner =>
            {
                const string warning = "Configured service tier `priority` is not advertised as supported for model `gpt-6-luna` and will be omitted from requests.";
                runner.Result = new ProcessRunResult(0,
                    "{\"type\":\"thread.started\",\"thread_id\":\"thread-fast\"}\n"
                    + "{\"type\":\"item.completed\",\"item\":{\"type\":\"error\",\"message\":" + JsonSerializer.Serialize(warning) + "}}\n"
                    + "{\"type\":\"turn.completed\"}", "");
                return new AgentRunRequest(AgentFacade.CodexAgent, "fast", Path.GetTempPath(), null, null,
                    Model: "gpt-6-luna", Fast: true);
            }),
            ("internal_error", runner =>
            {
                runner.ExceptionToThrow = new InvalidOperationException("worker state is uncertain");
                return Grok("internal");
            }),
        };

        foreach (var (kind, configure) in cases)
        {
            var store = Directory.CreateTempSubdirectory("caf-failure-").FullName;
            var facade = AgentFacadeTests.CreateFacade(out var runner, out _);
            runner.Result = GrokStdout("ok", "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");
            var service = new AgentJobService(facade, store);
            var request = configure(runner);
            var started = service.Start("req-failure-" + kind, request);
            var failed = await WaitAsync(service, started.JobId);

            Assert.Equal(AgentJobStatus.Failed, failed.Status);
            Assert.Equal("agent job failed. See the server log for details.", failed.Error);
            Assert.NotNull(failed.Failure);
            Assert.Equal(kind, failed.Failure!.Kind);
            Assert.NotEmpty(failed.Failure.Summary);
            Assert.True(failed.Failure.Summary.Length <= 512);
            Assert.DoesNotContain('\r', failed.Failure.Summary);
            Assert.DoesNotContain('\n', failed.Failure.Summary);
            Assert.DoesNotContain("xai-01234567890123456789", failed.Failure.Summary, StringComparison.Ordinal);
            Assert.NotNull(failed.Failure.RunId);
            Assert.NotNull(failed.Failure.EventsLogPath);
            Assert.NotNull(failed.Failure.TextLogPath);
            Assert.True(File.Exists(failed.Failure.EventsLogPath!));
            Assert.True(File.Exists(failed.Failure.TextLogPath!));
            if (kind == "non_zero_exit")
            {
                Assert.Equal(7, failed.Failure.ExitCode);
                Assert.Equal(512, failed.Failure.Summary.Length);
            }
            else
            {
                Assert.Null(failed.Failure.ExitCode);
            }

            if (kind == "option_not_applied")
            {
                Assert.Contains("priority` is not advertised as supported", failed.Failure.Summary, StringComparison.Ordinal);
            }

            var record = Directory.EnumerateFiles(store, "req-*.json").Single();
            var persisted = File.ReadAllText(record);
            Assert.Contains("\"failure\"", persisted, StringComparison.Ordinal);
            Assert.DoesNotContain("rawOutput", JsonSerializer.Serialize(AgentJobPublicProjection.From(failed), AgentJson.Options), StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task RestartPreservesFailureProjectionWithoutRerunning()
    {
        var store = Directory.CreateTempSubdirectory("caf-failure-restart-").FullName;
        var first = AgentFacadeTests.CreateFacade(out var runner, out _);
        runner.Result = new ProcessRunResult(4, "out", "bad");
        var service = new AgentJobService(first, store);
        var started = service.Start("req-failure-restart", Grok("hello"));
        var failed = await WaitAsync(service, started.JobId);
        Assert.Equal("non_zero_exit", failed.Failure!.Kind);

        var second = AgentFacadeTests.CreateFacade(out var runner2, out _);
        var recovered = new AgentJobService(second, store).Start("req-failure-restart", Grok("hello"));
        Assert.Equal(started.JobId, recovered.JobId);
        Assert.Equal(failed.Failure, recovered.Failure);
        Assert.Equal(0, runner2.CallCount);
    }

    [Fact]
    public async Task UnsupportedFastFailurePersistsAndExactRetryReturnsFailureWithoutRerunning()
    {
        const string warning = "Configured service tier `priority` is not advertised as supported for model `gpt-6-luna` and will be omitted from requests.";
        var store = Directory.CreateTempSubdirectory("caf-fast-option-failure-").FullName;
        var first = AgentFacadeTests.CreateFacade(out var runner, out _);
        runner.Result = new ProcessRunResult(0,
            "{\"type\":\"thread.started\",\"thread_id\":\"thread-fast\"}\n"
            + "{\"type\":\"item.completed\",\"item\":{\"type\":\"error\",\"message\":" + JsonSerializer.Serialize(warning) + "}}\n"
            + "{\"type\":\"turn.completed\"}", "");
        var request = new AgentRunRequest(AgentFacade.CodexAgent, "hello", Path.GetTempPath(), null, null,
            Model: "gpt-6-luna", Fast: true);
        var firstService = new AgentJobService(first, store);
        var started = firstService.Start("req-fast-option-failure", request);
        var failed = await WaitAsync(firstService, started.JobId);

        Assert.Equal(AgentJobStatus.Failed, failed.Status);
        Assert.Equal("option_not_applied", failed.Failure!.Kind);
        Assert.Contains(warning, failed.Failure.Summary, StringComparison.Ordinal);

        var secondFacade = AgentFacadeTests.CreateFacade(out var secondRunner, out _);
        var retried = new AgentJobService(secondFacade, store).Start("req-fast-option-failure", request);

        Assert.Equal(AgentJobStatus.Failed, retried.Status);
        Assert.Equal(failed.JobId, retried.JobId);
        Assert.Equal(failed.Failure, retried.Failure);
        Assert.Equal(0, secondRunner.CallCount);
    }

    [Fact]
    public void RestartClassifiesRunningRecordAsFacadeInterrupted()
    {
        var store = Directory.CreateTempSubdirectory("caf-failure-interrupted-").FullName;
        var first = AgentFacadeTests.CreateFacade(out var runner, out _);
        runner.Gate = NewGate();
        var service = new AgentJobService(first, store);
        var started = service.Start("req-failure-interrupted", Grok("hello"));
        Assert.Equal(AgentJobStatus.Running, started.Status);

        var second = AgentFacadeTests.CreateFacade(out var runner2, out _);
        var recovered = new AgentJobService(second, store).Start("req-failure-interrupted", Grok("hello"));
        Assert.Equal(AgentJobStatus.Failed, recovered.Status);
        Assert.Equal("facade_interrupted", recovered.Failure!.Kind);
        Assert.Equal(AgentJobService.InterruptedError, recovered.Failure.Summary);
        Assert.Null(recovered.Failure.ExitCode);
        Assert.Null(recovered.Failure.RunId);
        Assert.Equal(0, runner2.CallCount);
        runner.Gate.TrySetResult(true);
    }

    [Fact]
    public async Task CompletionPersistRetriesWhileTheRecordIsOpenForRead()
    {
        var service = CreateService(out var runner, "replaced");
        runner.Gate = NewGate();
        var started = service.Start("req-open-record", Grok("hello"));
        Assert.Equal(AgentJobStatus.Running, started.Status);
        var path = Directory.EnumerateFiles(service.StoreDirectory, "req-*.json").Single();
        var held = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        var release = Task.Run(async () =>
        {
            await Task.Delay(50);
            await held.DisposeAsync();
        });
        runner.Gate.TrySetResult(true);
        var completed = await WaitAsync(service, started.JobId);
        await release;
        Assert.Equal(AgentJobStatus.Completed, completed.Status);
        Assert.Equal("replaced", completed.Result!.OutputText);
    }

    private static AgentJobService CreateService(out RecordingProcessRunner runner, string grokText, string? storeDirectory = null)
    {
        var facade = AgentFacadeTests.CreateFacade(out runner, out _);
        runner.Result = GrokStdout(grokText, "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");
        return new AgentJobService(
            facade,
            storeDirectory ?? Directory.CreateTempSubdirectory("caf-jobs-").FullName);
    }

    private static AgentRunRequest Grok(string prompt)
    {
        return new AgentRunRequest(AgentFacade.GrokBuildAgent, prompt, Path.GetTempPath(), null, null);
    }

    private static string HistoricalFingerprintWithoutModel(AgentRunRequest request)
    {
        var builder = new StringBuilder();
        builder.Append(request.Agent).Append('\n');
        builder.Append(request.Prompt).Append('\n');
        builder.Append(request.WorkingDirectory).Append('\n');
        builder.Append(request.SessionId ?? string.Empty).Append('\n');
        builder.Append(request.AutoApprove ? "1" : "0").Append('\n');
        if (request.Skills is not null)
        {
            foreach (var skill in request.Skills)
            {
                builder.Append(skill).Append('\n');
            }
        }

        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(builder.ToString()))).ToLowerInvariant();
    }

    private static ProcessRunResult GrokStdout(string text, string sessionId)
    {
        var stdout = "{\"type\":\"text\",\"data\":" + JsonSerializer.Serialize(text)
            + "}\n{\"type\":\"end\",\"sessionId\":" + JsonSerializer.Serialize(sessionId) + "}";
        return new ProcessRunResult(0, stdout, "");
    }

    private static TaskCompletionSource<bool> NewGate()
    {
        return new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private static async Task<AgentJobSnapshot> WaitAsync(AgentJobService service, string jobId)
    {
        for (var i = 0; i < 100; i++)
        {
            var snapshot = service.Get(jobId);
            if (snapshot.Status != AgentJobStatus.Running)
            {
                return snapshot;
            }

            await Task.Delay(20);
        }

        throw new TimeoutException("job did not finish: " + jobId);
    }

    private static async Task WaitCanceledAsync(RecordingProcessRunner runner)
    {
        for (var i = 0; i < 100; i++)
        {
            if (runner.LastCancellationToken.CanBeCanceled
                && runner.LastCancellationToken.IsCancellationRequested
                && runner.Gate!.Task.IsCompleted)
            {
                return;
            }

            await Task.Delay(20);
        }

        throw new TimeoutException("runner was not cancelled.");
    }
}

public class GitHubCopilotDriverTests
{
    [Fact]
    public void BuildArgumentsIncludeNonInteractiveFlags()
    {
        var args = GitHubCopilotDriver.BuildArguments(
            new AgentRunRequest(AgentFacade.GitHubCopilotAgent, "fix the bug", @"C:\repo", null, null));
        Assert.Equal(
            ["--output-format", "json", "--allow-all"],
            args);
        Assert.DoesNotContain("--prompt", args);
    }

    [Fact]
    public void BuildArgumentsOmitsAllowAllWhenAutoApproveFalse()
    {
        var args = GitHubCopilotDriver.BuildArguments(
            new AgentRunRequest(AgentFacade.GitHubCopilotAgent, "ask", @"C:\repo", null, null, AutoApprove: false));
        Assert.Equal(["--output-format", "json"], args);
        Assert.DoesNotContain("--prompt", args);
        Assert.DoesNotContain("--allow-all", args);
    }

    [Fact]
    public void BuildArgumentsResumeAndSkills()
    {
        var args = GitHubCopilotDriver.BuildArguments(
            new AgentRunRequest(
                AgentFacade.GitHubCopilotAgent,
                "continue",
                @"C:\repo",
                "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa",
                ["$dotnet-file-based-apps", "review"]));
        Assert.Equal(
            ["--output-format", "json", "--allow-all", "--resume", "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa"],
            args);
        Assert.Contains("--resume", args);
        Assert.Contains("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa", args);
        Assert.DoesNotContain("--prompt", args);
    }

    [Fact]
    public void BuildArgumentsPassesModelOnResumeWithoutPuttingItInThePrompt()
    {
        const string prompt = "Mention model gpt-5 in the notes.";
        var args = GitHubCopilotDriver.BuildArguments(
            new AgentRunRequest(
                AgentFacade.GitHubCopilotAgent,
                prompt,
                @"C:\repo",
                "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa",
                null,
                Model: "gpt-5.4"));
        Assert.Equal(
            [
                "--output-format",
                "json",
                "--allow-all",
                "--model",
                "gpt-5.4",
                "--resume",
                "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa",
            ],
            args);
        Assert.DoesNotContain(prompt, args);
        Assert.DoesNotContain("gpt-5", args.Where(arg => arg != "gpt-5.4"));
    }

    [Fact]
    public void BuildArgumentsPassesSupportedEffortOnResume()
    {
        var args = GitHubCopilotDriver.BuildArguments(new AgentRunRequest(
            AgentFacade.GitHubCopilotAgent, "continue", @"C:\repo", "session", null,
            Model: "gpt-5.4", ReasoningEffort: "xhigh"));
        Assert.Equal("--reasoning-effort", args[args.IndexOf("--reasoning-effort")]);
        Assert.Equal("xhigh", args[args.IndexOf("--reasoning-effort") + 1]);
        Assert.Contains("--resume", args);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void BuildArgumentsOmitsModelWhenUnspecified(string? model)
    {
        var args = GitHubCopilotDriver.BuildArguments(
            new AgentRunRequest(AgentFacade.GitHubCopilotAgent, "ask", @"C:\repo", null, null, Model: model));
        Assert.DoesNotContain("--model", args);
    }

    [Fact]
    public async Task RunSendsMultilineSkillPromptThroughStandardInput()
    {
        var runner = new RecordingProcessRunner
        {
            Result = new ProcessRunResult(
                0,
                """{"type":"assistant.message","data":{"content":"ok"}}""",
                ""),
        };
        var executable = TestCopilot.CreateExecutable();
        await using var log = TestRunLogs.CreateLog();
        await GitHubCopilotDriver.Create(runner, TestCopilot.SettingsFor(executable)).RunAsync(
            new AgentRunRequest(
                AgentFacade.GitHubCopilotAgent,
                "issue #25 を調査してください。",
                Path.GetTempPath(),
                null,
                ["github-copilot"]),
            log,
            onStdoutLine: null,
            CancellationToken.None);

        var prompt = runner.LastRequest!.StandardInputText;
        Assert.NotNull(prompt);
        Assert.Equal(
            GitHubCopilotDriver.ApplyCopilotSkills(
                "issue #25 を調査してください。",
                ["github-copilot"]),
                prompt!);
        Assert.Contains('\n', prompt!);
        Assert.Equal(executable, runner.LastRequest.FileName);
        Assert.DoesNotContain("--prompt", runner.LastRequest.Arguments);
        Assert.Equal(prompt, runner.LastRequest.StandardInputText);
    }

    [Fact]
    public async Task ParsesJsonlSessionAndText()
    {
        var runner = new RecordingProcessRunner
        {
            Result = new ProcessRunResult(
                0,
                """
                {"type":"session","sessionId":"bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb"}
                {"type":"assistant","data":{"text":"first"}}
                {"type":"assistant","text":"second"}
                """,
                ""),
        };
        var result = await RunAsync(runner);
        Assert.Equal(TestRunLogs.RequiredArgument(runner.LastRequest!.Arguments, "--session-id"), result.SessionId);
        Assert.Equal("first\nsecond", result.OutputText);
        Assert.Equal("assistant_transcript", result.OutputKind);
        Assert.Equal(0, result.ExitCode);
        Assert.Equal(Path.GetTempPath(), runner.LastRequest!.WorkingDirectory);
    }

    [Fact]
    public async Task ParsesAssistantMessageAndResultSessionId()
    {
        var runner = new RecordingProcessRunner
        {
            Result = new ProcessRunResult(
                0,
                """
                {"type":"assistant.message","data":{"content":"pong"}}
                {"type":"result","sessionId":"f3358158-943c-4355-a193-ccb669fe856d","exitCode":0}
                """,
                ""),
        };
        var result = await RunAsync(runner);
        Assert.Equal("pong", result.OutputText);
        Assert.Equal(TestRunLogs.RequiredArgument(runner.LastRequest!.Arguments, "--session-id"), result.SessionId);
    }

    [Fact]
    public async Task UsesLastCompletedAssistantTurnWhenLifecycleIsAvailable()
    {
        var runner = new RecordingProcessRunner
        {
            Result = new ProcessRunResult(
                0,
                """
                {"type":"assistant.turn_start"}
                {"type":"assistant.message","data":{"content":"old turn"}}
                {"type":"assistant.turn_end"}
                {"type":"tool_call","name":"read"}
                {"type":"assistant.turn_start"}
                {"type":"assistant.message","data":{"content":"final turn"}}
                {"type":"assistant.turn_end"}
                {"type":"result","sessionId":"eeeeeeee-eeee-eeee-eeee-eeeeeeeeeeee"}
                """,
                ""),
        };

        var result = await RunAsync(runner);
        Assert.Equal("final turn", result.OutputText);
        Assert.Equal("final_response", result.OutputKind);
        Assert.DoesNotContain("old turn", result.OutputText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task KeepsTranscriptWhenAssistantTurnIsNotCompleted()
    {
        var runner = new RecordingProcessRunner
        {
            Result = new ProcessRunResult(
                0,
                """
                {"type":"assistant.turn_start"}
                {"type":"assistant.message","data":{"content":"unfinished report"}}
                {"type":"result","sessionId":"eeeeeeee-eeee-eeee-eeee-eeeeeeeeeeee"}
                """,
                ""),
        };

        var result = await RunAsync(runner);
        Assert.Equal("unfinished report", result.OutputText);
        Assert.Equal("assistant_transcript", result.OutputKind);
    }

    [Fact]
    public async Task IgnoresUnrelatedCompletedStatusAsAssistantLifecycle()
    {
        var runner = new RecordingProcessRunner
        {
            Result = new ProcessRunResult(
                0,
                """
                {"type":"assistant.message","data":{"content":"first"}}
                {"type":"tool.execution_complete","status":"completed"}
                {"type":"assistant.message","data":{"content":"second"}}
                {"type":"result","sessionId":"eeeeeeee-eeee-eeee-eeee-eeeeeeeeeeee"}
                """,
                ""),
        };

        var result = await RunAsync(runner);
        Assert.Equal("first\nsecond", result.OutputText);
        Assert.Equal("assistant_transcript", result.OutputKind);
    }

    [Fact]
    public async Task IgnoresNonJsonLinesWhenJsonlExists()
    {
        var runner = new RecordingProcessRunner
        {
            Result = new ProcessRunResult(
                0,
                """
                ● Checking my documentation
                {"type":"assistant.message","data":{"content":"pong"}}
                {"type":"result","sessionId":"aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa"}
                """,
                ""),
        };
        var result = await RunAsync(runner);
        Assert.Equal("pong", result.OutputText);
        Assert.Equal(TestRunLogs.RequiredArgument(runner.LastRequest!.Arguments, "--session-id"), result.SessionId);
    }

    [Fact]
    public async Task ParsesResumeHint()
    {
        var runner = new RecordingProcessRunner
        {
            Result = new ProcessRunResult(
                0,
                """
                {"type":"assistant.message","data":{"content":"done"}}
                {"type":"exit","hint":"copilot --resume=cccccccc-cccc-cccc-cccc-cccccccccccc"}
                """,
                ""),
        };
        var result = await RunAsync(runner);
        Assert.Equal(TestRunLogs.RequiredArgument(runner.LastRequest!.Arguments, "--session-id"), result.SessionId);
        Assert.Equal("done", result.OutputText);
    }

    [Fact]
    public async Task ThrowsWhenAssistantTextIsMissing()
    {
        var runner = new RecordingProcessRunner
        {
            Result = new ProcessRunResult(
                0,
                """{"type":"result","sessionId":"aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa","exitCode":0}""",
                ""),
        };
        await Assert.ThrowsAsync<InvalidOperationException>(() => RunAsync(runner));
    }

    [Fact]
    public async Task DoesNotTreatArbitraryUuidAsSessionId()
    {
        var runner = new RecordingProcessRunner
        {
            Result = new ProcessRunResult(
                0,
                """{"type":"assistant","text":"see 99999999-9999-9999-9999-999999999999"}""",
                ""),
        };
        var result = await RunAsync(runner);
        var sessionId = TestRunLogs.RequiredArgument(runner.LastRequest!.Arguments, "--session-id");
        Assert.Equal(sessionId, result.SessionId);
        Assert.DoesNotContain("99999999-9999-9999-9999-999999999999", sessionId, StringComparison.Ordinal);
        Assert.Contains("99999999-9999-9999-9999-999999999999", result.OutputText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task NonZeroExitThrows()
    {
        var runner = new RecordingProcessRunner
        {
            Result = new ProcessRunResult(2, "out", "err"),
        };
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => RunAsync(runner));
        Assert.Contains("exited with code 2", ex.Message, StringComparison.Ordinal);
        Assert.Contains("err", ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(0)]
    public async Task CopilotStructuredQuotaErrorIsClassified(int exitCode)
    {
        var runner = new RecordingProcessRunner
        {
            Result = new ProcessRunResult(
                exitCode,
                """
                {"type":"session.start","data":{"sessionId":"11111111-1111-1111-1111-111111111111"}}
                {"type":"session.error","data":{"errorType":"quota_exceeded","message":"You have exceeded your premium request quota."}}
                {"type":"result","sessionId":"11111111-1111-1111-1111-111111111111","exitCode":1}
                """,
                ""),
        };

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => RunAsync(runner));
        var info = CliJson.CreateFailure(ex);
        Assert.Equal(AgentFailureKind.UsageLimit, info.Kind);
    }

    [Theory]
    [InlineData("query", "Execution failed: Model \"hydro\" is not available.", 0)]
    [InlineData("model_call", "Too Many Requests (429): rate limit", 429)]
    [InlineData("payment_required", "A billing account is required.", 402)]
    [InlineData("payment_required", "A credit card is required.", 402)]
    [InlineData("payment_required", "Set a spend limit in billing settings.", 402)]
    public async Task CopilotGenericFailuresAreNotUsageLimits(string errorType, string message, int statusCode)
    {
        var statusProp = statusCode > 0 ? ",\"statusCode\":" + statusCode : string.Empty;
        var runner = new RecordingProcessRunner
        {
            Result = new ProcessRunResult(
                1,
                "{\"type\":\"session.error\",\"data\":{\"errorType\":\"" + errorType + "\",\"message\":" + JsonSerializer.Serialize(message) + statusProp + "}}\n"
                + "{\"type\":\"result\",\"sessionId\":\"11111111-1111-1111-1111-111111111111\",\"exitCode\":1}\n",
                ""),
        };

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => RunAsync(runner));
        var info = CliJson.CreateFailure(ex);
        Assert.NotEqual(AgentFailureKind.UsageLimit, info.Kind);
    }

    [Theory]
    [InlineData("Copilot credits exhausted.")]
    [InlineData("You have reached your spend limit.")]
    public async Task CopilotPaymentRequiredWithExplicitExhaustionIsClassified(string message)
    {
        var runner = new RecordingProcessRunner
        {
            Result = new ProcessRunResult(
                1,
                "{\"type\":\"session.error\",\"data\":{\"errorType\":\"payment_required\",\"statusCode\":402,\"message\":" + JsonSerializer.Serialize(message) + "}}\n",
                ""),
        };

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => RunAsync(runner));
        Assert.Equal(AgentFailureKind.UsageLimit, CliJson.CreateFailure(ex).Kind);
    }

    [Fact]
    public async Task CopilotStderrQuotaErrorIsClassified()
    {
        var runner = new RecordingProcessRunner
        {
            Result = new ProcessRunResult(1, "", "Error: You have exceeded your premium request quota."),
        };

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => RunAsync(runner));
        var info = CliJson.CreateFailure(ex);
        Assert.Equal(AgentFailureKind.UsageLimit, info.Kind);
    }

    [Fact]
    public async Task CopilotZeroExitUsageLimitAfterAssistantTextFailsAsUsageLimit()
    {
        var runner = new RecordingProcessRunner
        {
            Result = new ProcessRunResult(
                0,
                """
                {"type":"assistant.message","data":{"content":"Working on it..."}}
                {"type":"session.error","data":{"errorType":"quota_exceeded","message":"Quota exceeded."}}
                {"type":"result","sessionId":"11111111-1111-1111-1111-111111111111","exitCode":0}
                """,
                ""),
        };

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => RunAsync(runner));
        var info = CliJson.CreateFailure(ex);
        Assert.Equal(AgentFailureKind.UsageLimit, info.Kind);
    }

    [Fact]
    public async Task InvalidJsonlThrows()
    {
        var runner = new RecordingProcessRunner
        {
            Result = new ProcessRunResult(0, "not-json", ""),
        };
        await Assert.ThrowsAsync<InvalidOperationException>(() => RunAsync(runner));
    }

    [Fact]
    public async Task EmptyStdoutThrows()
    {
        var runner = new RecordingProcessRunner
        {
            Result = new ProcessRunResult(0, "  ", ""),
        };
        await Assert.ThrowsAsync<InvalidOperationException>(() => RunAsync(runner));
    }

    [Fact]
    public async Task StreamsJsonlEventsToRunLog()
    {
        var runner = new RecordingProcessRunner
        {
            Result = new ProcessRunResult(
                0,
                """
                {"type":"assistant.message","data":{"content":"pong"}}
                {"type":"result","sessionId":"aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa"}
                """,
                ""),
        };
        await using var log = TestRunLogs.CreateLog();
        var result = await TestCopilot.CreateDriver(runner).RunAsync(
            new AgentRunRequest(AgentFacade.GitHubCopilotAgent, "go", Path.GetTempPath(), null, null),
            log,
            onStdoutLine: null,
            CancellationToken.None);
        var events = TestRunLogs.ReadShared(result.EventsLogPath);
        var text = TestRunLogs.ReadShared(result.TextLogPath);
        Assert.Contains("\"type\":\"assistant.message\"", events, StringComparison.Ordinal);
        Assert.Contains("assistant: pong", text, StringComparison.Ordinal);
        Assert.Contains(
            "result sessionId=" + TestRunLogs.RequiredArgument(runner.LastRequest!.Arguments, "--session-id"),
            text,
            StringComparison.Ordinal);
    }

    [Fact]
    public void NullSessionAllocatorIsNotAnAmbiguousConstructorCall()
    {
        var driver = new GitHubCopilotDriver(new RecordingProcessRunner(), null);
        Assert.NotNull(driver);
    }

    [Fact]
    public async Task ConfiguredExecutableIsLaunchedWithoutPathLookup()
    {
        var executable = TestCopilot.CreateExecutable();
        var runner = new RecordingProcessRunner
        {
            Result = new ProcessRunResult(0, """{"type":"assistant.message","data":{"content":"ok"}}""", ""),
        };
        await using var log = TestRunLogs.CreateLog();
        await GitHubCopilotDriver.Create(runner, TestCopilot.SettingsFor(executable)).RunAsync(
            new AgentRunRequest(AgentFacade.GitHubCopilotAgent, "go", Path.GetTempPath(), null, null),
            log,
            onStdoutLine: null,
            CancellationToken.None);
        Assert.Equal(executable, runner.LastRequest!.FileName);
        Assert.Equal(1, runner.CallCount);
    }

    [Fact]
    public async Task InvalidExecutableFailsBeforeLaunch()
    {
        var runner = new RecordingProcessRunner();
        await using var log = TestRunLogs.CreateLog();
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => GitHubCopilotDriver.Create(
            runner,
            TestCopilot.SettingsFor(Path.Combine(Path.GetTempPath(), "missing-copilot.exe"))).RunAsync(
            new AgentRunRequest(AgentFacade.GitHubCopilotAgent, "go", Path.GetTempPath(), null, null),
            log,
            onStdoutLine: null,
            CancellationToken.None));
        Assert.Equal("config_invalid", CliJson.CreateFailure(ex).Kind);
        Assert.Equal(0, runner.CallCount);
    }

    [Fact]
    public void FileSettingsReadFullyQualifiedExecutable()
    {
        var executable = TestCopilot.CreateExecutable();
        var path = Path.Combine(Directory.CreateTempSubdirectory("caf-copilot-cfg-").FullName, "config.json");
        File.WriteAllText(path, JsonSerializer.Serialize(new Dictionary<string, Dictionary<string, string>>
        {
            ["githubCopilot"] = new Dictionary<string, string> { ["executable"] = executable },
        }));
        Assert.Equal(executable, new FileGitHubCopilotSettingsSource(path).Load().Executable);
    }

    [Fact]
    public void FileSettingsRejectMissingExecutableFile()
    {
        var missing = Path.Combine(Directory.CreateTempSubdirectory("caf-copilot-missing-").FullName, "copilot.exe");
        var path = Path.Combine(Directory.CreateTempSubdirectory("caf-copilot-cfg-").FullName, "config.json");
        File.WriteAllText(path, JsonSerializer.Serialize(new Dictionary<string, Dictionary<string, string>>
        {
            ["githubCopilot"] = new Dictionary<string, string> { ["executable"] = missing },
        }));
        var ex = Assert.Throws<InvalidDataException>(() => new FileGitHubCopilotSettingsSource(path).Load());
        Assert.Contains("was not found", ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("""{"runLogViewer":{"enabled":true}}""")]
    [InlineData("""{"githubCopilot":{}}""")]
    [InlineData("""{"githubCopilot":{"executable":"copilot.exe"}}""")]
    [InlineData("""{"githubCopilot":{"executable":""}}""")]
    [InlineData("""{"githubCopilot":"copilot.exe"}""")]
    [InlineData("""{"githubCopilot":{"executable":1}}""")]
    [InlineData("not-json")]
    public void FileSettingsRejectMissingOrRelativeExecutable(string json)
    {
        var path = Path.Combine(Directory.CreateTempSubdirectory("caf-copilot-cfg-").FullName, "config.json");
        File.WriteAllText(path, json);
        Assert.Throws<InvalidDataException>(() => new FileGitHubCopilotSettingsSource(path).Load());
    }

    [Fact]
    public void MissingSettingsFileFails()
    {
        var path = Path.Combine(Directory.CreateTempSubdirectory("caf-copilot-cfg-").FullName, "config.json");
        var ex = Assert.Throws<InvalidDataException>(() => new FileGitHubCopilotSettingsSource(path).Load());
        Assert.Contains("was not found", ex.Message, StringComparison.Ordinal);
    }

    private static async Task<AgentRunResult> RunAsync(RecordingProcessRunner runner)
    {
        await using var log = TestRunLogs.CreateLog();
        return await TestCopilot.CreateDriver(runner).RunAsync(
            new AgentRunRequest(AgentFacade.GitHubCopilotAgent, "go", Path.GetTempPath(), null, null),
            log,
            onStdoutLine: null,
            CancellationToken.None);
    }
}

public class GrokBuildDriverTests
{
    [Fact]
    public async Task UnsupportedRequestedEffortFailsWhenCliReportsIgnoredOption()
    {
        var runner = new RecordingProcessRunner
        {
            Result = new ProcessRunResult(0,
                "{\"type\":\"text\",\"data\":\"ok\"}\n{\"type\":\"end\",\"sessionId\":\"bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb\"}",
                "model does not support reasoning effort; ignoring"),
        };
        await using var log = TestRunLogs.CreateLog();
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => new GrokBuildDriver(runner).RunAsync(
            new AgentRunRequest(AgentFacade.GrokBuildAgent, "go", Path.GetTempPath(), null, null,
                Model: "grok-4.7", ReasoningEffort: "medium"),
            log, onStdoutLine: null, CancellationToken.None));
        Assert.Contains("did not apply", ex.Message, StringComparison.Ordinal);
        Assert.Equal("option_not_applied", ex.Data[CliJson.FailureKindKey]);
        Assert.Equal(0, runner.Result.ExitCode);
    }

    [Fact]
    public async Task CurrentCliIgnoreWarningFailsWhenExitCodeIsZero()
    {
        var runner = new RecordingProcessRunner
        {
            Result = new ProcessRunResult(0,
                "{\"type\":\"text\",\"data\":\"ok\"}\n{\"type\":\"end\",\"sessionId\":\"bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb\"}",
                "warning: grok-4.6 isn't in the model catalog; ignoring --effort/--reasoning-effort low"),
        };
        await using var log = TestRunLogs.CreateLog();
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => new GrokBuildDriver(runner).RunAsync(
            new AgentRunRequest(AgentFacade.GrokBuildAgent, "go", Path.GetTempPath(), null, null,
                Model: "grok-4.6", ReasoningEffort: "low"),
            log, onStdoutLine: null, CancellationToken.None));
        Assert.Equal("option_not_applied", ex.Data[CliJson.FailureKindKey]);
    }

    [Fact]
    public async Task NonZeroExitWinsWhenCurrentCliAlsoIgnoresEffort()
    {
        var runner = new RecordingProcessRunner
        {
            Result = new ProcessRunResult(1,
                "{\"type\":\"error\",\"message\":\"unknown model id\"}",
                "warning: grok-4.6 isn't in the model catalog; ignoring --effort/--reasoning-effort low\nError: Couldn't set model 'grok-4.6'"),
        };
        await using var log = TestRunLogs.CreateLog();
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => new GrokBuildDriver(runner).RunAsync(
            new AgentRunRequest(AgentFacade.GrokBuildAgent, "go", Path.GetTempPath(), null, null,
                Model: "grok-4.6", ReasoningEffort: "low"),
            log, onStdoutLine: null, CancellationToken.None));
        Assert.Equal("non_zero_exit", ex.Data[CliJson.FailureKindKey]);
    }

    [Fact]
    public async Task ParsesCurrentStreamingJsonShape()
    {
        var runner = new RecordingProcessRunner
        {
            Result = new ProcessRunResult(
                0,
                """
                {"type":"available_commands","tools":["read_file"],"commands":["dotnet-file-based-apps"]}
                {"type":"thought","data":"The"}
                {"type":"thought","data":" user"}
                {"type":"text","data":"po"}
                {"type":"text","data":"ng"}
                {"type":"usage","usage":{"input_tokens":1,"output_tokens":1,"reasoning_tokens":1}}
                {"type":"end","stopReason":"end_turn","sessionId":"eeeeeeee-eeee-eeee-eeee-eeeeeeeeeeee","cwd":"D:\\ws","modelUsage":{"grok-4.7":{"modelCalls":1}}}
                """,
                ""),
        };
        var result = await RunAsync(runner);
        Assert.Equal("pong", result.OutputText);
        var sessionId = TestRunLogs.RequiredArgument(runner.LastRequest!.Arguments, "--session-id");
        Assert.Equal(sessionId, result.SessionId);
        var text = TestRunLogs.ReadShared(result.TextLogPath);
        Assert.Contains("assistant: pong", text, StringComparison.Ordinal);
        Assert.Contains("thought: The user", text, StringComparison.Ordinal);
        Assert.Contains("end stopReason=end_turn sessionId=" + sessionId, text, StringComparison.Ordinal);
    }

    [Fact]
    public void BuildArgumentsIncludeNonInteractiveFlags()
    {
        var args = GrokBuildDriver.BuildArguments(
            new AgentRunRequest(AgentFacade.GrokBuildAgent, "list files", @"D:\ws", null, null));
        Assert.Equal(
            ["--no-auto-update", "-p", "list files", "--cwd", @"D:\ws", "--output-format", "streaming-json", "--always-approve"],
            args);
    }

    [Fact]
    public void BuildArgumentsOmitsAlwaysApproveWhenAutoApproveFalse()
    {
        var args = GrokBuildDriver.BuildArguments(
            new AgentRunRequest(AgentFacade.GrokBuildAgent, "ask", @"D:\ws", null, null, AutoApprove: false));
        Assert.DoesNotContain("--always-approve", args);
        Assert.Contains("-p", args);
        Assert.Contains("streaming-json", args);
    }

    [Fact]
    public void BuildArgumentsSessionAndSkills()
    {
        var args = GrokBuildDriver.BuildArguments(
            new AgentRunRequest(
                AgentFacade.GrokBuildAgent,
                "next",
                @"D:\ws",
                "dddddddd-dddd-dddd-dddd-dddddddddddd",
                ["/review"]));
        Assert.Contains("--resume", args);
        Assert.DoesNotContain("--session-id", args);
        Assert.Contains("dddddddd-dddd-dddd-dddd-dddddddddddd", args);
        var prompt = args[args.IndexOf("-p") + 1];
        Assert.Equal("/review\nnext", prompt);
    }

    [Fact]
    public void BuildArgumentsPassesModelOnResumeWithoutRewritingPrompt()
    {
        const string prompt = "Mention model grok-3 in the notes.";
        var args = GrokBuildDriver.BuildArguments(
            new AgentRunRequest(
                AgentFacade.GrokBuildAgent,
                prompt,
                @"D:\ws",
                "dddddddd-dddd-dddd-dddd-dddddddddddd",
                null,
                Model: "grok-4"));
        Assert.Equal(
            [
                "--no-auto-update",
                "-p",
                prompt,
                "--cwd",
                @"D:\ws",
                "--output-format",
                "streaming-json",
                "--always-approve",
                "--model",
                "grok-4",
                "--resume",
                "dddddddd-dddd-dddd-dddd-dddddddddddd",
            ],
            args);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void BuildArgumentsOmitsModelWhenUnspecified(string? model)
    {
        var args = GrokBuildDriver.BuildArguments(
            new AgentRunRequest(AgentFacade.GrokBuildAgent, "ask", @"D:\ws", null, null, Model: model));
        Assert.DoesNotContain("--model", args);
        Assert.Equal("ask", args[args.IndexOf("-p") + 1]);
    }

    [Fact]
    public async Task ParsesStreamingJsonTextAndSessionId()
    {
        var runner = new RecordingProcessRunner
        {
            Result = new ProcessRunResult(
                0,
                """
                log line
                {"type":"text","data":"done"}
                {"type":"end","sessionId":"eeeeeeee-eeee-eeee-eeee-eeeeeeeeeeee","stopReason":"end_turn"}
                """,
                ""),
        };
        var result = await RunAsync(runner);
        Assert.Equal("done", result.OutputText);
        Assert.Equal(TestRunLogs.RequiredArgument(runner.LastRequest!.Arguments, "--session-id"), result.SessionId);
        Assert.Equal("grok", runner.LastRequest.FileName);
    }

    [Fact]
    public async Task ParsesConcatenatedTextChunks()
    {
        var runner = new RecordingProcessRunner
        {
            Result = new ProcessRunResult(
                0,
                """
                {"type":"text","data":"nes"}
                {"type":"text","data":"ted"}
                {"type":"end","sessionId":"ffffffff-ffff-ffff-ffff-ffffffffffff"}
                """,
                ""),
        };
        var result = await RunAsync(runner);
        Assert.Equal("nested", result.OutputText);
        Assert.Equal(TestRunLogs.RequiredArgument(runner.LastRequest!.Arguments, "--session-id"), result.SessionId);
    }

    [Fact]
    public async Task DoesNotTreatLogUuidAsSessionId()
    {
        var runner = new RecordingProcessRunner
        {
            Result = new ProcessRunResult(
                0,
                """
                session 88888888-8888-8888-8888-888888888888 started
                {"type":"text","data":"ok"}
                {"type":"end","stopReason":"end_turn"}
                """,
                ""),
        };
        var result = await RunAsync(runner);
        var sessionId = TestRunLogs.RequiredArgument(runner.LastRequest!.Arguments, "--session-id");
        Assert.Equal(sessionId, result.SessionId);
        Assert.DoesNotContain("88888888-8888-8888-8888-888888888888", sessionId, StringComparison.Ordinal);
        Assert.Equal("ok", result.OutputText);
    }

    [Fact]
    public async Task ThrowsWhenResponseFieldIsMissing()
    {
        var runner = new RecordingProcessRunner
        {
            Result = new ProcessRunResult(0, """{"type":"end","sessionId":"aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa"}""", ""),
        };
        await Assert.ThrowsAsync<InvalidOperationException>(() => RunAsync(runner));
    }

    [Fact]
    public async Task NonZeroExitThrows()
    {
        var runner = new RecordingProcessRunner
        {
            Result = new ProcessRunResult(1, "", "boom"),
        };
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => RunAsync(runner));
        Assert.Contains("exited with code 1", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task MissingJsonThrows()
    {
        var runner = new RecordingProcessRunner
        {
            Result = new ProcessRunResult(0, "no json here", ""),
        };
        await Assert.ThrowsAsync<InvalidOperationException>(() => RunAsync(runner));
    }

    [Fact]
    public async Task LogsToolCallSummaryWithoutHugePayload()
    {
        var huge = new string('x', 4000);
        var stdout =
            """
            {"type":"tool_call","toolCallId":"call_1","title":"Read","kind":"read","status":"in_progress","toolName":"read_file","rawInput":{"path":"src/main.rs"}}
            """
            + "\n{\"type\":\"tool_call_update\",\"toolCallId\":\"call_1\",\"status\":\"completed\",\"rawOutput\":{\"body\":\"" + huge + "\"}}\n"
            + """
            {"type":"text","data":"done"}
            {"type":"end","sessionId":"eeeeeeee-eeee-eeee-eeee-eeeeeeeeeeee","stopReason":"end_turn"}
            """;
        var runner = new RecordingProcessRunner
        {
            Result = new ProcessRunResult(0, stdout, ""),
        };
        var result = await RunAsync(runner);
        var events = TestRunLogs.ReadShared(result.EventsLogPath);
        var text = TestRunLogs.ReadShared(result.TextLogPath);
        Assert.Contains("\"type\":\"tool_call\"", events, StringComparison.Ordinal);
        Assert.Contains("read_file", events, StringComparison.Ordinal);
        Assert.Contains(huge, events, StringComparison.Ordinal);
        Assert.Contains("tool start read_file (read)", text, StringComparison.Ordinal);
        Assert.Contains("src/main.rs", text, StringComparison.Ordinal);
        Assert.Contains("tool completed call_1", text, StringComparison.Ordinal);
        Assert.DoesNotContain(huge, text, StringComparison.Ordinal);
        Assert.Equal("done", result.OutputText);
    }

    private static async Task<AgentRunResult> RunAsync(RecordingProcessRunner runner)
    {
        await using var log = TestRunLogs.CreateLog();
        return await new GrokBuildDriver(runner).RunAsync(
            new AgentRunRequest(AgentFacade.GrokBuildAgent, "go", Path.GetTempPath(), null, null),
            log,
            onStdoutLine: null,
            CancellationToken.None);
    }
}

public class CursorCliDriverTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ResolveSelectsCatalogIdAndKeepsResumeSeparate(bool resume)
    {
        var selected = CursorModelCatalog.Resolve(
            CursorModelCatalog.ParseIds(RecordingProcessRunner.CursorCatalogFixture),
            "claude-opus-4-8",
            "high",
            false);
        var args = CursorCliDriver.BuildArguments(
            new AgentRunRequest(
                AgentFacade.CursorAgent,
                "hello",
                @"C:\repo",
                resume ? "cursor-session" : null,
                null),
            selected);
        Assert.Contains("claude-opus-4-8-high", args);
        Assert.DoesNotContain("[", string.Join(" ", args));
        Assert.Equal(resume, args.Contains("--resume"));
    }

    [Fact]
    public void ResolveMapsComposerFastAndRejectsMissingEffort()
    {
        var catalog = CursorModelCatalog.ParseIds(RecordingProcessRunner.CursorCatalogFixture);
        Assert.Equal("composer-2.5", CursorModelCatalog.Resolve(catalog, "composer-2.5", null, false));
        Assert.Equal("composer-2.5-fast", CursorModelCatalog.Resolve(catalog, "composer-2.5", null, true));
        Assert.Equal("claude-opus-4-8-high-fast", CursorModelCatalog.Resolve(catalog, "claude-opus-4-8-high", null, true));
        Assert.Equal("claude-opus-4-8-thinking-high", CursorModelCatalog.Resolve(catalog, "claude-opus-4-8-thinking", "high", false));
        Assert.Equal("gpt-5.5-extra-high", CursorModelCatalog.Resolve(catalog, "gpt-5.5", "extra-high", false));
        Assert.Equal("alpha-turbo", CursorModelCatalog.Resolve(catalog, "alpha", "turbo", false));
        var missing = Assert.Throws<ArgumentException>(() => CursorModelCatalog.Resolve(catalog, "composer-2.5", "high", false));
        Assert.Contains("composer-2.5-fast", missing.Message, StringComparison.Ordinal);
        Assert.Contains("Available ids: composer-2.5, composer-2.5-fast", missing.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("composer-2.5[effort=low]", "medium", null)]
    [InlineData("composer-2.5-fast", null, false)]
    [InlineData("composer-2.5-high", "medium", null)]
    [InlineData("composer-2.5-fast", null, true)]
    [InlineData("composer-2.5[context=1m]", "high", null)]
    [InlineData("composer-2.5[context=1m", "high", null)]
    [InlineData("[context=1m]", "high", null)]
    public void InvalidOrDuplicateModelParametersFail(string model, string? effort, bool? fast)
    {
        var catalog = CursorModelCatalog.ParseIds(RecordingProcessRunner.CursorCatalogFixture);
        Assert.Throws<ArgumentException>(() => CursorModelCatalog.Resolve(catalog, model, effort, fast));
    }

    [Fact]
    public void BuildArgumentsIncludeNonInteractiveFlags()
    {
        var args = CursorCliDriver.BuildArguments(
            new AgentRunRequest(AgentFacade.CursorAgent, "Reply with exactly: pong", @"C:\repo", null, null));
        Assert.Equal(
            [
                "--print",
                "--output-format",
                "stream-json",
                "--trust",
                "--workspace",
                @"C:\repo",
                "--force",
                "Reply with exactly: pong",
            ],
            args);
        Assert.DoesNotContain("--continue", args);
        Assert.DoesNotContain("--yolo", args);
        Assert.DoesNotContain("--stream-partial-output", args);
    }

    [Fact]
    public void BuildArgumentsOmitsForceWhenAutoApproveFalse()
    {
        var args = CursorCliDriver.BuildArguments(
            new AgentRunRequest(AgentFacade.CursorAgent, "ask", @"C:\repo", null, null, AutoApprove: false));
        Assert.Equal(
            [
                "--print",
                "--output-format",
                "stream-json",
                "--trust",
                "--workspace",
                @"C:\repo",
                "ask",
            ],
            args);
        Assert.DoesNotContain("--force", args);
        Assert.DoesNotContain("--yolo", args);
        Assert.Contains("--trust", args);
    }

    [Fact]
    public void BuildArgumentsResumeSessionAndWorkingDirectory()
    {
        var args = CursorCliDriver.BuildArguments(
            new AgentRunRequest(
                AgentFacade.CursorAgent,
                "continue",
                @"D:\ws",
                "c6b62c6f-7ead-4fd6-9922-e952131177ff",
                ["$dotnet-file-based-apps"]));
        Assert.Contains("--resume", args);
        Assert.Contains("c6b62c6f-7ead-4fd6-9922-e952131177ff", args);
        Assert.Contains("--workspace", args);
        Assert.Contains(@"D:\ws", args);
        Assert.Equal("continue", args[^1]);
        Assert.DoesNotContain("/dotnet-file-based-apps", args);
        Assert.DoesNotContain("--continue", args);
    }

    [Fact]
    public void FileNameAvoidsWindowsCmdWrapper()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Equal("cursor-agent.ps1", CursorCliDriver.FileName);
        }
        else
        {
            Assert.Equal("cursor-agent", CursorCliDriver.FileName);
        }
    }

    [Fact]
    public async Task RunPassesMultilinePromptAsSingleArgument()
    {
        var prompt = "Reply with exactly: pong\nSecond line.";
        var runner = new RecordingProcessRunner
        {
            Result = new ProcessRunResult(
                0,
                """{"type":"result","subtype":"success","result":"pong","session_id":"aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa"}""",
                ""),
        };
        await using var log = TestRunLogs.CreateLog();
        await new CursorCliDriver(runner).RunAsync(
            new AgentRunRequest(AgentFacade.CursorAgent, prompt, Path.GetTempPath(), null, null),
            log,
            onStdoutLine: null,
            CancellationToken.None);
        Assert.Equal(CursorCliDriver.FileName, runner.LastRequest!.FileName);
        Assert.Equal(prompt, runner.LastRequest.Arguments[^1]);
        Assert.Contains('\n', runner.LastRequest.Arguments[^1]);
        Assert.Null(runner.LastRequest.StandardInputText);
    }

    [Fact]
    public void SkillsDoNotRewritePrompt()
    {
        var args = CursorCliDriver.BuildArguments(
            new AgentRunRequest(
                AgentFacade.CursorAgent,
                "body",
                @"C:\repo",
                null,
                ["review", "$dotnet-file-based-apps"]));
        Assert.Equal("body", args[^1]);
        Assert.DoesNotContain("/review", args);
        Assert.DoesNotContain("Use the /review skill.", args);
    }

    [Fact]
    public void BuildArgumentsPassesModelOnResumeWithoutRewritingPrompt()
    {
        const string prompt = "Mention model gpt-5 in the notes.";
        var args = CursorCliDriver.BuildArguments(
            new AgentRunRequest(
                AgentFacade.CursorAgent,
                prompt,
                @"C:\repo",
                "c6b62c6f-7ead-4fd6-9922-e952131177ff",
                null,
                Model: "composer-2"));
        Assert.Equal(
            [
                "--print",
                "--output-format",
                "stream-json",
                "--trust",
                "--workspace",
                @"C:\repo",
                "--force",
                "--model",
                "composer-2",
                "--resume",
                "c6b62c6f-7ead-4fd6-9922-e952131177ff",
                prompt,
            ],
            args);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void BuildArgumentsOmitsModelWhenUnspecified(string? model)
    {
        var args = CursorCliDriver.BuildArguments(
            new AgentRunRequest(AgentFacade.CursorAgent, "ask", @"C:\repo", null, null, Model: model));
        Assert.DoesNotContain("--model", args);
        Assert.Equal("ask", args[^1]);
    }

    [Fact]
    public void BuildArgumentsPreservesModelSpacingWhenOptionsAreOmitted()
    {
        const string model = "composer-2.5 [context=1m]";
        var args = CursorCliDriver.BuildArguments(
            new AgentRunRequest(AgentFacade.CursorAgent, "ask", @"C:\repo", null, null, Model: model));

        Assert.Equal(model, args[args.IndexOf("--model") + 1]);
    }

    [Fact]
    public async Task ParsesOfficialStreamJsonResultAndSessionId()
    {
        var runner = new RecordingProcessRunner
        {
            Result = new ProcessRunResult(0, OfficialStreamJsonFixture(), ""),
        };
        var result = await RunAsync(runner);
        Assert.Equal("Done! I've created the summary in summary.txt", result.OutputText);
        Assert.Equal("c6b62c6f-7ead-4fd6-9922-e952131177ff", result.SessionId);
        Assert.Equal(0, result.ExitCode);
        Assert.Equal("final_response", result.OutputKind);
        Assert.Equal(CursorCliDriver.FileName, runner.LastRequest!.FileName);
        Assert.Equal(Path.GetTempPath(), runner.LastRequest.WorkingDirectory);
    }

    [Fact]
    public async Task PrefersResultEventOverThinkingAndToolProgress()
    {
        var runner = new RecordingProcessRunner
        {
            Result = new ProcessRunResult(
                0,
                """
                {"type":"system","subtype":"init","session_id":"aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa"}
                {"type":"thinking","text":"I should inspect the repo"}
                {"type":"assistant","message":{"role":"assistant","content":[{"type":"text","text":"I'll look at the files"}]}}
                {"type":"tool_call","subtype":"started","call_id":"toolu_1","tool_call":{"readToolCall":{"args":{"path":"README.md"}}},"session_id":"aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa"}
                {"type":"tool_call","subtype":"completed","call_id":"toolu_1","tool_call":{"readToolCall":{"args":{"path":"README.md"},"result":{"success":{"content":"# Project"}}}}}
                {"type":"assistant","message":{"role":"assistant","content":[{"type":"text","text":"pong"}]}}
                {"type":"result","subtype":"success","is_error":false,"result":"pong","session_id":"aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa"}
                """,
                ""),
        };
        var result = await RunAsync(runner);
        Assert.Equal("pong", result.OutputText);
        Assert.Equal("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa", result.SessionId);
        Assert.DoesNotContain("I should inspect the repo", result.OutputText, StringComparison.Ordinal);
        Assert.DoesNotContain("I'll look at the files", result.OutputText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task FallsBackToAssistantTextWhenResultEventIsMissing()
    {
        var runner = new RecordingProcessRunner
        {
            Result = new ProcessRunResult(
                0,
                """
                {"type":"system","subtype":"init","session_id":"bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb"}
                {"type":"assistant","message":{"role":"assistant","content":[{"type":"text","text":"hello"}]}}
                {"type":"assistant","message":{"role":"assistant","content":[{"type":"text","text":"world"}]}}
                """,
                ""),
        };
        var result = await RunAsync(runner);
        Assert.Equal("hello\nworld", result.OutputText);
        Assert.Equal("bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb", result.SessionId);
        Assert.Equal("assistant_transcript", result.OutputKind);
    }

    [Fact]
    public async Task KeepsTerminalResultAsTranscriptWhenItsCompositionCannotBeVerified()
    {
        var runner = new RecordingProcessRunner
        {
            Result = new ProcessRunResult(
                0,
                """
                {"type":"assistant","message":{"role":"assistant","content":[{"type":"text","text":"progress"}]}}
                {"type":"result","subtype":"success","result":"different terminal report","session_id":"bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb"}
                """,
                ""),
        };

        var result = await RunAsync(runner);
        Assert.Equal("different terminal report", result.OutputText);
        Assert.Equal("assistant_transcript", result.OutputKind);
    }

    [Fact]
    public async Task TreatsResultOnlyOutputAsTranscriptBecauseFinalReportCannotBeVerified()
    {
        var runner = new RecordingProcessRunner
        {
            Result = new ProcessRunResult(
                0,
                """{"type":"result","subtype":"success","result":"terminal text","session_id":"bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb"}""",
                ""),
        };

        var result = await RunAsync(runner);
        Assert.Equal("terminal text", result.OutputText);
        Assert.Equal("assistant_transcript", result.OutputKind);
    }

    [Fact]
    public async Task CoalescesRegularAssistantEventsInHumanLogWithoutDuplicatingResult()
    {
        var runner = new RecordingProcessRunner
        {
            Result = new ProcessRunResult(
                0,
                """
                {"type":"assistant","message":{"role":"assistant","content":[{"type":"text","text":"I'll "}]}}
                {"type":"assistant","message":{"role":"assistant","content":[{"type":"text","text":"read the README"}]}}
                {"type":"result","subtype":"success","result":"I'll read the README","session_id":"dddddddd-dddd-dddd-dddd-dddddddddddd"}
                """,
                ""),
        };
        await using var log = TestRunLogs.CreateLog();

        var result = await new CursorCliDriver(runner).RunAsync(
            new AgentRunRequest(AgentFacade.CursorAgent, "go", Path.GetTempPath(), null, null),
            log,
            onStdoutLine: null,
            CancellationToken.None);

        await log.DisposeAsync();
        var text = TestRunLogs.ReadShared(result.TextLogPath);
        var assistantLines = text.Replace("\r\n", "\n", StringComparison.Ordinal)
            .Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Where(line => line.Contains(" assistant:", StringComparison.Ordinal))
            .ToList();
        Assert.Single(assistantLines);
        Assert.Contains("assistant: I'll read the README", assistantLines[0], StringComparison.Ordinal);
        Assert.DoesNotContain("result: I'll read the README", text, StringComparison.Ordinal);
        Assert.Equal("I'll read the README", result.OutputText);
    }

    [Fact]
    public async Task IgnoresUnknownEventsAndDuplicateAssistantFlush()
    {
        var runner = new RecordingProcessRunner
        {
            Result = new ProcessRunResult(
                0,
                """
                {"type":"system","subtype":"init","session_id":"cccccccc-cccc-cccc-cccc-cccccccccccc"}
                {"type":"future_event","payload":{"ignored":true}}
                {"type":"assistant","timestamp_ms":1,"message":{"role":"assistant","content":[{"type":"text","text":"po"}]}}
                {"type":"assistant","timestamp_ms":2,"model_call_id":"call_1","message":{"role":"assistant","content":[{"type":"text","text":"po"}]}}
                {"type":"assistant","timestamp_ms":3,"message":{"role":"assistant","content":[{"type":"text","text":"ng"}]}}
                {"type":"result","subtype":"success","result":"pong","session_id":"cccccccc-cccc-cccc-cccc-cccccccccccc"}
                """,
                ""),
        };
        var result = await RunAsync(runner);
        Assert.Equal("pong", result.OutputText);
        Assert.Equal("cccccccc-cccc-cccc-cccc-cccccccccccc", result.SessionId);
    }

    [Fact]
    public async Task DoesNotTreatRequestIdOrArbitraryUuidAsSessionId()
    {
        var runner = new RecordingProcessRunner
        {
            Result = new ProcessRunResult(
                0,
                """
                {"type":"assistant","message":{"role":"assistant","content":[{"type":"text","text":"see 99999999-9999-9999-9999-999999999999"}]}}
                {"type":"result","subtype":"success","result":"see 99999999-9999-9999-9999-999999999999","request_id":"10e11780-df2f-45dc-a1ff-4540af32e9c0"}
                """,
                ""),
        };
        var result = await RunAsync(runner);
        Assert.Equal(string.Empty, result.SessionId);
        Assert.Equal("see 99999999-9999-9999-9999-999999999999", result.OutputText);
    }

    [Fact]
    public async Task MixedNonJsonLineFailsEvenWhenResultExists()
    {
        var runner = new RecordingProcessRunner
        {
            Result = new ProcessRunResult(
                0,
                """
                warning: not json
                {"type":"assistant","message":{"role":"assistant","content":[{"type":"text","text":"pong"}]}}
                {"type":"result","subtype":"success","result":"pong","session_id":"aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa"}
                """,
                ""),
        };
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => RunAsync(runner));
        Assert.Contains("not a JSON object event", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task MixedNonObjectJsonFailsEvenWhenResultExists()
    {
        var runner = new RecordingProcessRunner
        {
            Result = new ProcessRunResult(
                0,
                """
                [1,2]
                {"type":"result","subtype":"success","result":"pong","session_id":"aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa"}
                """,
                ""),
        };
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => RunAsync(runner));
        Assert.Contains("not a JSON object event", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task MalformedJsonThrowsWhenNoJsonObjectExists()
    {
        var runner = new RecordingProcessRunner
        {
            Result = new ProcessRunResult(0, "not-json\n{oops", ""),
        };
        await Assert.ThrowsAsync<InvalidOperationException>(() => RunAsync(runner));
    }

    [Fact]
    public async Task EmptyStdoutThrows()
    {
        var runner = new RecordingProcessRunner
        {
            Result = new ProcessRunResult(0, "  ", ""),
        };
        await Assert.ThrowsAsync<InvalidOperationException>(() => RunAsync(runner));
    }

    [Fact]
    public async Task ThrowsWhenAssistantTextIsMissing()
    {
        var runner = new RecordingProcessRunner
        {
            Result = new ProcessRunResult(
                0,
                """{"type":"system","subtype":"init","session_id":"aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa"}""",
                ""),
        };
        await Assert.ThrowsAsync<InvalidOperationException>(() => RunAsync(runner));
    }

    [Fact]
    public async Task NonZeroExitThrows()
    {
        var runner = new RecordingProcessRunner
        {
            Result = new ProcessRunResult(1, "", "Authentication required"),
        };
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => RunAsync(runner));
        Assert.Contains("exited with code 1", ex.Message, StringComparison.Ordinal);
        Assert.Contains("Authentication required", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task StreamsEventsToRunLog()
    {
        var runner = new RecordingProcessRunner
        {
            Result = new ProcessRunResult(
                0,
                """
                {"type":"system","subtype":"init","session_id":"aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa","model":"Composer"}
                {"type":"thinking","text":"plan"}
                {"type":"assistant","message":{"role":"assistant","content":[{"type":"text","text":"pong"}]}}
                {"type":"result","subtype":"success","result":"pong","session_id":"aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa"}
                """,
                "warn"),
        };
        await using var log = TestRunLogs.CreateLog();
        var result = await new CursorCliDriver(runner).RunAsync(
            new AgentRunRequest(AgentFacade.CursorAgent, "go", Path.GetTempPath(), null, null),
            log,
            onStdoutLine: null,
            CancellationToken.None);
        var events = TestRunLogs.ReadShared(result.EventsLogPath);
        var text = TestRunLogs.ReadShared(result.TextLogPath);
        Assert.Contains("\"type\":\"system\"", events, StringComparison.Ordinal);
        Assert.Contains("\"type\":\"assistant\"", events, StringComparison.Ordinal);
        Assert.Contains("assistant: pong", text, StringComparison.Ordinal);
        Assert.Contains("thought: plan", text, StringComparison.Ordinal);
        Assert.Contains("stderr", text, StringComparison.Ordinal);
        Assert.Contains("warn", text, StringComparison.Ordinal);
        Assert.Equal("pong", result.OutputText);
    }

    private static async Task<AgentRunResult> RunAsync(RecordingProcessRunner runner)
    {
        await using var log = TestRunLogs.CreateLog();
        return await new CursorCliDriver(runner).RunAsync(
            new AgentRunRequest(AgentFacade.CursorAgent, "go", Path.GetTempPath(), null, null),
            log,
            onStdoutLine: null,
            CancellationToken.None);
    }

    private static string OfficialStreamJsonFixture()
    {
        return """
            {"type":"system","subtype":"init","apiKeySource":"login","cwd":"/Users/user/project","session_id":"c6b62c6f-7ead-4fd6-9922-e952131177ff","model":"Claude 4 Sonnet","permissionMode":"default"}
            {"type":"user","message":{"role":"user","content":[{"type":"text","text":"Read README.md and create a summary"}]},"session_id":"c6b62c6f-7ead-4fd6-9922-e952131177ff"}
            {"type":"assistant","message":{"role":"assistant","content":[{"type":"text","text":"I'll read the README.md file"}]},"session_id":"c6b62c6f-7ead-4fd6-9922-e952131177ff"}
            {"type":"tool_call","subtype":"started","call_id":"toolu_vrtx_01NnjaR886UcE8whekg2MGJd","tool_call":{"readToolCall":{"args":{"path":"README.md"}}},"session_id":"c6b62c6f-7ead-4fd6-9922-e952131177ff"}
            {"type":"tool_call","subtype":"completed","call_id":"toolu_vrtx_01NnjaR886UcE8whekg2MGJd","tool_call":{"readToolCall":{"args":{"path":"README.md"},"result":{"success":{"content":"# Project\n\nThis is a sample project...","isEmpty":false,"exceededLimit":false,"totalLines":54,"totalChars":1254}}}},"session_id":"c6b62c6f-7ead-4fd6-9922-e952131177ff"}
            {"type":"assistant","message":{"role":"assistant","content":[{"type":"text","text":"Based on the README, I'll create a summary"}]},"session_id":"c6b62c6f-7ead-4fd6-9922-e952131177ff"}
            {"type":"tool_call","subtype":"started","call_id":"toolu_vrtx_01Q3VHVnWFSKygaRPT7WDxrv","tool_call":{"writeToolCall":{"args":{"path":"summary.txt","fileText":"# README Summary\n\nThis project contains...","toolCallId":"toolu_vrtx_01Q3VHVnWFSKygaRPT7WDxrv"}}},"session_id":"c6b62c6f-7ead-4fd6-9922-e952131177ff"}
            {"type":"tool_call","subtype":"completed","call_id":"toolu_vrtx_01Q3VHVnWFSKygaRPT7WDxrv","tool_call":{"writeToolCall":{"args":{"path":"summary.txt","fileText":"# README Summary\n\nThis project contains...","toolCallId":"toolu_vrtx_01Q3VHVnWFSKygaRPT7WDxrv"},"result":{"success":{"path":"/Users/user/project/summary.txt","linesCreated":19,"fileSize":942}}}},"session_id":"c6b62c6f-7ead-4fd6-9922-e952131177ff"}
            {"type":"assistant","message":{"role":"assistant","content":[{"type":"text","text":"Done! I've created the summary in summary.txt"}]},"session_id":"c6b62c6f-7ead-4fd6-9922-e952131177ff"}
            {"type":"result","subtype":"success","duration_ms":5234,"duration_api_ms":5234,"is_error":false,"result":"I'll read the README.md fileBased on the README, I'll create a summaryDone! I've created the summary in summary.txt","session_id":"c6b62c6f-7ead-4fd6-9922-e952131177ff","request_id":"10e11780-df2f-45dc-a1ff-4540af32e9c0"}
            """;
    }
}

public class SkillConversionTests
{
    [Fact]
    public void CopilotLeavesPromptUnchangedWithoutSkills()
    {
        Assert.Equal("body", GitHubCopilotDriver.ApplyCopilotSkills("body", null));
        Assert.Equal("body", GitHubCopilotDriver.ApplyCopilotSkills("body", []));
    }

    [Fact]
    public void CopilotConvertsCodexSkillPrefixToSlash()
    {
        Assert.Equal("/dotnet-file-based-apps", GitHubCopilotDriver.ToSlashName("$dotnet-file-based-apps"));
        Assert.Equal("/review", GitHubCopilotDriver.ToSlashName("review"));
        Assert.Equal(
            "Use the /review skill.\nbody",
            GitHubCopilotDriver.ApplyCopilotSkills("body", ["review"]));
    }

    [Fact]
    public void GrokConvertsCodexSkillPrefixToSlash()
    {
        Assert.Equal("/dotnet-file-based-apps", GrokBuildDriver.ToSlashInvocation("$dotnet-file-based-apps"));
        Assert.Equal("/review", GrokBuildDriver.ToSlashInvocation("/review"));
    }

    [Fact]
    public void EmptySkillNameThrowsOnEachDriver()
    {
        Assert.Throws<ArgumentException>(() => GitHubCopilotDriver.ToSlashName("$"));
        Assert.Throws<ArgumentException>(() => GrokBuildDriver.ToSlashInvocation("$"));
    }
}

/// <summary>
/// Facade 委譲 Skill が relay-only 契約を失っていないことを検証する。
/// 全文一致ではなく、Codex が対象作業を行わないこと、Skill 後本文が外部 agent 用 payload であること、
/// 既存の start_agent 契約が残っていることを確認する。apm-packages 配下の新規同種 Skill も対象にする。
/// </summary>
public class FacadeDelegationSkillContractTests
{
    private static readonly string[] KnownFacadeDelegationSkillNames =
    [
        "github-copilot",
        "grok-build",
        "cursor",
        "codex",
        "antigravity",
        "jules",
    ];

    private static readonly (string Name, string SessionLabel)[] KnownAgentSessionLabels =
    [
        ("github-copilot", "Copilot session"),
        ("grok-build", "Grok session"),
        ("cursor", "Cursor session"),
        ("codex", "Codex CLI session"),
        ("antigravity", "Antigravity conversation"),
        ("jules", "Jules session"),
    ];

    private static readonly string[] RequiredRelayContractPhrases =
    [
        "Codex 自身は対象作業を実行しない",
        "薄い UI shell / relay",
        "planner / executor / reviewer / orchestrator",
        "外部 agent に渡す作業 payload",
        "Codex 自身への作業実行指示として扱わない",
        "`prompt` としてそのまま外部 agent に渡す",
        "補足、要約、再構成、再計画、分割をしない",
        "`request_id`",
        "`start_agent`",
        "`wait_agent_job`",
        "`get_agent_job`",
        "`working_directory`",
        "`session_id`",
        "`skills`",
        "`result.outputText`",
        "`result.sessionId`",
        "repository / source code の調査",
        "Issue / PR 等の内容取得・分析",
        "memory の検索",
        "web 検索",
        "shell command の実行",
        "独自のプラン作成",
        "実装・ファイル編集",
        "テスト・検証",
        "レビュー",
        "外部 agent と並行した独自調査",
        "外部 agent の結果を材料にした独自の再計画・補完",
        "外部 agent を走らせながら Codex 側でも同じ Issue とコードを調査する動きは不正である",
        "独自回答を追加しない",
        "この Skill の役割は relay である",
        "ユーザーへの主たる応答である",
        "委譲ヘッダ",
        "委譲本文",
        "委譲先 SKILL",
        "親がこの relay を開始する呼び出し",
        "この Skill が指定されたこと自体は、委譲先へ同じ Skill を渡す理由にならない",
        "`skills` は Facade options のキーではない",
        "新規 job と継続では `skills` を渡さない",
        "委譲本文から Skill 名を抽出して `skills` へ複製しない",
        "半角スペース1つか改行",
        "`agent` はこの relay の agent 名であり、同じ名前を `skills` へ重ねない",
    ];

    private static readonly string[] RequiredHeadings =
    [
        "## ユーザー本文の意味",
        "## request_id と session_id の lifetime",
        "## start_agent は毎回 full request を再構成する",
        "## Codex が行ってよい処理",
        "## start_agent 直前の preflight",
        "## Exact retry",
        "## Follow-up continuation",
        "## Codex が行ってはならない処理",
        "## 外部 agent 結果の中継",
    ];

    private static readonly string[] ForbiddenLegacyMultiTurnPhrases =
    [
        "この作業用の `request_id` を UUID で一度だけ作り",
        "失っても同じ値を使う。新しい id で `start_agent` を打ち直さない",
    ];

    [Fact]
    public void DiscoversKnownFacadeDelegationSkillsWithoutHardcodingOnlyThoseFiles()
    {
        var skills = LoadFacadeDelegationSkills();
        var names = skills.Select(skill => skill.Name).ToHashSet(StringComparer.Ordinal);
        foreach (var expected in KnownFacadeDelegationSkillNames)
        {
            Assert.True(names.Contains(expected), "Missing Facade delegation Skill: " + expected);
        }
    }

    [Fact]
    public void ExternalAgentOrchestrationSkillDefinesParentContract()
    {
        var path = EnumerateSkillFiles(LocateRepoRoot())
            .Single(path => path.Contains("external-agent-orchestration", StringComparison.Ordinal));
        var text = File.ReadAllText(path);
        var skill = ParseSkill(path, text);
        var frontmatterEnd = text.IndexOf("\n---", StringComparison.Ordinal);
        var frontmatter = text[..frontmatterEnd];

        Assert.Equal("external-agent-orchestration", skill.Name);
        Assert.Equal("true", ReadFrontmatterValue(frontmatter, "user-invocable"));
        Assert.False(IsRelayOnlyFacadeDelegationSkill(text));
        Assert.Contains("親は目的・制約・受入条件の理解", text, StringComparison.Ordinal);
        Assert.Contains("成果の統合判断、レビュー、受入", text, StringComparison.Ordinal);
        Assert.Contains("修正可能な不足は、根拠・期待結果・修正範囲を添えてworkerへ戻す", text, StringComparison.Ordinal);
        Assert.DoesNotContain("Codex 自身は対象作業を実行しない", text, StringComparison.Ordinal);
        Assert.DoesNotContain("薄い UI shell / relay", text, StringComparison.Ordinal);
    }

    [Fact]
    public void FacadeDelegationSkillsShareRelayOnlyContract()
    {
        var skills = LoadFacadeDelegationSkills();
        Assert.NotEmpty(skills);
        foreach (var skill in skills)
        {
            foreach (var heading in RequiredHeadings)
            {
                Assert.True(
                    skill.Text.Contains(heading, StringComparison.Ordinal),
                    skill.Name + " is missing heading: " + heading);
            }

            foreach (var phrase in RequiredRelayContractPhrases)
            {
                Assert.True(
                    skill.Text.Contains(phrase, StringComparison.Ordinal),
                    skill.Name + " is missing relay-only contract phrase: " + phrase);
            }

            Assert.StartsWith(
                "Codex 自身は対象作業を実行しない。",
                skill.Description,
                StringComparison.Ordinal);
            Assert.Contains("委譲", skill.Description, StringComparison.Ordinal);
            Assert.Contains("中継", skill.Description, StringComparison.Ordinal);
            Assert.Contains("薄い UI shell / relay", skill.Description, StringComparison.Ordinal);
            Assert.Contains("- `agent`: `" + skill.Name + "`", skill.Text, StringComparison.Ordinal);
            Assert.Contains("通常は `timeout_seconds` を指定せず", skill.Text, StringComparison.Ordinal);
            Assert.Contains("上書きする理由がある場合だけ指定する", skill.Text, StringComparison.Ordinal);
            Assert.Contains(
                "委譲ヘッダは `$" + skill.Name + "` である",
                skill.Text,
                StringComparison.Ordinal);
            Assert.Contains(
                "`prompt` に `$" + skill.Name + "` や `/" + skill.Name + "` を追加しない",
                skill.Text,
                StringComparison.Ordinal);
            Assert.Contains(
                "`skills` に `" + skill.Name + "` を入れない",
                skill.Text,
                StringComparison.Ordinal);
            Assert.DoesNotContain(
                "ユーザーが通し指定した Skill 名だけ。Codex 形式のまま渡す",
                skill.Text,
                StringComparison.Ordinal);
        }
    }

    [Fact]
    public void FacadeDelegationSkillsKeepAgentSpecificIdentity()
    {
        var skills = LoadFacadeDelegationSkills().ToDictionary(skill => skill.Name, StringComparer.Ordinal);
        foreach (var (name, sessionLabel) in KnownAgentSessionLabels)
        {
            Assert.True(skills.ContainsKey(name), "Missing Skill for agent: " + name);
            var text = skills[name].Text;
            Assert.Contains("- `agent`: `" + name + "`", text, StringComparison.Ordinal);
            Assert.Contains(sessionLabel, text, StringComparison.Ordinal);
            foreach (var other in KnownFacadeDelegationSkillNames.Where(candidate => candidate != name))
            {
                Assert.DoesNotContain("- `agent`: `" + other + "`", text, StringComparison.Ordinal);
            }
        }
    }

    [Fact]
    public void RelayContractTreatsIssuePlanningPromptAsExternalPayloadNotCodexWork()
    {
        // `$grok-build` のあとに Issue URL とプラン作成依頼を書いても、
        // Codex は Facade tool だけを呼び、Issue / code 調査と plan は外部 agent の作業である。
        foreach (var skill in LoadFacadeDelegationSkills())
        {
            Assert.Contains("外部 agent に渡す作業 payload", skill.Text, StringComparison.Ordinal);
            Assert.Contains("Codex 自身への作業実行指示として扱わない", skill.Text, StringComparison.Ordinal);
            Assert.Contains(
                "外部 agent を走らせながら Codex 側でも同じ Issue とコードを調査する動きは不正である",
                skill.Text,
                StringComparison.Ordinal);
            Assert.Contains("独自のプラン作成", skill.Text, StringComparison.Ordinal);
            Assert.Contains("外部 agent の結果そのものがユーザーへの主たる応答である", skill.Text, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void RelaySkillsUseOnlyActualUserPayloadAndFailClosedOnMcpErrors()
    {
        foreach (var skill in LoadFacadeDelegationSkills())
        {
            Assert.Contains("実際のユーザー", skill.Text, StringComparison.Ordinal);
            Assert.Contains("`$" + skill.Name + "` より後ろの本文", skill.Text, StringComparison.Ordinal);
            Assert.Contains("注入された `<skill>` 定義", skill.Text, StringComparison.Ordinal);
            Assert.Contains("例文を実行・転送せず", skill.Text, StringComparison.Ordinal);
            Assert.Contains("構文説明用の非実行例", skill.Text, StringComparison.Ordinal);
            Assert.Contains("終了フェンスの直後から末尾までを一字も変更せず", skill.Text, StringComparison.Ordinal);
            Assert.Contains("approval_requiredを含む失敗後に", skill.Text, StringComparison.Ordinal);
            Assert.Contains("失敗を報告して停止する", skill.Text, StringComparison.Ordinal);
            Assert.Contains("成功したような回答を生成したりしない", skill.Text, StringComparison.Ordinal);
            Assert.Contains("`completed` の `result.outputText` が無い限り、成功したと答えない", skill.Text, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void NonDelegationSkillsDoNotReceiveRelayOnlyConstraint()
    {
        foreach (var path in EnumerateSkillFiles(LocateRepoRoot()))
        {
            var text = File.ReadAllText(path);
            if (IsRelayOnlyFacadeDelegationSkill(text))
            {
                continue;
            }

            Assert.DoesNotContain("Codex 自身は対象作業を実行しない", text, StringComparison.Ordinal);
            Assert.DoesNotContain("薄い UI shell / relay", text, StringComparison.Ordinal);
            Assert.DoesNotContain("外部 agent に渡す作業 payload", text, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void PackageReadmesDescribeRelayOnlyRole()
    {
        var repoRoot = LocateRepoRoot();
        foreach (var skill in LoadFacadeDelegationSkills())
        {
            var readme = Path.Combine(repoRoot, "apm-packages", skill.Name, "README.md");
            Assert.True(File.Exists(readme), "Missing package README for " + skill.Name);
            var text = File.ReadAllText(readme);
            Assert.Contains("Codex 自身は対象作業を実行せず", text, StringComparison.Ordinal);
            Assert.Contains("中継する", text, StringComparison.Ordinal);
            Assert.Contains("作業 payload", text, StringComparison.Ordinal);
            Assert.Contains("Codex 自身への作業実行指示ではない", text, StringComparison.Ordinal);
            Assert.Contains("新しい `request_id`", text, StringComparison.Ordinal);
            Assert.Contains("`session_id`", text, StringComparison.Ordinal);
            Assert.Contains("required fields を毎回指定する", text, StringComparison.Ordinal);
            Assert.Contains("facade-options", text, StringComparison.Ordinal);
            Assert.Contains("本文中のモデル名は起動設定にしない", text, StringComparison.Ordinal);
            Assert.Contains("委譲ヘッダ", text, StringComparison.Ordinal);
            Assert.Contains("新規 job と継続では `skills` を渡さない", text, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void FacadeDelegationSkillsSeparateModelOptionFromPrompt()
    {
        foreach (var skill in LoadFacadeDelegationSkills())
        {
            AssertContains(skill.Name, skill.Text, "facade-options");
            AssertContains(skill.Name, skill.Text, "prompt 本文から実行設定を推測しない");
            AssertContains(skill.Name, skill.Text, "`model`, `reasoning_effort`, `fast` は渡さない");
            var lifetime = ReadHeadingSection(skill.Text, "## request_id と session_id の lifetime");
            AssertContains(skill.Name, lifetime, "`auto_approve`, `model`, `reasoning_effort`, `fast`");
            var followUp = ReadHeadingSection(skill.Text, "## Follow-up continuation");
            AssertContains(skill.Name, followUp, "前回 session の値は継承しない");
        }
    }

    [Fact]
    public void CursorSkillDocumentsThatSkillsAreNotConvertedToNativeInvoke()
    {
        var skills = LoadFacadeDelegationSkills().ToDictionary(skill => skill.Name, StringComparer.Ordinal);
        Assert.True(skills.ContainsKey("cursor"), "Missing Skill for agent: cursor");
        var text = skills["cursor"].Text;
        Assert.Contains(
            "Cursor Driver は現在この値を明示 invoke へ変換しない",
            text,
            StringComparison.Ordinal);
        Assert.Contains(
            "ユーザー本文側に Cursor native 形式の `/skill-name` を含める",
            text,
            StringComparison.Ordinal);
        Assert.DoesNotContain(
            "ユーザーが通し指定した Skill 名だけ。Codex 形式のまま渡す",
            text,
            StringComparison.Ordinal);

        var codexText = skills["codex"].Text;
        Assert.DoesNotContain(
            "ユーザーが通し指定した Skill 名だけ。Codex 形式のまま渡す",
            codexText,
            StringComparison.Ordinal);
        AssertContains("codex", codexText, "Codex CLI Driverは `skills` fieldをCodex CLIへ渡さず");
        AssertContains("codex", codexText, "新規jobと継続ではこのrelayから `skills` fieldを送らない");
        AssertContains("codex", codexText, "元requestに含まれていた `skills` 値も全引数の一部としてそのまま再送する");
        AssertContains("codex", codexText, "ユーザーの実際の作業payloadにCodex CLIでの明示的なSkill invocationが含まれている必要がある");
        AssertContains("codex", codexText, "relayはそのinvocationを補足・書き換えない");

        foreach (var other in KnownFacadeDelegationSkillNames.Where(name => name is not "cursor" and not "codex"))
        {
            Assert.DoesNotContain(
                "ユーザーが通し指定した Skill 名だけ。Codex 形式のまま渡す",
                skills[other].Text,
                StringComparison.Ordinal);
            Assert.Contains(
                "新規 job と継続では `skills` を渡さない",
                skills[other].Text,
                StringComparison.Ordinal);
        }

        var readme = File.ReadAllText(Path.Combine(LocateRepoRoot(), "apm-packages", "cursor", "README.md"));
        Assert.Contains("明示 invoke へ変換しない", readme, StringComparison.Ordinal);
        Assert.Contains("/skill-name", readme, StringComparison.Ordinal);
    }

    [Fact]
    public void FacadeDelegationSkillsSeparateRequestIdAndSessionIdLifetimes()
    {
        foreach (var skill in LoadFacadeDelegationSkills())
        {
            foreach (var phrase in ForbiddenLegacyMultiTurnPhrases)
            {
                Assert.DoesNotContain(phrase, skill.Text, StringComparison.Ordinal);
            }

            var lifetime = ReadHeadingSection(skill.Text, "## request_id と session_id の lifetime");
            AssertContains(skill.Name, lifetime, "冪等キー");
            AssertContains(skill.Name, lifetime, "Codex thread");
            AssertContains(skill.Name, lifetime, "外部 agent session");
            AssertContains(skill.Name, lifetime, "再利用しない");
            AssertContains(skill.Name, lifetime, "Exact retry");
            Assert.DoesNotContain("この作業用の `request_id`", lifetime, StringComparison.Ordinal);

            var fullRequest = ReadHeadingSection(skill.Text, "## start_agent は毎回 full request を再構成する");
            AssertContains(skill.Name, fullRequest, "完全な RPC");
            AssertContains(skill.Name, fullRequest, "`request_id`");
            AssertContains(skill.Name, fullRequest, "`agent`");
            AssertContains(skill.Name, fullRequest, "`prompt`");
            AssertContains(skill.Name, fullRequest, "`working_directory`");
            AssertContains(skill.Name, fullRequest, "暗黙継承はしない");

            var preflight = ReadHeadingSection(skill.Text, "## start_agent 直前の preflight");
            AssertContains(skill.Name, preflight, "`start_agent` を呼ぶ前");
            AssertContains(skill.Name, preflight, "`working_directory`");
            AssertContains(skill.Name, preflight, "required field が欠けている場合は `start_agent` を呼ばず");

            var exactRetry = ReadHeadingSection(skill.Text, "## Exact retry");
            var followUp = ReadHeadingSection(skill.Text, "## Follow-up continuation");
            var exactRetryActions = ReadActionBlock(skill.Name, exactRetry, "Exact retry");
            var followUpActions = ReadActionBlock(skill.Name, followUp, "Follow-up continuation");

            AssertContains(skill.Name, exactRetryActions, "同じ `request_id`");
            AssertContains(skill.Name, exactRetryActions, "完全一致");
            Assert.DoesNotContain("新しい `request_id`", exactRetryActions, StringComparison.Ordinal);
            Assert.DoesNotContain("新しい `prompt`", exactRetryActions, StringComparison.Ordinal);

            AssertContains(skill.Name, followUpActions, "新しい `request_id`");
            AssertContains(skill.Name, followUpActions, "新しい `prompt`");
            AssertContains(skill.Name, followUpActions, "`agent`");
            AssertContains(skill.Name, followUpActions, "`working_directory`");
            AssertContains(skill.Name, followUpActions, "省略しない");
            AssertContains(skill.Name, followUpActions, "`sessionId`");
            AssertContains(skill.Name, followUpActions, "`session_id`");
            Assert.DoesNotContain("同じ `request_id`", followUpActions, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void RelayInvocationKeepsHeaderOptionsBodyAndDelegateSkillsApart()
    {
        // 親の委譲ヘッダを skills や prompt 先頭へ混ぜると、Driver が /name を足して再委譲になる。
        // 防止は Facade の個別禁止ではなく、relay 入力の領域分割である。
        foreach (var agent in KnownFacadeDelegationSkillNames)
        {
            var withOptions = "$" + agent + "\n"
                + "```facade-options\n"
                + "model: grok-4.7\n"
                + "reasoning_effort: high\n"
                + "```\n"
                + "\n"
                + "Implement issue #123.\n";
            var parsed = RelayInvocationParser.Parse(agent, withOptions);
            if (agent == "jules")
            {
                Assert.False(parsed.Succeeded, "jules accepted model and reasoning_effort");
            }
            else
            {
                Assert.True(parsed.Succeeded, agent + " options parse failed: " + parsed.Error);
                Assert.Equal(agent, parsed.Agent);
                Assert.Equal("grok-4.7", parsed.Model);
                Assert.Equal("high", parsed.ReasoningEffort);
                Assert.Null(parsed.Fast);
                Assert.Null(parsed.AutoApprove);
                Assert.Null(parsed.Skills);
                Assert.Equal("\nImplement issue #123.\n", parsed.Prompt);
                Assert.Contains("Implement issue #123.", parsed.Prompt, StringComparison.Ordinal);
                Assert.DoesNotContain("$" + agent, parsed.Prompt, StringComparison.Ordinal);
                Assert.DoesNotContain("facade-options", parsed.Prompt, StringComparison.Ordinal);
                Assert.False(parsed.Prompt.StartsWith("/" + agent, StringComparison.Ordinal));
            }

            var withoutOptions = "$" + agent + "\n\nImplement issue #123.\n";
            var plain = RelayInvocationParser.Parse(agent, withoutOptions);
            Assert.True(plain.Succeeded, agent + " plain parse failed: " + plain.Error);
            Assert.Null(plain.Model);
            Assert.Null(plain.ReasoningEffort);
            Assert.Null(plain.Fast);
            Assert.Null(plain.Skills);
            Assert.Equal("\nImplement issue #123.\n", plain.Prompt);
            Assert.False(plain.Prompt.StartsWith("/" + agent, StringComparison.Ordinal));

            var sameLine = "$" + agent + " Implement issue #123.";
            var inline = RelayInvocationParser.Parse(agent, sameLine);
            Assert.True(inline.Succeeded, agent + " inline parse failed: " + inline.Error);
            Assert.Equal("Implement issue #123.", inline.Prompt);
            Assert.Null(inline.Skills);

            var mentionedSkill = "$" + agent + "\n\nUse the /review skill.\n";
            var mentioned = RelayInvocationParser.Parse(agent, mentionedSkill);
            Assert.True(mentioned.Succeeded, agent + " mentioned-skill parse failed: " + mentioned.Error);
            Assert.Null(mentioned.Skills);
            Assert.Equal("\nUse the /review skill.\n", mentioned.Prompt);
            Assert.False(mentioned.Prompt.StartsWith("/" + agent, StringComparison.Ordinal));

            var skillsKey = "$" + agent + "\n```facade-options\nskills: review\n```\n\nImplement issue #123.\n";
            var rejected = RelayInvocationParser.Parse(agent, skillsKey);
            Assert.False(rejected.Succeeded, agent + " accepted a skills key");
        }

        var grokMessage = "$grok-build\n```facade-options\nmodel: grok-4.7\nreasoning_effort: high\n```\n\nImplement issue #123.\n";
        var grok = RelayInvocationParser.Parse("grok-build", grokMessage);
        var grokDelivered = GrokBuildDriver.ApplyGrokSkills(grok.Prompt, grok.Skills);
        Assert.Equal(grok.Prompt, grokDelivered);
        Assert.False(grokDelivered.StartsWith("/grok-build", StringComparison.Ordinal));
        var grokIfRoutingSkillWerePassed = GrokBuildDriver.ApplyGrokSkills(grok.Prompt, ["grok-build"]);
        Assert.StartsWith("/grok-build\n", grokIfRoutingSkillWerePassed, StringComparison.Ordinal);

        var copilotMessage = "$github-copilot\n```facade-options\nmodel: grok-4.7\nreasoning_effort: high\n```\n\nImplement issue #123.\n";
        var copilot = RelayInvocationParser.Parse("github-copilot", copilotMessage);
        var copilotDelivered = GitHubCopilotDriver.ApplyCopilotSkills(copilot.Prompt, copilot.Skills);
        Assert.Equal(copilot.Prompt, copilotDelivered);
        Assert.DoesNotContain("Use the /github-copilot skill.", copilotDelivered, StringComparison.Ordinal);

        var grokFast = RelayInvocationParser.Parse(
            "grok-build",
            "$grok-build\n```facade-options\nmodel: grok-4.7\nfast: false\n```\n\nImplement issue #123.\n");
        Assert.False(grokFast.Succeeded);
        var copilotFast = RelayInvocationParser.Parse(
            "github-copilot",
            "$github-copilot\n```facade-options\nmodel: gpt-5\nfast: true\n```\n\nImplement issue #123.\n");
        Assert.False(copilotFast.Succeeded);

        var cursorFast = RelayInvocationParser.Parse(
            "cursor",
            "$cursor\n```facade-options\nmodel: composer-2.5\nfast: false\n```\n\nImplement issue #123.\n");
        Assert.True(cursorFast.Succeeded, cursorFast.Error);
        Assert.Equal("composer-2.5", cursorFast.Model);
        Assert.True(cursorFast.Fast == false);
        Assert.Null(cursorFast.Skills);
        Assert.Equal("\nImplement issue #123.\n", cursorFast.Prompt);

        var cursorEffortWithoutModel = RelayInvocationParser.Parse(
            "cursor",
            "$cursor\n```facade-options\nreasoning_effort: high\n```\n\nImplement issue #123.\n");
        Assert.False(cursorEffortWithoutModel.Succeeded);

        var unclosed = RelayInvocationParser.Parse(
            "codex",
            "$codex\n```facade-options\nmodel: gpt-6-luna\nImplement issue #123.\n");
        Assert.False(unclosed.Succeeded);

        var duplicate = RelayInvocationParser.Parse(
            "codex",
            "$codex\n```facade-options\nmodel: gpt-6-luna\nmodel: gpt-6-sol\n```\n\nImplement issue #123.\n");
        Assert.False(duplicate.Succeeded);
    }

    [Fact]
    public void RelayInvocationAcceptsPlanPresenceFlag()
    {
        var plan = RelayInvocationParser.Parse(
            "grok-build",
            "$grok-build\n```facade-options\nplan\n```\n\nWrite a plan.\n");
        Assert.True(plan.Succeeded, plan.Error);
        Assert.Equal("plan", plan.RunMode);
        Assert.Null(plan.Fast);
        Assert.Equal("\nWrite a plan.\n", plan.Prompt);

        var planAndFast = RelayInvocationParser.Parse(
            "grok-build",
            "$grok-build\n```facade-options\nplan, fast\n```\n\nWrite a plan.\n");
        Assert.False(planAndFast.Succeeded);

        var fastFlag = RelayInvocationParser.Parse(
            "cursor",
            "$cursor\n```facade-options\nmodel: composer-2.5\nfast\n```\n\nWrite a plan.\n");
        Assert.True(fastFlag.Succeeded, fastFlag.Error);
        Assert.True(fastFlag.Fast == true);
        Assert.Null(fastFlag.RunMode);

        var cursorPlan = RelayInvocationParser.Parse(
            "cursor",
            "$cursor\n```facade-options\nplan\n```\n\nWrite a plan.\n");
        Assert.False(cursorPlan.Succeeded);

        var copilotPlan = RelayInvocationParser.Parse(
            "github-copilot",
            "$github-copilot\n```facade-options\nplan\n```\n\nWrite a plan.\n");
        Assert.False(copilotPlan.Succeeded);

        var codexPlan = RelayInvocationParser.Parse(
            "codex",
            "$codex\n```facade-options\nplan\n```\n\nWrite a plan.\n");
        Assert.False(codexPlan.Succeeded);

        var grokFastFlag = RelayInvocationParser.Parse(
            "grok-build",
            "$grok-build\n```facade-options\nfast\n```\n\nWrite a plan.\n");
        Assert.False(grokFastFlag.Succeeded);

        var unknown = RelayInvocationParser.Parse(
            "grok-build",
            "$grok-build\n```facade-options\nPlan\n```\n\nWrite a plan.\n");
        Assert.False(unknown.Succeeded);

        var duplicatePlan = RelayInvocationParser.Parse(
            "grok-build",
            "$grok-build\n```facade-options\nplan,plan\n```\n\nWrite a plan.\n");
        Assert.False(duplicatePlan.Succeeded);

        var planKey = RelayInvocationParser.Parse(
            "grok-build",
            "$grok-build\n```facade-options\nplan: true\n```\n\nWrite a plan.\n");
        Assert.False(planKey.Succeeded);

        var mixed = RelayInvocationParser.Parse(
            "grok-build",
            "$grok-build\n```facade-options\nmodel: grok-4.7\nplan\n```\n\nWrite a plan.\n");
        Assert.True(mixed.Succeeded, mixed.Error);
        Assert.Equal("grok-4.7", mixed.Model);
        Assert.Equal("plan", mixed.RunMode);
        Assert.Null(mixed.Fast);
    }

    [Fact]
    public void RelayInvocationAcceptsExplicitAutoApproveBoolean()
    {
        // auto_approve は presence flag にしない。未指定は渡さず、true/false だけを明示 boolean にする。
        var omitted = RelayInvocationParser.Parse(
            "cursor",
            "$cursor\n```facade-options\nmodel: composer-2.5\n```\n\nImplement issue #123.\n");
        Assert.True(omitted.Succeeded, omitted.Error);
        Assert.Null(omitted.AutoApprove);

        var cursorFalse = RelayInvocationParser.Parse(
            "cursor",
            "$cursor\n```facade-options\nmodel: composer-2.5\nauto_approve: false\n```\n\nImplement issue #123.\n");
        Assert.True(cursorFalse.Succeeded, cursorFalse.Error);
        Assert.False(cursorFalse.AutoApprove == true);
        Assert.True(cursorFalse.AutoApprove == false);

        var flag = RelayInvocationParser.Parse(
            "grok-build",
            "$grok-build\n```facade-options\nauto_approve\n```\n\nImplement issue #123.\n");
        Assert.False(flag.Succeeded);

        var invalid = RelayInvocationParser.Parse(
            "codex",
            "$codex\n```facade-options\nauto_approve: yes\n```\n\nImplement issue #123.\n");
        Assert.False(invalid.Succeeded);

        var duplicate = RelayInvocationParser.Parse(
            "codex",
            "$codex\n```facade-options\nauto_approve: true\nauto_approve: false\n```\n\nImplement issue #123.\n");
        Assert.False(duplicate.Succeeded);
    }

    [Fact]
    public void AntigravityRelayMapsOptionsAndKeepsSoftDenyVisible()
    {
        var parsed = RelayInvocationParser.Parse(
            "antigravity",
            "$antigravity\n```facade-options\nmodel: gemini-4-argon-high\nreasoning_effort: low\nauto_approve: false\n```\n\nImplement issue #123.\n");
        Assert.True(parsed.Succeeded, parsed.Error);
        Assert.Equal("antigravity", parsed.Agent);
        Assert.Equal("gemini-4-argon-high", parsed.Model);
        Assert.Equal("low", parsed.ReasoningEffort);
        Assert.True(parsed.AutoApprove == false);
        Assert.Null(parsed.Fast);
        Assert.Null(parsed.RunMode);
        Assert.Null(parsed.Skills);
        Assert.Equal("\nImplement issue #123.\n", parsed.Prompt);

        var effortWithoutModel = RelayInvocationParser.Parse(
            "antigravity",
            "$antigravity\n```facade-options\nreasoning_effort: high\n```\n\nImplement issue #123.\n");
        Assert.True(effortWithoutModel.Succeeded, effortWithoutModel.Error);
        Assert.Equal("high", effortWithoutModel.ReasoningEffort);
        Assert.Null(effortWithoutModel.Model);

        Assert.False(RelayInvocationParser.Parse(
            "antigravity",
            "$antigravity\n```facade-options\nfast: true\n```\n\nImplement issue #123.\n").Succeeded);
        Assert.False(RelayInvocationParser.Parse(
            "antigravity",
            "$antigravity\n```facade-options\nfast: false\n```\n\nImplement issue #123.\n").Succeeded);
        Assert.False(RelayInvocationParser.Parse(
            "antigravity",
            "$antigravity\n```facade-options\nfast\n```\n\nImplement issue #123.\n").Succeeded);
        var plan = RelayInvocationParser.Parse(
            "antigravity",
            "$antigravity\n```facade-options\nplan\nmodel: gemini-4-argon-high\nreasoning_effort: high\nauto_approve: false\n```\n\nImplement issue #123.\n");
        Assert.True(plan.Succeeded, plan.Error);
        Assert.Equal("plan", plan.RunMode);
        Assert.Equal("gemini-4-argon-high", plan.Model);
        Assert.Equal("high", plan.ReasoningEffort);
        Assert.True(plan.AutoApprove == false);
        Assert.Equal("\nImplement issue #123.\n", plan.Prompt);
        Assert.False(RelayInvocationParser.Parse(
            "antigravity",
            "$antigravity\n```facade-options\nplan: true\n```\n\nImplement issue #123.\n").Succeeded);
        Assert.False(RelayInvocationParser.Parse(
            "antigravity",
            "$antigravity\n```facade-options\nskills: review\n```\n\nImplement issue #123.\n").Succeeded);

        var text = LoadFacadeDelegationSkills().Single(skill => skill.Name == "antigravity").Text;
        Assert.Contains("permission_soft_denied", text, StringComparison.Ordinal);
        Assert.Contains("完全成功と言い換えない", text, StringComparison.Ordinal);
        Assert.Contains("黙って省略せず", text, StringComparison.Ordinal);
        Assert.Contains("Antigravity conversation", text, StringComparison.Ordinal);
        Assert.Contains("同じ Codex thread だからという理由では渡さない", text, StringComparison.Ordinal);
        Assert.Contains("--model", text, StringComparison.Ordinal);
        Assert.Contains("--effort", text, StringComparison.Ordinal);
        Assert.Contains("`plan` フラグがあるときだけ `run_mode` に `plan` を渡す", text, StringComparison.Ordinal);
        Assert.Contains("無いときは `run_mode` を渡さない", text, StringComparison.Ordinal);
        Assert.Contains("`outputKind` が `plan`", text, StringComparison.Ordinal);
        Assert.Contains("`planPath` は付かない", text, StringComparison.Ordinal);
        Assert.DoesNotContain("`plan` も非対応", text, StringComparison.Ordinal);
        Assert.Contains("WAITING", text, StringComparison.Ordinal);
        Assert.Contains("RUNNING", text, StringComparison.Ordinal);
        var followUp = ReadHeadingSection(text, "## Follow-up continuation");
        Assert.Contains("同じ Antigravity conversation", followUp, StringComparison.Ordinal);
        Assert.Contains("同じ Codex thread だけではこの節を適用しない", followUp, StringComparison.Ordinal);
    }

    [Fact]
    public void JulesRelayKeepsWaitingInputAndRejectsUnsupportedOptions()
    {
        var fresh = RelayInvocationParser.Parse("jules", "$jules\n\nImplement issue #123.\n");
        Assert.True(fresh.Succeeded, fresh.Error);
        Assert.Null(fresh.Model);
        Assert.Null(fresh.ReasoningEffort);
        Assert.Null(fresh.Fast);
        Assert.Null(fresh.AutoApprove);
        Assert.Null(fresh.RunMode);
        Assert.Null(fresh.Skills);

        var explicitTrue = RelayInvocationParser.Parse(
            "jules",
            "$jules\n```facade-options\nauto_approve: true\n```\n\nImplement issue #123.\n");
        Assert.True(explicitTrue.Succeeded, explicitTrue.Error);
        Assert.True(explicitTrue.AutoApprove == true);

        Assert.False(RelayInvocationParser.Parse(
            "jules",
            "$jules\n```facade-options\nmodel: gemini-4-argon-high\n```\n\nImplement issue #123.\n").Succeeded);
        Assert.False(RelayInvocationParser.Parse(
            "jules",
            "$jules\n```facade-options\nreasoning_effort: high\n```\n\nImplement issue #123.\n").Succeeded);
        Assert.False(RelayInvocationParser.Parse(
            "jules",
            "$jules\n```facade-options\nfast: false\n```\n\nImplement issue #123.\n").Succeeded);
        Assert.False(RelayInvocationParser.Parse(
            "jules",
            "$jules\n```facade-options\nplan\n```\n\nImplement issue #123.\n").Succeeded);
        Assert.False(RelayInvocationParser.Parse(
            "jules",
            "$jules\n```facade-options\nskills: review\n```\n\nImplement issue #123.\n").Succeeded);
        Assert.False(RelayInvocationParser.Parse(
            "jules",
            "$jules\n```facade-options\nauto_approve: false\n```\n\nImplement issue #123.\n").Succeeded);

        var text = LoadFacadeDelegationSkills().Single(skill => skill.Name == "jules").Text;
        Assert.Contains("新規 Jules session では `session_id` を渡さない", text, StringComparison.Ordinal);
        Assert.Contains("waiting_for_input", text, StringComparison.Ordinal);
        Assert.Contains("タスク完了ではない", text, StringComparison.Ordinal);
        Assert.Contains("`completed` と誤認しない", text, StringComparison.Ordinal);
        Assert.Contains("submission_unknown", text, StringComparison.Ordinal);
        Assert.Contains("再送しない", text, StringComparison.Ordinal);
        Assert.Contains("communication_error", text, StringComparison.Ordinal);
        Assert.Contains("session-level lock", text, StringComparison.Ordinal);
        Assert.Contains("unsupported", text, StringComparison.Ordinal);
        Assert.Contains("cancelled になったと報告しない", text, StringComparison.Ordinal);
        Assert.Contains("自動適用しない", text, StringComparison.Ordinal);
        Assert.Contains("最後の patch だけを全成果とは扱わない", text, StringComparison.Ordinal);
        Assert.Contains("単発 CLI", text, StringComparison.Ordinal);
        Assert.Contains("commit、push、fetch、rebase、checkout", text, StringComparison.Ordinal);
        Assert.Contains("質問への回答を作らない", text, StringComparison.Ordinal);
        Assert.Contains("`waiting_for_input` / `AWAITING_USER_FEEDBACK` への回答のときだけ", text, StringComparison.Ordinal);
        Assert.Contains("完了後の新しい依頼は新規 Jules session", text, StringComparison.Ordinal);
        Assert.Contains("完了済み Jules session の明示継続は現在の Facade では unsupported", text, StringComparison.Ordinal);
        Assert.DoesNotContain("完了済み Jules session への明示的な継続", text, StringComparison.Ordinal);
        Assert.DoesNotContain("同じ Jules session の継続を明示したとき", text, StringComparison.Ordinal);
        Assert.DoesNotContain("回答または明示継続", text, StringComparison.Ordinal);
        var followUpSection = ReadHeadingSection(text, "## Follow-up continuation");
        Assert.Contains("`waiting_for_input` / `AWAITING_USER_FEEDBACK` に対するユーザーの回答だけ", followUpSection, StringComparison.Ordinal);
        Assert.DoesNotContain("完了済み Jules session への明示的な継続", followUpSection, StringComparison.Ordinal);
        var readme = File.ReadAllText(Path.Combine(LocateRepoRoot(), "apm-packages", "jules", "README.md"));
        Assert.Contains("`waiting_for_input` への回答のときだけ", readme, StringComparison.Ordinal);
        Assert.Contains("完了済み Jules session の明示継続は現在の Facade では unsupported", readme, StringComparison.Ordinal);
        Assert.DoesNotContain("同じ Jules session の明示継続のときだけ", readme, StringComparison.Ordinal);
        var followUp = ReadActionBlock(
            "jules",
            ReadHeadingSection(text, "## Follow-up continuation"),
            "Follow-up continuation");
        Assert.Contains("新しい `request_id`", followUp, StringComparison.Ordinal);
        Assert.Contains("`sessionId`", followUp, StringComparison.Ordinal);
        Assert.Contains("`session_id`", followUp, StringComparison.Ordinal);
        Assert.DoesNotContain("同じ `request_id`", followUp, StringComparison.Ordinal);
    }

    [Fact]
    public void ExternalAgentOrchestrationNamesAntigravityAndJulesLifecycles()
    {
        var path = EnumerateSkillFiles(LocateRepoRoot())
            .Single(path => path.Contains("external-agent-orchestration", StringComparison.Ordinal));
        var text = File.ReadAllText(path);
        Assert.Contains("`antigravity`", text, StringComparison.Ordinal);
        Assert.Contains("`jules`", text, StringComparison.Ordinal);
        Assert.Contains("waiting_for_input", text, StringComparison.Ordinal);
        Assert.Contains("task 完了ではない", text, StringComparison.Ordinal);
        Assert.Contains("submission_unknown", text, StringComparison.Ordinal);
        Assert.Contains("再送しない", text, StringComparison.Ordinal);
        Assert.Contains("permission_soft_denied", text, StringComparison.Ordinal);
        Assert.Contains("unsupported", text, StringComparison.Ordinal);
        Assert.Contains("cancelled になったと報告しない", text, StringComparison.Ordinal);
        Assert.False(IsRelayOnlyFacadeDelegationSkill(text));
    }

    [Fact]
    public void LocalRelaySkillsExposeRecoverySessionContinuationAndExcludeJules()
    {
        var skills = LoadFacadeDelegationSkills().ToDictionary(skill => skill.Name, StringComparer.Ordinal);
        string[] localAgents = ["antigravity", "codex", "cursor", "github-copilot", "grok-build"];

        foreach (var agent in localAgents)
        {
            Assert.True(skills.ContainsKey(agent), "Missing Skill for local agent: " + agent);
            var text = skills[agent].Text;
            var followUp = ReadHeadingSection(text, "## Follow-up continuation");
            AssertContains(agent, followUp, "recovery.status == \"bound\"");
            AssertContains(agent, followUp, "recovery.sessionId");
            AssertContains(agent, followUp, "新しい `request_id`");

            var doNot = ReadHeadingSection(text, "## Codex が行ってはならない処理");
            AssertContains(agent, doNot, "recovery.status == \"unavailable\"");

            var relay = ReadHeadingSection(text, "## 外部 agent 結果の中継");
            AssertContains(agent, relay, "recovery.status == \"bound\"");
            AssertContains(agent, relay, "recovery.sessionId");
            AssertContains(agent, relay, "recovery.status == \"unavailable\"");

            var readme = File.ReadAllText(Path.Combine(LocateRepoRoot(), "apm-packages", agent, "README.md"));
            Assert.Contains("recovery.status == \"bound\"", readme, StringComparison.Ordinal);
            Assert.Contains("recovery.sessionId", readme, StringComparison.Ordinal);
        }

        // Jules は local CLI session recovery 共通化の対象外のため、local 用 recovery 案内を含めない。
        var julesText = skills["jules"].Text;
        Assert.DoesNotContain("recovery.sessionId", julesText, StringComparison.Ordinal);

        var orchestrationPath = EnumerateSkillFiles(LocateRepoRoot())
            .Single(path => path.Contains("external-agent-orchestration", StringComparison.Ordinal));
        var orchestration = File.ReadAllText(orchestrationPath);
        Assert.Contains("recovery.status == \"bound\"", orchestration, StringComparison.Ordinal);
        Assert.Contains("recovery.sessionId", orchestration, StringComparison.Ordinal);
    }

    private static void AssertContains(string skillName, string text, string phrase)
    {
        Assert.True(
            text.Contains(phrase, StringComparison.Ordinal),
            skillName + " is missing phrase in scoped section: " + phrase);
    }

    private static string ReadHeadingSection(string text, string heading)
    {
        var start = text.IndexOf(heading, StringComparison.Ordinal);
        Assert.True(start >= 0, "Missing heading: " + heading);
        var contentStart = start + heading.Length;
        var next = text.IndexOf("\n## ", contentStart, StringComparison.Ordinal);
        return next < 0 ? text[contentStart..] : text[contentStart..next];
    }

    private static string ReadActionBlock(string skillName, string section, string flowName)
    {
        const string marker = "動作:";
        var start = section.IndexOf(marker, StringComparison.Ordinal);
        Assert.True(start >= 0, skillName + " is missing 動作: in " + flowName);
        var rest = section[(start + marker.Length)..];
        using var reader = new StringReader(rest);
        var bullets = new StringBuilder();
        var seenBullet = false;
        while (reader.ReadLine() is { } line)
        {
            var trimmed = line.TrimStart();
            if (trimmed.Length == 0)
            {
                if (seenBullet)
                {
                    break;
                }

                continue;
            }

            if (trimmed.StartsWith("- ", StringComparison.Ordinal))
            {
                seenBullet = true;
                bullets.AppendLine(trimmed);
                continue;
            }

            if (seenBullet)
            {
                break;
            }
        }

        var block = bullets.ToString();
        Assert.False(string.IsNullOrWhiteSpace(block), skillName + " has empty 動作 list in " + flowName);
        return block;
    }

    private static List<FacadeDelegationSkillFile> LoadFacadeDelegationSkills()
    {
        var skills = new List<FacadeDelegationSkillFile>();
        foreach (var path in EnumerateSkillFiles(LocateRepoRoot()))
        {
            var text = File.ReadAllText(path);
            if (!IsRelayOnlyFacadeDelegationSkill(text))
            {
                continue;
            }

            skills.Add(ParseSkill(path, text));
        }

        return skills;
    }

    private static bool IsRelayOnlyFacadeDelegationSkill(string text)
    {
        return text.Contains("Codex 自身は対象作業を実行しない。", StringComparison.Ordinal)
            && text.Contains("薄い UI shell / relay", StringComparison.Ordinal)
            && text.Contains("外部 agent に渡す作業 payload", StringComparison.Ordinal);
    }

    private static FacadeDelegationSkillFile ParseSkill(string path, string text)
    {
        var frontmatterEnd = text.IndexOf("\n---", StringComparison.Ordinal);
        Assert.True(frontmatterEnd >= 0, "Skill is missing YAML frontmatter: " + path);
        var frontmatter = text[..frontmatterEnd];
        var name = ReadFrontmatterValue(frontmatter, "name");
        var description = ReadFrontmatterValue(frontmatter, "description");
        Assert.False(string.IsNullOrWhiteSpace(name), "Skill name is missing: " + path);
        Assert.False(string.IsNullOrWhiteSpace(description), "Skill description is missing: " + path);
        return new FacadeDelegationSkillFile(path, name, description, text);
    }

    private static string ReadFrontmatterValue(string frontmatter, string key)
    {
        var prefix = key + ":";
        using var reader = new StringReader(frontmatter);
        while (reader.ReadLine() is { } line)
        {
            if (line.StartsWith(prefix, StringComparison.Ordinal))
            {
                return line[prefix.Length..].Trim();
            }
        }

        return "";
    }

    private static IEnumerable<string> EnumerateSkillFiles(string repoRoot)
    {
        var packagesRoot = Path.Combine(repoRoot, "apm-packages");
        if (Directory.Exists(packagesRoot))
        {
            foreach (var packageDir in Directory.EnumerateDirectories(packagesRoot))
            {
                var nestedSkills = Path.Combine(packageDir, ".apm", "skills");
                if (!Directory.Exists(nestedSkills))
                {
                    continue;
                }

                foreach (var file in Directory.EnumerateFiles(nestedSkills, "SKILL.md", SearchOption.AllDirectories))
                {
                    yield return file;
                }
            }
        }

        var localSkills = Path.Combine(repoRoot, ".agents", "skills");
        if (!Directory.Exists(localSkills))
        {
            yield break;
        }

        foreach (var file in Directory.EnumerateFiles(localSkills, "SKILL.md", SearchOption.AllDirectories))
        {
            yield return file;
        }
    }

    private static string LocateRepoRoot([CallerFilePath] string? callerFile = null)
    {
        var seeds = new List<string> { Directory.GetCurrentDirectory() };
        if (!string.IsNullOrEmpty(callerFile))
        {
            var testsDir = Path.GetDirectoryName(callerFile);
            if (!string.IsNullOrEmpty(testsDir))
            {
                seeds.Add(Path.GetFullPath(Path.Combine(testsDir, "..")));
            }
        }

        foreach (var seed in seeds)
        {
            for (var dir = new DirectoryInfo(seed); dir is not null; dir = dir.Parent)
            {
                if (Directory.Exists(Path.Combine(dir.FullName, "apm-packages"))
                    && File.Exists(Path.Combine(dir.FullName, "README.md")))
                {
                    return dir.FullName;
                }
            }
        }

        throw new InvalidOperationException(
            "Could not locate the repository root from " + Directory.GetCurrentDirectory() + ".");
    }

    private sealed record FacadeDelegationSkillFile(string Path, string Name, string Description, string Text);

    /// <summary>
    /// relay SKILL の入力領域を実行可能な仕様として分ける。
    /// Facade 本体の特別扱いではなく、親が SKILL の契約どおりに start_agent 引数を作った結果を表す。
    /// </summary>
    private static class RelayInvocationParser
    {
        internal static RelayInvocation Parse(string agent, string message)
        {
            if (!TrySkipBlankLines(message, 0, out var headerIndex))
            {
                return RelayInvocation.Fail(agent, "Delegation header is missing.");
            }

            var header = "$" + agent;
            if (headerIndex + header.Length > message.Length
                || !message.AsSpan(headerIndex, header.Length).SequenceEqual(header))
            {
                return RelayInvocation.Fail(agent, "Delegation header is missing.");
            }

            var afterHeader = headerIndex + header.Length;
            if (afterHeader >= message.Length)
            {
                return RelayInvocation.Fail(agent, "Delegated body is empty.");
            }

            int candidateIndex;
            if (message[afterHeader] == ' ')
            {
                candidateIndex = afterHeader + 1;
            }
            else if (message[afterHeader] == '\n')
            {
                candidateIndex = afterHeader + 1;
            }
            else if (message[afterHeader] == '\r'
                && afterHeader + 1 < message.Length
                && message[afterHeader + 1] == '\n')
            {
                candidateIndex = afterHeader + 2;
            }
            else
            {
                return RelayInvocation.Fail(agent, "Delegation header is not separated from the body.");
            }

            var candidate = message[candidateIndex..];
            if (!TryReadOptions(candidate, out var prompt, out var model, out var reasoningEffort, out var fast, out var runMode, out var autoApprove, out var error))
            {
                return RelayInvocation.Fail(agent, error ?? "Facade options are invalid.");
            }

            if (string.IsNullOrWhiteSpace(prompt))
            {
                return RelayInvocation.Fail(agent, "Delegated body is empty.");
            }

            if ((agent is "grok-build" or "github-copilot" or "antigravity" or "jules") && fast is not null)
            {
                return RelayInvocation.Fail(agent, "Independent fast is not supported.");
            }

            if (agent == "cursor"
                && (reasoningEffort is not null || fast is not null)
                && string.IsNullOrWhiteSpace(model))
            {
                return RelayInvocation.Fail(agent, "Cursor requires model when reasoning_effort or fast is set.");
            }

            if (string.Equals(runMode, "plan", StringComparison.Ordinal) && agent is not "grok-build" and not "antigravity")
            {
                return RelayInvocation.Fail(agent, "Plan-only run_mode is not supported.");
            }

            if (agent == "jules")
            {
                if (!string.IsNullOrWhiteSpace(model))
                {
                    return RelayInvocation.Fail(agent, "Jules does not support an explicit model.");
                }

                if (reasoningEffort is not null)
                {
                    return RelayInvocation.Fail(agent, "Jules does not support reasoning_effort.");
                }

                if (autoApprove == false)
                {
                    return RelayInvocation.Fail(agent, "Jules does not support auto_approve=false.");
                }
            }

            return new RelayInvocation(
                agent,
                prompt,
                model,
                reasoningEffort,
                fast,
                Skills: null,
                Error: null,
                RunMode: runMode,
                AutoApprove: autoApprove);
        }

        private static bool TryReadOptions(
            string candidate,
            out string prompt,
            out string? model,
            out string? reasoningEffort,
            out bool? fast,
            out string? runMode,
            out bool? autoApprove,
            out string? error)
        {
            prompt = candidate;
            model = null;
            reasoningEffort = null;
            fast = null;
            runMode = null;
            autoApprove = null;
            error = null;

            if (!TrySkipBlankLines(candidate, 0, out var contentIndex))
            {
                return true;
            }

            if (!TryReadLine(candidate, contentIndex, out var firstLine, out var nextIndex)
                || firstLine != "```facade-options")
            {
                return true;
            }

            var seenModel = false;
            var seenEffort = false;
            var seenFast = false;
            var seenPlan = false;
            var seenAutoApprove = false;
            while (TryReadLine(candidate, nextIndex, out var line, out var lineEnd))
            {
                nextIndex = lineEnd;
                if (line == "```")
                {
                    prompt = candidate[nextIndex..];
                    return true;
                }

                var colon = line.IndexOf(':');
                if (colon < 0)
                {
                    if (!TryReadPresenceFlags(line, ref seenPlan, ref seenFast, ref runMode, ref fast, out error))
                    {
                        return false;
                    }

                    continue;
                }

                if (colon == 0)
                {
                    error = "Facade option line is invalid.";
                    return false;
                }

                var key = line[..colon];
                var value = line[(colon + 1)..].Trim();
                if (value.Length == 0)
                {
                    error = "Facade option value is empty.";
                    return false;
                }

                switch (key)
                {
                    case "model":
                        if (seenModel)
                        {
                            error = "Facade option model is duplicated.";
                            return false;
                        }

                        seenModel = true;
                        model = value;
                        break;
                    case "reasoning_effort":
                        if (seenEffort)
                        {
                            error = "Facade option reasoning_effort is duplicated.";
                            return false;
                        }

                        seenEffort = true;
                        reasoningEffort = value;
                        break;
                    case "fast":
                        if (seenFast)
                        {
                            error = "Facade option fast is duplicated.";
                            return false;
                        }

                        if (value is not ("true" or "false"))
                        {
                            error = "Facade option fast is invalid.";
                            return false;
                        }

                        seenFast = true;
                        fast = value == "true";
                        break;
                    case "auto_approve":
                        if (seenAutoApprove)
                        {
                            error = "Facade option auto_approve is duplicated.";
                            return false;
                        }

                        if (value is not ("true" or "false"))
                        {
                            error = "Facade option auto_approve is invalid.";
                            return false;
                        }

                        seenAutoApprove = true;
                        autoApprove = value == "true";
                        break;
                    default:
                        error = "Facade option key is unknown.";
                        return false;
                }
            }

            error = "Facade options fence is not closed.";
            return false;
        }

        private static bool TryReadPresenceFlags(
            string line,
            ref bool seenPlan,
            ref bool seenFast,
            ref string? runMode,
            ref bool? fast,
            out string? error)
        {
            var tokens = line.Split(',');
            if (tokens.Length == 0)
            {
                error = "Facade option flag is empty.";
                return false;
            }

            foreach (var raw in tokens)
            {
                var token = raw.Trim();
                if (token.Length == 0)
                {
                    error = "Facade option flag is empty.";
                    return false;
                }

                switch (token)
                {
                    case "plan":
                        if (seenPlan)
                        {
                            error = "Facade option plan is duplicated.";
                            return false;
                        }

                        seenPlan = true;
                        runMode = "plan";
                        break;
                    case "fast":
                        if (seenFast)
                        {
                            error = "Facade option fast is duplicated.";
                            return false;
                        }

                        seenFast = true;
                        fast = true;
                        break;
                    default:
                        error = "Facade option key is unknown.";
                        return false;
                }
            }

            error = null;
            return true;
        }

        private static bool TrySkipBlankLines(string text, int index, out int contentIndex)
        {
            contentIndex = index;
            while (TryReadLine(text, contentIndex, out var line, out var next))
            {
                if (line.Length != 0)
                {
                    return true;
                }

                if (next == contentIndex)
                {
                    return false;
                }

                contentIndex = next;
            }

            return false;
        }

        private static bool TryReadLine(string text, int index, out string line, out int nextIndex)
        {
            if (index >= text.Length)
            {
                line = string.Empty;
                nextIndex = index;
                return false;
            }

            var newline = text.IndexOf('\n', index);
            if (newline < 0)
            {
                line = text[index..].TrimEnd('\r');
                nextIndex = text.Length;
                return true;
            }

            var raw = text[index..newline];
            if (raw.EndsWith('\r'))
            {
                raw = raw[..^1];
            }

            line = raw;
            nextIndex = newline + 1;
            return true;
        }
    }

    private sealed record RelayInvocation(
        string Agent,
        string Prompt,
        string? Model,
        string? ReasoningEffort,
        bool? Fast,
        IReadOnlyList<string>? Skills,
        string? Error,
        string? RunMode = null,
        bool? AutoApprove = null)
    {
        internal bool Succeeded => Error is null;

        internal static RelayInvocation Fail(string agent, string error)
        {
            return new RelayInvocation(agent, string.Empty, null, null, null, null, error);
        }
    }
}

public class ProcessRunnerTests
{
    [Fact]
    public async Task CapturesDotnetVersionWithoutChangingOs()
    {
        var runner = new ProcessRunner();
        var result = await runner.RunAsync(
            new ProcessRunRequest("dotnet", ["--version"], Directory.GetCurrentDirectory()),
            CancellationToken.None);
        Assert.Equal(0, result.ExitCode);
        Assert.False(string.IsNullOrWhiteSpace(result.StandardOutput));
    }

    [Fact]
    public async Task JobGuardFailureKillsStartedProcess()
    {
        var guard = new ThrowingProcessJobGuard();
        var runner = new ProcessRunner(guard);
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => runner.RunAsync(
            new ProcessRunRequest("dotnet", ["--version"], Directory.GetCurrentDirectory()),
            CancellationToken.None));
        Assert.Contains("job assign failed", ex.Message, StringComparison.Ordinal);
        Assert.True(guard.AssignCount >= 1);
        Assert.True(guard.ProcessId > 0);
        Assert.True(ProcessHasExited(guard.ProcessId));
    }

    [Fact]
    public async Task ReportsResolvedLaunchPath()
    {
        ProcessLaunchInfo? launch = null;
        var runner = new ProcessRunner();
        var result = await runner.RunAsync(
            new ProcessRunRequest(
                "dotnet",
                ["--version"],
                Directory.GetCurrentDirectory(),
                OnLaunchResolved: info => launch = info),
            CancellationToken.None);
        Assert.Equal(0, result.ExitCode);
        Assert.NotNull(launch);
        Assert.True(Path.IsPathRooted(launch!.ResolvedExecutable));
        Assert.Contains("dotnet", launch.ResolvedExecutable, StringComparison.OrdinalIgnoreCase);
        Assert.False(launch.UsedWindowsCmdWrapper);
        Assert.Equal(["--version"], launch.LogicalArguments);
        Assert.Null(launch.RawArguments);
    }

    [Fact]
    public async Task CancelledTokenThrowsBeforeStartingProcess()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var runner = new ProcessRunner();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => runner.RunAsync(
            new ProcessRunRequest("codex-agent-facade-missing-cli-xyz", [], Directory.GetCurrentDirectory()),
            cts.Token));
    }

    [Fact]
    public async Task StdoutCallbackFailureStopsTheProcess()
    {
        var runner = new ProcessRunner();
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => runner.RunAsync(
            new ProcessRunRequest(
                "dotnet",
                ["--info"],
                Directory.GetCurrentDirectory(),
                StandardInputText: new string('x', 128 * 1024),
                StdoutLineCallback: _ => throw new InvalidOperationException("log volume full")),
            CancellationToken.None));
        Assert.Equal("log volume full", ex.Message);
    }

    [Fact]
    public async Task StdoutCallbackFailureKillsLongRunningProcess()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var directory = Directory.CreateTempSubdirectory("caf callback fixture ").FullName;
        var script = Path.Combine(directory, "long-running.ps1");
        await File.WriteAllTextAsync(
            script,
            """
            while ($true) {
                Write-Output 'tick'
                Start-Sleep -Seconds 1
            }
            """,
            new UTF8Encoding(false));

        var runTask = new ProcessRunner().RunAsync(
            new ProcessRunRequest(
                script,
                [],
                directory,
                StdoutLineCallback: _ => throw new InvalidOperationException("long-running callback failure")),
            CancellationToken.None);
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => runTask.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal("long-running callback failure", ex.Message);
    }

    [Fact]
    public void MissingExecutableThrows()
    {
        Assert.Throws<FileNotFoundException>(() => ExecutableResolver.Resolve("codex-agent-facade-missing-cli-xyz"));
    }

    [Fact]
    public void CmdCommandBuildUsesRawArgumentContract()
    {
        var launch = WindowsCmd.BuildCommandWithEnvironment(
            @"C:\tools\copilot.cmd",
            ["--prompt", "foo&whoami", "--output-format", "json"]);
        Assert.StartsWith("\"", launch.Command, StringComparison.Ordinal);
        Assert.Contains("chcp.com\"", launch.Command, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(" 65001 <nul >nul && \"C:\\tools\\copilot.cmd\"", launch.Command, StringComparison.Ordinal);
        Assert.Contains("\"--prompt\"", launch.Command, StringComparison.Ordinal);
        Assert.Contains("\"foo&whoami\"", launch.Command, StringComparison.Ordinal);
        Assert.Single(launch.EnvironmentVariables);
        Assert.Equal("%", launch.EnvironmentVariables.Single().Value);
        var quoteLaunch = WindowsCmd.BuildCommandWithEnvironment(
            @"C:\tools\copilot.cmd",
            ["a\"b", "%PATH%"]);
        Assert.Contains("\"a\"\"b\"", quoteLaunch.Command, StringComparison.Ordinal);
        var percentVariable = quoteLaunch.EnvironmentVariables.Single().Key;
        Assert.Contains("%" + percentVariable + "%PATH%" + percentVariable + "%", quoteLaunch.Command, StringComparison.Ordinal);
        Assert.Throws<ArgumentException>(() => WindowsCmd.BuildCommandWithEnvironment(
            @"C:\tools\copilot.cmd",
            ["nul\0value"]));
        Assert.Throws<ArgumentException>(() => WindowsCmd.BuildCommandWithEnvironment(
            @"C:\tools\copilot.cmd",
            ["line\r\nbreak"]));
    }

    [Fact]
    public async Task RunsCmdAndBatFixturesWithoutDelayedExpansion()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var directory = Directory.CreateTempSubdirectory("caf cmd fixture ").FullName;
        var helper = Path.Combine(directory, "capture-arguments.cs");
        await File.WriteAllTextAsync(
            helper,
            """
            #:property TargetFramework=net10.0
            using System.Text;
            foreach (var argument in args)
            {
                Console.Error.WriteLine(Convert.ToBase64String(Encoding.UTF8.GetBytes(argument)));
            }
            Console.WriteLine("{\"type\":\"assistant\",\"text\":\"cmd-ok\"}");
            """,
            new UTF8Encoding(false));

        var marker = Path.Combine(directory, "injection-marker.txt");
        var logicalArguments = new List<string>
        {
            "--plain",
            "with spaces",
            "%PATH%",
            "a\"b",
            "a\\\"b",
            @"trailing\",
            "a&b",
            "a|b",
            "a^b",
            "日本語と空白",
            "!bang!",
            "(parentheses)",
            "<input> >output",
            $"a&echo injected>{marker}",
            $"a\"&echo injected>{marker}",
        };

        var cases = new (string FileName, string Body, IReadOnlyList<string> Arguments)[]
        {
            (
                "default.cmd",
                $"""
                @echo off
                dotnet run --file "{helper}" -- %*
                exit /b %ERRORLEVEL%
                """,
                logicalArguments),
            (
                "disabled.cmd",
                $"""
                @echo off
                setlocal DisableDelayedExpansion
                dotnet run --file "{helper}" -- %*
                exit /b %ERRORLEVEL%
                """,
                logicalArguments),
            (
                "direct-first.cmd",
                $"""
                @echo off
                dotnet run --file "{helper}" -- %1
                exit /b %ERRORLEVEL%
                """,
                [logicalArguments[3]]),
            (
                "forward.bat",
                $"""
                @echo off
                setlocal DisableDelayedExpansion
                dotnet run --file "{helper}" -- %*
                exit /b %ERRORLEVEL%
                """,
                logicalArguments),
        };

        foreach (var testCase in cases)
        {
            var script = Path.Combine(directory, testCase.FileName);
            await File.WriteAllTextAsync(script, testCase.Body, new UTF8Encoding(false));
            ProcessLaunchInfo? launch = null;
            var result = await new ProcessRunner().RunAsync(
                new ProcessRunRequest(
                    script,
                    testCase.Arguments,
                    directory,
                    OnLaunchResolved: info => launch = info),
                CancellationToken.None);

            Assert.Equal(0, result.ExitCode);
            Assert.Equal(
                "{\"type\":\"assistant\",\"text\":\"cmd-ok\"}",
                result.StandardOutput);
            var actualLaunch = launch ?? throw new InvalidOperationException("Launch information was not captured.");
            Assert.Equal(testCase.Arguments, actualLaunch.LogicalArguments);
            Assert.Equal(["/d", "/v:off", "/s", "/c"], actualLaunch.ProcessArguments);
            Assert.True(actualLaunch.UsedWindowsCmdWrapper);
            Assert.Equal(Path.GetExtension(script), Path.GetExtension(actualLaunch.ResolvedExecutable), ignoreCase: true);

            var actualArguments = result.StandardError
                .Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Select(line => Encoding.UTF8.GetString(Convert.FromBase64String(line)))
                .ToArray();
            Assert.Equal(testCase.Arguments, actualArguments);
            Assert.False(File.Exists(marker));
        }

        var multilinePrompt = GitHubCopilotDriver.ApplyCopilotSkills(
            "issue #25 を調査してください。",
            ["github-copilot"]);
        Assert.Contains('\n', multilinePrompt);
        var defaultScript = Path.Combine(directory, "default.cmd");
        await Assert.ThrowsAsync<ArgumentException>(() => new ProcessRunner().RunAsync(
            new ProcessRunRequest(defaultScript, ["--prompt", multilinePrompt], directory),
            CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(() => new ProcessRunner().RunAsync(
            new ProcessRunRequest(defaultScript, ["line1\r\nline2"], directory),
            CancellationToken.None));
    }

    [Fact]
    public async Task RunsPowerShellFixtureWithArgumentList()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var directory = Directory.CreateTempSubdirectory("caf ps fixture ").FullName;
        var script = Path.Combine(directory, "fixture with spaces.ps1");
        await File.WriteAllTextAsync(
            script,
            """
            $ErrorActionPreference = 'Stop'
            foreach ($argument in $args) {
                [Console]::Error.WriteLine(
                    [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes($argument)))
            }
            [Console]::Out.WriteLine('{"type":"assistant","text":"ps-ok"}')
            """,
            new UTF8Encoding(false));

        var marker = Path.Combine(directory, "injection-marker.txt");
        var logicalArguments = new[]
        {
            "--prompt",
            "%PATH%",
            "a\"b",
            "a!b",
            "a&b",
            "a|b",
            "a^b",
            "a<b",
            "a>b",
            "(parentheses)",
            @"trailing\",
            "日本語と空白",
            "line1\nline2",
            "line1\r\nline2",
            $"a&echo injected>{marker}",
        };

        ProcessLaunchInfo? launch = null;
        var result = await new ProcessRunner().RunAsync(
            new ProcessRunRequest(
                script,
                logicalArguments,
                directory,
                OnLaunchResolved: info => launch = info),
            CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(
            "{\"type\":\"assistant\",\"text\":\"ps-ok\"}",
            result.StandardOutput);
        var actualLaunch = launch ?? throw new InvalidOperationException("Launch information was not captured.");
        Assert.Equal(script, actualLaunch.ResolvedExecutable);
        Assert.Equal(
            [
                "-NoLogo",
                "-NoProfile",
                "-NonInteractive",
                "-File",
                script,
                .. logicalArguments,
            ],
            actualLaunch.ProcessArguments);
        Assert.Equal(logicalArguments, actualLaunch.LogicalArguments);
        Assert.Equal("powershell", actualLaunch.Wrapper);
        Assert.False(actualLaunch.UsedWindowsCmdWrapper);
        Assert.Null(actualLaunch.RawArguments);
        Assert.Equal("pwsh.exe", Path.GetFileName(actualLaunch.ProcessFileName));

        var actualArguments = result.StandardError
            .Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => Encoding.UTF8.GetString(Convert.FromBase64String(line)))
            .ToArray();
        Assert.Equal(logicalArguments, actualArguments);
        Assert.False(File.Exists(marker));
    }

    [Fact]
    public async Task WritesExactStandardInputToPowerShellAndCmdFixtures()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var directory = Directory.CreateTempSubdirectory("caf stdin fixture ").FullName;
        var psScript = Path.Combine(directory, "capture-stdin.ps1");
        await File.WriteAllTextAsync(
            psScript,
            """
            [Console]::InputEncoding = [Text.UTF8Encoding]::new($false)
            $bytes = [Text.Encoding]::UTF8.GetBytes([Console]::In.ReadToEnd())
            [Console]::Error.WriteLine('B64:' + [Convert]::ToBase64String($bytes))
            [Console]::Out.WriteLine('stdin-ok')
            """,
            new UTF8Encoding(false));
        var helper = Path.Combine(directory, "capture-stdin.cs");
        await File.WriteAllTextAsync(
            helper,
            """
            #:property TargetFramework=net10.0
            using System.Text;
            var bytes = Encoding.UTF8.GetBytes(Console.In.ReadToEnd());
            Console.Error.WriteLine("B64:" + Convert.ToBase64String(bytes));
            Console.WriteLine("stdin-ok");
            """,
            new UTF8Encoding(false));
        var cmdScript = Path.Combine(directory, "forward-stdin.cmd");
        await File.WriteAllTextAsync(
            cmdScript,
            $"""
            @echo off
            dotnet run --file "{helper}" --
            exit /b %ERRORLEVEL%
            """,
            new UTF8Encoding(false));

        var input = "Use the /github-copilot skill.\nissue #25 を調査してください。\r\n"
            + "%PATH% a\"b a!b a&b a|b a^b <input> (parentheses) 日本語 "
            + @"trailing\"
            + "\0終端"
            + new string('x', 128 * 1024);

        ProcessLaunchInfo? powerShellLaunch = null;
        var powerShellResult = await new ProcessRunner().RunAsync(
            new ProcessRunRequest(
                psScript,
                [],
                directory,
                OnLaunchResolved: info => powerShellLaunch = info,
                    StandardInputText: input),
                CancellationToken.None);
        Assert.Equal(0, powerShellResult.ExitCode);
        Assert.Equal("stdin-ok", powerShellResult.StandardOutput);
        Assert.Equal(input, DecodeSingleBase64Line(powerShellResult.StandardError));
        var actualPowerShellLaunch = powerShellLaunch ?? throw new InvalidOperationException("PowerShell launch was not captured.");
        Assert.True(actualPowerShellLaunch.HasStandardInput);
        Assert.Equal((long)Encoding.UTF8.GetByteCount(input), actualPowerShellLaunch.StandardInputByteCount);
        Assert.Equal("powershell", actualPowerShellLaunch.Wrapper);
        Assert.Null(actualPowerShellLaunch.RawArguments);

        ProcessLaunchInfo? cmdLaunch = null;
        var cmdResult = await new ProcessRunner().RunAsync(
            new ProcessRunRequest(
                cmdScript,
                [],
                directory,
                OnLaunchResolved: info => cmdLaunch = info,
                StandardInputText: input),
            CancellationToken.None);
        Assert.Equal(0, cmdResult.ExitCode);
        Assert.Equal("stdin-ok", cmdResult.StandardOutput);
        Assert.Equal(input, DecodeSingleBase64Line(cmdResult.StandardError));
        var actualCmdLaunch = cmdLaunch ?? throw new InvalidOperationException("cmd launch was not captured.");
        Assert.True(actualCmdLaunch.HasStandardInput);
        Assert.Equal((long)Encoding.UTF8.GetByteCount(input), actualCmdLaunch.StandardInputByteCount);
        Assert.Equal("windows-cmd", actualCmdLaunch.Wrapper);
        Assert.Equal(["/d", "/v:off", "/s", "/c"], actualCmdLaunch.ProcessArguments);
        Assert.Empty(actualCmdLaunch.LogicalArguments);
        Assert.NotNull(actualCmdLaunch.RawArguments);
        Assert.DoesNotContain(input, actualCmdLaunch.RawArguments!, StringComparison.Ordinal);

        ProcessLaunchInfo? emptyLaunch = null;
        var emptyResult = await new ProcessRunner().RunAsync(
            new ProcessRunRequest(
                psScript,
                [],
                directory,
                OnLaunchResolved: info => emptyLaunch = info),
            CancellationToken.None);
        Assert.Equal(0, emptyResult.ExitCode);
        Assert.Equal(string.Empty, DecodeSingleBase64Line(emptyResult.StandardError));
        var actualEmptyLaunch = emptyLaunch ?? throw new InvalidOperationException("empty stdin launch was not captured.");
        Assert.False(actualEmptyLaunch.HasStandardInput);
        Assert.Null(actualEmptyLaunch.StandardInputByteCount);
    }

    [Fact]
    public async Task CancellationKillsProcessWhileStandardInputIsConfigured()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var directory = Directory.CreateTempSubdirectory("caf stdin cancel ").FullName;
        var script = Path.Combine(directory, "wait.ps1");
        await File.WriteAllTextAsync(
            script,
            """
            Start-Sleep -Seconds 30
            """,
            new UTF8Encoding(false));

        using var cts = new CancellationTokenSource();
        var runTask = new ProcessRunner().RunAsync(
            new ProcessRunRequest(
                script,
                [],
                directory,
                StandardInputText: new string('x', 128 * 1024)),
            cts.Token);
        await Task.Delay(100);
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => runTask.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public async Task RejectsNulCmdArgumentBeforeStartingProcess()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var directory = Directory.CreateTempSubdirectory("caf cmd nul ").FullName;
        var script = Path.Combine(directory, "reject-nul.cmd");
        await File.WriteAllTextAsync(script, "@echo off\r\nexit /b 0\r\n");
        var runner = new ProcessRunner();
        await Assert.ThrowsAsync<ArgumentException>(() => runner.RunAsync(
            new ProcessRunRequest(script, ["nul\0value"], directory),
            CancellationToken.None));
    }

    [Fact]
    public async Task WindowsCmdAlignsConsoleToUtf8ForChildAndCmdStderr()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var directory = Directory.CreateTempSubdirectory("caf cmd utf8 ").FullName;
        try
        {
            var helperSource = Path.Combine(directory, "codex-helper.cs");
            var capturedStdin = Path.Combine(directory, "captured-stdin.txt");
            await File.WriteAllTextAsync(
                helperSource,
                """
                #:property TargetFramework=net10.0
                using System.Text;
                Console.InputEncoding = new UTF8Encoding(false);
                Console.OutputEncoding = new UTF8Encoding(false);
                var stdin = await Console.In.ReadToEndAsync();
                await File.WriteAllTextAsync(args[0], stdin, new UTF8Encoding(false));
                // 14バイトのUTF-8（index 13 が 0x9D）をstderrへ出し、CP932厳格デコード再発を防ぐ。
                var utf8Line = Encoding.UTF8.GetBytes("# 検証方針\n");
                await Console.OpenStandardError().WriteAsync(utf8Line);
                await Console.OpenStandardError().FlushAsync();
                Console.WriteLine("{\"type\":\"thread.started\",\"thread_id\":\"thread-utf8-check\"}");
                Console.WriteLine("{\"type\":\"item.completed\",\"item\":{\"type\":\"agent_message\",\"text\":\"ok\"}}");
                Console.WriteLine("{\"type\":\"turn.completed\"}");
                """,
                new UTF8Encoding(false));

            var helperBin = Path.Combine(directory, "bin");
            var publishInfo = new ProcessStartInfo("dotnet")
            {
                WorkingDirectory = directory,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            foreach (var arg in new[] { "publish", helperSource, "-o", helperBin, "--nologo" })
            {
                publishInfo.ArgumentList.Add(arg);
            }

            using (var publish = Process.Start(publishInfo) ?? throw new InvalidOperationException("Failed to publish helper."))
            {
                var pubOut = await publish.StandardOutput.ReadToEndAsync();
                var pubErr = await publish.StandardError.ReadToEndAsync();
                await publish.WaitForExitAsync();
                Assert.True(publish.ExitCode == 0, $"dotnet publish failed ({publish.ExitCode}): {pubErr}\n{pubOut}");
            }

            var helperExe = Path.Combine(helperBin, "codex-helper.exe");
            var wrapper = Path.Combine(directory, "codex.cmd");
            await File.WriteAllTextAsync(
                wrapper,
                $"""
                @ECHO off
                GOTO start
                :find_dp0
                SET dp0=%~dp0
                EXIT /b
                :start
                SETLOCAL
                CALL :find_dp0
                dir Z:\__nonexistent_caf_utf8_test__ >nul
                SET "_prog={helperExe}"
                endLocal & goto #_undefined_# 2>NUL || title %COMSPEC% & "%_prog%" "{capturedStdin}" %*
                """,
                new UTF8Encoding(false));

            const string prompt = "原神の定期案内テスト\n# 検証方針";
            var runner = new RedirectExecutableProcessRunner(new ProcessRunner(), wrapper);
            await using var log = TestRunLogs.CreateLog();
            var result = await new CodexCliDriver(runner).RunAsync(
                new AgentRunRequest(AgentFacade.CodexAgent, prompt, directory, null, null),
                log,
                onStdoutLine: null,
                CancellationToken.None);

            Assert.Equal(0, result.ExitCode);
            Assert.Equal("thread-utf8-check", result.SessionId);
            Assert.Equal("ok", result.OutputText);
            Assert.Equal(prompt, await File.ReadAllTextAsync(capturedStdin, new UTF8Encoding(false)));
            var events = TestRunLogs.ReadShared(log.EventsPath);
            Assert.Contains("\"wrapper\":\"windows-cmd\"", events, StringComparison.Ordinal);
            var stderrLines = new List<string>();
            foreach (var rawLine in events.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                using var doc = JsonDocument.Parse(rawLine);
                if (doc.RootElement.TryGetProperty("source", out var src)
                    && src.GetString() == "process"
                    && doc.RootElement.TryGetProperty("type", out var typ)
                    && typ.GetString() == "stderr"
                    && doc.RootElement.TryGetProperty("data", out var data)
                    && data.TryGetProperty("line", out var line))
                {
                    stderrLines.Add(line.GetString() ?? string.Empty);
                }
            }

            Assert.Contains("# 検証方針", stderrLines);
            Assert.True(stderrLines.Count >= 2, "Expected both cmd error and child stderr lines.");
        }
        finally
        {
            await DeleteDirectoryWithRetryAsync(directory);
        }
    }

    [Fact]
    public async Task RejectsInvalidUtf8OnStderr()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var directory = Directory.CreateTempSubdirectory("caf stderr invalid ").FullName;
        try
        {
            var helperSource = Path.Combine(directory, "bad-stderr.cs");
            await File.WriteAllTextAsync(
                helperSource,
                """
                #:property TargetFramework=net10.0
                var stderr = Console.OpenStandardError();
                stderr.Write([0x9D, (byte)'\n']);
                stderr.Flush();
                """,
                new UTF8Encoding(false));

            var helperBin = Path.Combine(directory, "bin");
            var publishInfo = new ProcessStartInfo("dotnet")
            {
                WorkingDirectory = directory,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            foreach (var arg in new[] { "publish", helperSource, "-o", helperBin, "--nologo" })
            {
                publishInfo.ArgumentList.Add(arg);
            }

            using (var publish = Process.Start(publishInfo) ?? throw new InvalidOperationException("Failed to publish helper."))
            {
                var pubOut = await publish.StandardOutput.ReadToEndAsync();
                var pubErr = await publish.StandardError.ReadToEndAsync();
                await publish.WaitForExitAsync();
                Assert.True(publish.ExitCode == 0, $"dotnet publish failed ({publish.ExitCode}): {pubErr}\n{pubOut}");
            }

            var helperExe = Path.Combine(helperBin, "bad-stderr.exe");
            var runner = new ProcessRunner();
            await Assert.ThrowsAsync<DecoderFallbackException>(() => runner.RunAsync(
                new ProcessRunRequest(helperExe, [], directory),
                CancellationToken.None));
        }
        finally
        {
            await DeleteDirectoryWithRetryAsync(directory);
        }
    }

    private static async Task DeleteDirectoryWithRetryAsync(string directory)
    {
        for (var attempt = 0; attempt < 20; attempt++)
        {
            if (!Directory.Exists(directory))
            {
                return;
            }

            try
            {
                Directory.Delete(directory, recursive: true);
                return;
            }
            catch (Exception ex) when (attempt < 19 && ex is IOException or UnauthorizedAccessException)
            {
                CliJson.TraceException(ex);
                await Task.Delay(100);
            }
        }
    }

    private static string DecodeSingleBase64Line(string standardError)
    {
        var lines = standardError.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Single(lines);
        Assert.StartsWith("B64:", lines[0], StringComparison.Ordinal);
        return Encoding.UTF8.GetString(Convert.FromBase64String(lines[0]["B64:".Length..]));
    }

    private static bool ProcessHasExited(int processId)
    {
        try
        {
            var process = Process.GetProcessById(processId);
            return process.HasExited;
        }

        catch (ArgumentException)
        {
            return true;
        }
        catch (InvalidOperationException)
        {
            return true;
        }
    }
}

internal sealed class RedirectExecutableProcessRunner : IProcessRunner
{
    private readonly IProcessRunner _inner;
    private readonly string _executablePath;

    public RedirectExecutableProcessRunner(IProcessRunner inner, string executablePath)
    {
        _inner = inner;
        _executablePath = executablePath;
    }

    public Task<ProcessRunResult> RunAsync(ProcessRunRequest request, CancellationToken cancellationToken)
    {
        return _inner.RunAsync(request with { FileName = _executablePath }, cancellationToken);
    }
}

public sealed class ThrowingProcessJobGuard : IProcessJobGuard
{
    public int AssignCount { get; private set; }

    public int ProcessId { get; private set; }

    public IDisposable? Assign(Process process)
    {
        ArgumentNullException.ThrowIfNull(process);
        AssignCount++;
        ProcessId = process.Id;
        throw new InvalidOperationException("job assign failed");
    }
}

[Collection("global-facade-logger")]
public class AgentRunLogTests
{
    [Fact]
    public async Task WritesPairedFilesOutsideWorkingDirectory()
    {
        var work = Directory.CreateTempSubdirectory("caf-work-").FullName;
        var facade = AgentFacadeTests.CreateFacade(out var runner, out var factory);
        runner.Result = new ProcessRunResult(
            0,
            """
            {"type":"text","data":"hi"}
            {"type":"end","sessionId":"22222222-2222-2222-2222-222222222222"}
            """,
            "");
        var result = await facade.RunAsync(
            new AgentRunRequest(AgentFacade.GrokBuildAgent, "hello", work, null, ["$review"], AutoApprove: true),
            onStdoutLine: null,
            CancellationToken.None);

        Assert.Equal(result.RunId + ".events.jsonl", Path.GetFileName(result.EventsLogPath));
        Assert.Equal(result.RunId + ".log", Path.GetFileName(result.TextLogPath));
        Assert.Equal(factory.LogDirectory, Path.GetDirectoryName(result.EventsLogPath));
        Assert.False(result.EventsLogPath.StartsWith(work, StringComparison.OrdinalIgnoreCase));
        Assert.True(File.Exists(result.EventsLogPath));
        Assert.True(File.Exists(result.TextLogPath));

        var events = TestRunLogs.ReadShared(result.EventsLogPath);
        Assert.Contains("\"type\":\"started\"", events, StringComparison.Ordinal);
        Assert.Contains("\"prompt\":\"/review\\nhello\"", events, StringComparison.Ordinal);
        Assert.Contains("\"autoApprove\":true", events, StringComparison.Ordinal);
        Assert.Contains("$review", events, StringComparison.Ordinal);
        Assert.Contains("streaming-json", events, StringComparison.Ordinal);
        Assert.Contains("--always-approve", events, StringComparison.Ordinal);
        Assert.DoesNotContain("environmentVariables", events, StringComparison.Ordinal);
        Assert.DoesNotContain("XAI_API_KEY", events, StringComparison.Ordinal);
        Assert.Contains("\"type\":\"completed\"", events, StringComparison.Ordinal);
    }

    [Fact]
    public async Task StartedIncludesConvertedPromptAndDoesNotDumpSecrets()
    {
        var runner = new RecordingProcessRunner
        {
            Result = new ProcessRunResult(
                0,
                """{"type":"assistant","text":"ok"}""",
                ""),
        };
        await using var log = TestRunLogs.CreateLog();
        var result = await TestCopilot.CreateDriver(runner).RunAsync(
            new AgentRunRequest(
                AgentFacade.GitHubCopilotAgent,
                "do work",
                Path.GetTempPath(),
                null,
                ["$dotnet-file-based-apps"],
                AutoApprove: false),
            log,
            onStdoutLine: null,
            CancellationToken.None);
        var events = TestRunLogs.ReadShared(result.EventsLogPath);
        Assert.Contains("Use the /dotnet-file-based-apps skill.", events, StringComparison.Ordinal);
        Assert.Contains("\"autoApprove\":false", events, StringComparison.Ordinal);
        Assert.DoesNotContain("--allow-all", events, StringComparison.Ordinal);
        Assert.DoesNotContain("GH_TOKEN", events, StringComparison.Ordinal);
        Assert.DoesNotContain("environmentVariables", events, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RedactsSecretsFromPromptPayloadAndFailedDetail()
    {
        const string xai = "xai-supersecrettokenvalue";
        const string github = "ghp_abcdefghijklmnopqrstuvwxyz1234567890";
        var prompt = "keep going with " + xai + " and GH_TOKEN=" + github;
        var runner = new RecordingProcessRunner
        {
            Result = new ProcessRunResult(
                0,
                """
                {"type":"tool_call","toolCallId":"call_1","toolName":"read_file","kind":"read","rawInput":{"path":"src/main.rs","apiKey":"literal-secret"}}
                {"type":"text","data":"done"}
                {"type":"end","sessionId":"aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa"}
                """,
                "Authorization: Bearer " + xai),
        };
        string eventsPath;
        string textPath;
        await using (var log = TestRunLogs.CreateLog())
        {
            var result = await new GrokBuildDriver(runner).RunAsync(
                new AgentRunRequest(AgentFacade.GrokBuildAgent, prompt, Path.GetTempPath(), null, null),
                log,
                onStdoutLine: null,
                CancellationToken.None);
            eventsPath = result.EventsLogPath;
            textPath = result.TextLogPath;
        }

        var events = TestRunLogs.ReadShared(eventsPath);
        var text = TestRunLogs.ReadShared(textPath);
        Assert.DoesNotContain(xai, events, StringComparison.Ordinal);
        Assert.DoesNotContain(github, events, StringComparison.Ordinal);
        Assert.DoesNotContain("literal-secret", events, StringComparison.Ordinal);
        Assert.Contains(SecretRedactor.Replacement, events, StringComparison.Ordinal);
        Assert.DoesNotContain(xai, text, StringComparison.Ordinal);
        Assert.DoesNotContain(github, text, StringComparison.Ordinal);
        Assert.Contains("tool start read_file (read) src/main.rs", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task FailedRunAndTraceDoNotKeepSecrets()
    {
        const string xai = "xai-supersecrettokenvalue";
        const string basic = "Authorization: Basic dXNlcjpwYXNz";
        const string pem = "-----BEGIN PRIVATE KEY-----\nMIISECRETKEYMATERIAL\n-----END PRIVATE KEY-----";
        var capturing = new CapturingLoggerFactory();
        using (FacadeLog.UseLoggerFactory(capturing))
        {
            var facade = AgentFacadeTests.CreateFacade(out var runner, out var factory);
            runner.Result = new ProcessRunResult(1, "token=" + xai, basic + "\n" + pem);
            var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => facade.RunAsync(
                new AgentRunRequest(AgentFacade.GrokBuildAgent, "go", Path.GetTempPath(), null, null),
                onStdoutLine: null,
                CancellationToken.None));
            Assert.DoesNotContain(xai, ex.Message, StringComparison.Ordinal);
            Assert.DoesNotContain("dXNlcjpwYXNz", ex.Message, StringComparison.Ordinal);
            Assert.DoesNotContain("MIISECRETKEYMATERIAL", ex.Message, StringComparison.Ordinal);
            Assert.DoesNotContain(xai, capturing.Logger.Buffer.ToString(), StringComparison.Ordinal);
            Assert.DoesNotContain("dXNlcjpwYXNz", capturing.Logger.Buffer.ToString(), StringComparison.Ordinal);
            Assert.DoesNotContain("MIISECRETKEYMATERIAL", capturing.Logger.Buffer.ToString(), StringComparison.Ordinal);

            var events = TestRunLogs.ReadShared(Directory.GetFiles(factory.LogDirectory, "*.events.jsonl").Single());
            var text = TestRunLogs.ReadShared(Directory.GetFiles(factory.LogDirectory, "*.log").Single());
            Assert.Contains("\"type\":\"failed\"", events, StringComparison.Ordinal);
            Assert.DoesNotContain(xai, events, StringComparison.Ordinal);
            Assert.DoesNotContain("dXNlcjpwYXNz", events, StringComparison.Ordinal);
            Assert.DoesNotContain("MIISECRETKEYMATERIAL", events, StringComparison.Ordinal);
            Assert.DoesNotContain(xai, text, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task HumanLogSummarizesCopilotToolAndGrokMode()
    {
        var copilotRunner = new RecordingProcessRunner
        {
            Result = new ProcessRunResult(
                0,
                """
                {"type":"tool","toolName":"bash","status":"in_progress","data":{"command":"dotnet test"}}
                {"type":"assistant.message","data":{"content":"ok"}}
                """,
                ""),
        };
        await using var copilotLog = TestRunLogs.CreateLog();
        var copilot = await TestCopilot.CreateDriver(copilotRunner).RunAsync(
            new AgentRunRequest(AgentFacade.GitHubCopilotAgent, "go", Path.GetTempPath(), null, null),
            copilotLog,
            onStdoutLine: null,
            CancellationToken.None);
        var copilotText = TestRunLogs.ReadShared(copilot.TextLogPath);
        Assert.Contains("tool start bash (execute) dotnet test", copilotText, StringComparison.Ordinal);

        var grokRunner = new RecordingProcessRunner
        {
            Result = new ProcessRunResult(
                0,
                """
                {"type":"lifecycle","mode":"plan","status":"entered"}
                {"type":"text","data":"done"}
                {"type":"end","sessionId":"aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa"}
                """,
                ""),
        };
        await using var grokLog = TestRunLogs.CreateLog();
        var grok = await new GrokBuildDriver(grokRunner).RunAsync(
            new AgentRunRequest(AgentFacade.GrokBuildAgent, "go", Path.GetTempPath(), null, null),
            grokLog,
            onStdoutLine: null,
            CancellationToken.None);
        var grokText = TestRunLogs.ReadShared(grok.TextLogPath);
        Assert.Contains("lifecycle", grokText, StringComparison.Ordinal);
        Assert.Contains("mode=plan", grokText, StringComparison.Ordinal);
        Assert.DoesNotContain("event lifecycle", grokText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task LaunchEventRecordsResolvedExecutable()
    {
        var facade = AgentFacadeTests.CreateFacade(out var runner, out _);
        runner.Result = new ProcessRunResult(
            0,
            """
            {"type":"text","data":"hi"}
            {"type":"end","sessionId":"22222222-2222-2222-2222-222222222222"}
            """,
            "");
        var result = await facade.RunAsync(
            new AgentRunRequest(AgentFacade.GrokBuildAgent, "hello", Path.GetTempPath(), null, null),
            onStdoutLine: null,
            CancellationToken.None);
        var events = TestRunLogs.ReadShared(result.EventsLogPath);
        var text = TestRunLogs.ReadShared(result.TextLogPath);
        Assert.Contains("\"type\":\"launch\"", events, StringComparison.Ordinal);
        Assert.Contains("\"resolvedExecutable\":\"grok\"", events, StringComparison.Ordinal);
        Assert.Contains("launch resolved=grok", text, StringComparison.Ordinal);
        Assert.Contains("wrapper=none", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task LaunchEventRedactsLogicalAndRawArguments()
    {
        var token = "gho_" + new string('a', 36);
        var humanPrefix = "launch resolved=" + @"C:\tools\fixture.cmd"
            + " processFileName=cmd.exe wrapper=windows-cmd rawArguments=";
        var rawArguments = new string(
            'x',
            AgentRunLog.HumanSummaryMaxLength - humanPrefix.Length - 3) + " " + token;
        await using var log = TestRunLogs.CreateLog();
        log.WriteLaunch(new ProcessLaunchInfo(
            "fixture.cmd",
            @"C:\tools\fixture.cmd",
            "cmd.exe",
            ["/d", "/s", "/c"],
            [token],
            UsedWindowsCmdWrapper: true,
            RawArguments: rawArguments,
            HasStandardInput: true,
            StandardInputByteCount: 42));

        var events = TestRunLogs.ReadShared(log.EventsPath);
        var text = TestRunLogs.ReadShared(log.TextLogPath);
        Assert.Contains("\"logicalArguments\"", events, StringComparison.Ordinal);
        Assert.Contains("\"rawArguments\"", events, StringComparison.Ordinal);
        Assert.DoesNotContain(token, events, StringComparison.Ordinal);
        Assert.DoesNotContain(token, text, StringComparison.Ordinal);
        Assert.DoesNotContain(token[..2], text, StringComparison.Ordinal);
        Assert.Contains(SecretRedactor.Replacement, events, StringComparison.Ordinal);
        Assert.DoesNotContain("rawArguments=", text, StringComparison.Ordinal);
        Assert.Contains("\"hasStandardInput\":true", events, StringComparison.Ordinal);
        Assert.Contains("\"standardInputByteCount\":42", events, StringComparison.Ordinal);
    }

    [Fact]
    public async Task HeartbeatRecordsElapsedProcessAliveAndLastOutput()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 8, 25, 12, 0, 0, TimeSpan.Zero));
        await using var log = (AgentRunLog)TestRunLogs.CreateLog(time);
        log.AttachProcess(new StubProcessLifetime { Id = 7, HasExited = false });
        time.Advance(TimeSpan.FromSeconds(3));
        log.NoteExternalOutput();
        time.Advance(TimeSpan.FromSeconds(2));
        log.WriteHeartbeat();

        var events = TestRunLogs.ReadShared(log.EventsPath);
        var text = TestRunLogs.ReadShared(log.TextLogPath);
        using var started = JsonDocument.Parse(FindLastEvent(events, "heartbeat"));
        var data = started.RootElement.GetProperty("data");
        Assert.Equal(5, data.GetProperty("elapsedSeconds").GetDouble(), 1);
        Assert.True(data.GetProperty("processAlive").GetBoolean());
        Assert.Equal(2, data.GetProperty("lastOutputAgoSeconds").GetDouble(), 1);
        Assert.Equal(7, data.GetProperty("processId").GetInt32());
        Assert.Contains("heartbeat elapsed=5.0s processAlive=True lastOutputAgo=2.0s", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task HeartbeatTimerWritesAfterInterval()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 8, 25, 12, 0, 0, TimeSpan.Zero));
        await using var log = (AgentRunLog)TestRunLogs.CreateLog(time);
        log.AttachProcess(new StubProcessLifetime { HasExited = false });
        await WaitForHeartbeatLoopAsync();
        time.Advance(AgentRunLog.HeartbeatInterval);

        var found = false;
        for (var i = 0; i < 20; i++)
        {
            var events = TestRunLogs.ReadShared(log.EventsPath);
            if (events.Contains("\"type\":\"heartbeat\"", StringComparison.Ordinal))
            {
                found = true;
                break;
            }

            await Task.Delay(20);
        }

        Assert.True(found);
    }

    [Fact]
    public async Task CancelWritesCancelledEvent()
    {
        var facade = AgentFacadeTests.CreateFacade(out var runner, out var factory);
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => facade.RunAsync(
            new AgentRunRequest(AgentFacade.GitHubCopilotAgent, "go", Path.GetTempPath(), null, null),
            onStdoutLine: null,
            cts.Token));
        var logFile = Directory.GetFiles(factory.LogDirectory, "*.log").Single();
        var eventsFile = Directory.GetFiles(factory.LogDirectory, "*.events.jsonl").Single();
        Assert.Contains("cancelled", TestRunLogs.ReadShared(logFile), StringComparison.Ordinal);
        Assert.Contains("\"type\":\"cancelled\"", TestRunLogs.ReadShared(eventsFile), StringComparison.Ordinal);
        Assert.Contains("\"reason\":\"cancelled\"", TestRunLogs.ReadShared(eventsFile), StringComparison.Ordinal);
        Assert.DoesNotContain("\"reason\":\"canceled\"", TestRunLogs.ReadShared(eventsFile), StringComparison.Ordinal);
    }

    [Fact]
    public async Task NonZeroExitWritesFailedEvent()
    {
        var facade = AgentFacadeTests.CreateFacade(out var runner, out var factory);
        runner.Result = new ProcessRunResult(1, "", "boom");
        await Assert.ThrowsAsync<InvalidOperationException>(() => facade.RunAsync(
            new AgentRunRequest(AgentFacade.GrokBuildAgent, "go", Path.GetTempPath(), null, null),
            onStdoutLine: null,
            CancellationToken.None));
        var events = TestRunLogs.ReadShared(Directory.GetFiles(factory.LogDirectory, "*.events.jsonl").Single());
        var text = TestRunLogs.ReadShared(Directory.GetFiles(factory.LogDirectory, "*.log").Single());
        Assert.Contains("\"type\":\"failed\"", events, StringComparison.Ordinal);
        Assert.Contains("failed", text, StringComparison.Ordinal);
        Assert.Contains("started", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task StderrLinesBecomeProcessEvents()
    {
        var runner = new RecordingProcessRunner
        {
            Result = new ProcessRunResult(
                0,
                """
                {"type":"text","data":"ok"}
                {"type":"end","sessionId":"aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa"}
                """,
                "boom-stderr"),
        };
        string eventsPath;
        string textPath;
        await using (var log = TestRunLogs.CreateLog())
        {
            var result = await new GrokBuildDriver(runner).RunAsync(
                new AgentRunRequest(AgentFacade.GrokBuildAgent, "go", Path.GetTempPath(), null, null),
                log,
                onStdoutLine: null,
                CancellationToken.None);
            eventsPath = result.EventsLogPath;
            textPath = result.TextLogPath;
        }

        var events = File.ReadAllText(eventsPath);
        var text = File.ReadAllText(textPath);
        Assert.Contains("\"type\":\"stderr\"", events, StringComparison.Ordinal);
        Assert.Contains("boom-stderr", events, StringComparison.Ordinal);
        Assert.Contains("stderr: boom-stderr", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task EventsFileCanBeReadWhileWriting()
    {
        await using var log = TestRunLogs.CreateLog();
        log.WriteStarted(new AgentRunStartedInfo(
            AgentFacade.GrokBuildAgent,
            Path.GetTempPath(),
            null,
            true,
            null,
            "hello",
            "grok",
            ["-p", "hello"]));
        using (var reader = new FileStream(log.EventsPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        using (var text = new StreamReader(reader))
        {
            var contents = text.ReadToEnd();
            Assert.Contains("\"type\":\"started\"", contents, StringComparison.Ordinal);
        }

        log.WriteCancelled();
        Assert.Contains("cancelled", TestRunLogs.ReadShared(log.TextLogPath), StringComparison.Ordinal);
    }

    private static string FindLastEvent(string jsonl, string type)
    {
        string? match = null;
        foreach (var line in jsonl.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            if (line.Contains("\"type\":\"" + type + "\"", StringComparison.Ordinal))
            {
                match = line;
            }
        }

        Assert.False(string.IsNullOrWhiteSpace(match));
        return match!;
    }

    [Fact]
    public async Task HeartbeatDisposeDoesNotTraceNormalCompletion()
    {
        var capturing = new CapturingLoggerFactory();
        using (FacadeLog.UseLoggerFactory(capturing))
        {
            await using (var log = TestRunLogs.CreateLog())
            {
                await Task.Delay(20);
            }

            Assert.DoesNotContain("OperationCanceledException", capturing.Logger.Buffer.ToString(), StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task HeartbeatProcessProbeFailureIsTraced()
    {
        var capturing = new CapturingLoggerFactory();
        using (FacadeLog.UseLoggerFactory(capturing))
        {
            await using var log = (AgentRunLog)TestRunLogs.CreateLog();
            log.AttachProcess(new ThrowingProcessLifetime());
            log.WriteHeartbeat();
            await log.DisposeAsync();
        }

        Assert.DoesNotContain("OperationCanceledException", capturing.Logger.Buffer.ToString(), StringComparison.Ordinal);
        Assert.Contains("heartbeat process probe failed", capturing.Logger.Buffer.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task CombinesThoughtFragmentsIntoOneHumanLine()
    {
        string[] parts = ["The", " file", "-", "based", " app", " has", " a", " bug", ":"];
        await using var log = (AgentRunLog)TestRunLogs.CreateLog();
        foreach (var part in parts)
        {
            WriteThoughtEvent(log, part);
        }

        var events = TestRunLogs.ReadShared(log.EventsPath);
        var thoughtEvents = events.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Count(line => line.Contains("\"type\":\"thought\"", StringComparison.Ordinal));
        Assert.Equal(parts.Length, thoughtEvents);

        await log.DisposeAsync();
        var text = TestRunLogs.ReadShared(log.TextLogPath);
        var thoughtLines = HumanLines(text, "thought:");
        Assert.Single(thoughtLines);
        Assert.Contains("thought: The file-based app has a bug:", thoughtLines[0], StringComparison.Ordinal);
    }

    [Fact]
    public async Task FlushesHumanFragmentsOnNewlines()
    {
        await using var log = (AgentRunLog)TestRunLogs.CreateLog();
        WriteThoughtEvent(log, "first line\nsecond");
        WriteThoughtEvent(log, " line\nthird");
        var beforeDispose = HumanLines(TestRunLogs.ReadShared(log.TextLogPath), "thought:");
        Assert.Equal(2, beforeDispose.Count);
        Assert.Contains("thought: first line", beforeDispose[0], StringComparison.Ordinal);
        Assert.Contains("thought: second line", beforeDispose[1], StringComparison.Ordinal);
        Assert.DoesNotContain("thought: third", string.Join('\n', beforeDispose), StringComparison.Ordinal);

        await log.DisposeAsync();
        var afterDispose = HumanLines(TestRunLogs.ReadShared(log.TextLogPath), "thought:");
        Assert.Equal(3, afterDispose.Count);
        Assert.Contains("thought: third", afterDispose[2], StringComparison.Ordinal);
    }

    [Fact]
    public async Task DoesNotTreatSplitCrLfAsTwoNewlines()
    {
        await using var log = (AgentRunLog)TestRunLogs.CreateLog();
        WriteThoughtEvent(log, "hello\r");
        Assert.Empty(HumanLines(TestRunLogs.ReadShared(log.TextLogPath), "thought:"));

        WriteThoughtEvent(log, "\nworld");
        var text = TestRunLogs.ReadShared(log.TextLogPath);
        var thoughtLines = HumanLines(text, "thought:");
        Assert.Single(thoughtLines);
        Assert.Contains("thought: hello", thoughtLines[0], StringComparison.Ordinal);
        Assert.DoesNotContain("thought: \n", text, StringComparison.Ordinal);
        Assert.DoesNotContain("thought:\n", text, StringComparison.Ordinal);
        Assert.False(thoughtLines.Any(line => line.TrimEnd().EndsWith("thought:", StringComparison.Ordinal)));

        await log.DisposeAsync();
        thoughtLines = HumanLines(TestRunLogs.ReadShared(log.TextLogPath), "thought:");
        Assert.Equal(2, thoughtLines.Count);
        Assert.Contains("thought: world", thoughtLines[1], StringComparison.Ordinal);
    }

    [Fact]
    public async Task RemainderAfterNewlineUsesCurrentFragmentTimestamp()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 8, 26, 12, 0, 0, TimeSpan.Zero));
        await using var log = (AgentRunLog)TestRunLogs.CreateLog(time);
        WriteThoughtEvent(log, "aaa");
        time.Advance(TimeSpan.FromSeconds(5));
        WriteThoughtEvent(log, "bbb\nccc");
        await log.DisposeAsync();

        var thoughtLines = HumanLines(TestRunLogs.ReadShared(log.TextLogPath), "thought:");
        Assert.Equal(2, thoughtLines.Count);
        Assert.StartsWith("2026-08-26T12:00:00.000Z thought: aaabbb", thoughtLines[0], StringComparison.Ordinal);
        Assert.StartsWith("2026-08-26T12:00:05.000Z thought: ccc", thoughtLines[1], StringComparison.Ordinal);
    }

    [Fact]
    public async Task FlushesHumanFragmentsWhenKindChanges()
    {
        await using var log = (AgentRunLog)TestRunLogs.CreateLog();
        WriteThoughtEvent(log, "aaa");
        var payload = JsonSerializer.SerializeToElement(new { type = "text", data = "bbb" });
        log.WriteAgentEvent("text", payload, null);
        log.AppendHumanFragment("assistant", "bbb");

        var text = TestRunLogs.ReadShared(log.TextLogPath);
        var thoughtLines = HumanLines(text, "thought:");
        Assert.Single(thoughtLines);
        Assert.Contains("thought: aaa", thoughtLines[0], StringComparison.Ordinal);
        Assert.Empty(HumanLines(text, "assistant:"));

        await log.DisposeAsync();
        text = TestRunLogs.ReadShared(log.TextLogPath);
        Assert.Single(HumanLines(text, "assistant:"));
        Assert.Contains("assistant: bbb", HumanLines(text, "assistant:")[0], StringComparison.Ordinal);
    }

    [Fact]
    public async Task FlushesHumanFragmentsBeforeHeartbeatAndCompleted()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 8, 26, 12, 0, 0, TimeSpan.Zero));
        await using var log = (AgentRunLog)TestRunLogs.CreateLog(time);
        WriteThoughtEvent(log, "partial");
        time.Advance(TimeSpan.FromSeconds(15));
        log.WriteHeartbeat();

        var text = TestRunLogs.ReadShared(log.TextLogPath);
        var lines = text.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        var thoughtIndex = Array.FindIndex(lines, line => line.Contains(" thought:", StringComparison.Ordinal));
        var heartbeatIndex = Array.FindIndex(lines, line => line.Contains(" heartbeat ", StringComparison.Ordinal));
        Assert.True(thoughtIndex >= 0);
        Assert.True(heartbeatIndex > thoughtIndex);
        Assert.StartsWith("2026-08-26T12:00:00.000Z thought:", lines[thoughtIndex], StringComparison.Ordinal);
        Assert.Contains("heartbeat", lines[heartbeatIndex], StringComparison.Ordinal);

        log.WriteCompleted(new AgentRunResult(
            AgentFacade.GrokBuildAgent,
            "sid",
            0,
            "ok",
            "raw",
            log.RunId,
            log.EventsPath,
            log.TextLogPath));
        text = TestRunLogs.ReadShared(log.TextLogPath);
        Assert.Contains("completed exitCode=0", text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("completed")]
    [InlineData("failed")]
    [InlineData("cancelled")]
    public async Task HeartbeatAfterTerminalEventIsDropped(string type)
    {
        await using var log = (AgentRunLog)TestRunLogs.CreateLog();
        switch (type)
        {
            case "completed":
                log.WriteCompleted(new AgentRunResult(
                    AgentFacade.GrokBuildAgent,
                    "sid",
                    0,
                    "ok",
                    "raw",
                    log.RunId,
                    log.EventsPath,
                    log.TextLogPath));
                break;
            case "failed":
                log.WriteFailed(new InvalidOperationException("nope"));
                break;
            default:
                log.WriteCancelled();
                break;
        }

        log.WriteHeartbeat();

        var events = TestRunLogs.ReadShared(log.EventsPath);
        var text = TestRunLogs.ReadShared(log.TextLogPath);
        Assert.Contains("\"type\":\"" + type + "\"", events, StringComparison.Ordinal);
        Assert.DoesNotContain("\"type\":\"heartbeat\"", events, StringComparison.Ordinal);
        Assert.Contains(type, text, StringComparison.Ordinal);
        Assert.DoesNotContain("heartbeat", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task FlushesHumanFragmentsOnFailedAndCancelled()
    {
        await using (var failedLog = (AgentRunLog)TestRunLogs.CreateLog())
        {
            WriteThoughtEvent(failedLog, "boom-thought");
            failedLog.WriteFailed(new InvalidOperationException("nope"));
            var text = TestRunLogs.ReadShared(failedLog.TextLogPath);
            Assert.Contains("thought: boom-thought", text, StringComparison.Ordinal);
            Assert.Contains("failed", text, StringComparison.Ordinal);
        }

        await using var cancelledLog = (AgentRunLog)TestRunLogs.CreateLog();
        WriteThoughtEvent(cancelledLog, "wait-thought");
        cancelledLog.WriteCancelled();
        var cancelledText = TestRunLogs.ReadShared(cancelledLog.TextLogPath);
        Assert.Contains("thought: wait-thought", cancelledText, StringComparison.Ordinal);
        Assert.Contains("cancelled", cancelledText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task FlushesHumanFragmentsWhenBufferExceedsLimit()
    {
        await using var log = (AgentRunLog)TestRunLogs.CreateLog();
        var huge = new string('a', AgentRunLog.MaxFragmentBufferChars + 8);
        WriteThoughtEvent(log, huge);
        var text = TestRunLogs.ReadShared(log.TextLogPath);
        Assert.Single(HumanLines(text, "thought:"));
        Assert.Contains("thought: " + huge, text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task GrokDriverKeepsJsonlFragmentsButCombinesHumanThought()
    {
        var stdout =
            """
            {"type":"thought","data":"The"}
            {"type":"thought","data":" file"}
            {"type":"thought","data":"-"}
            {"type":"thought","data":"based"}
            {"type":"text","data":"done"}
            {"type":"end","sessionId":"aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa","stopReason":"end_turn"}
            """;
        var runner = new RecordingProcessRunner
        {
            Result = new ProcessRunResult(0, stdout, ""),
        };
        await using var log = TestRunLogs.CreateLog();
        var result = await new GrokBuildDriver(runner).RunAsync(
            new AgentRunRequest(AgentFacade.GrokBuildAgent, "go", Path.GetTempPath(), null, null),
            log,
            onStdoutLine: null,
            CancellationToken.None);
        var events = TestRunLogs.ReadShared(result.EventsLogPath);
        Assert.Equal(4, events.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Count(line => line.Contains("\"type\":\"thought\"", StringComparison.Ordinal)));
        var text = TestRunLogs.ReadShared(result.TextLogPath);
        Assert.Single(HumanLines(text, "thought:"));
        Assert.Contains("thought: The file-based", text, StringComparison.Ordinal);
        Assert.Contains("assistant: done", text, StringComparison.Ordinal);
        Assert.Equal("done", result.OutputText);
    }

    [Fact]
    public async Task ThoughtWithApiKeyAssignmentStaysValidJson()
    {
        await using var log = (AgentRunLog)TestRunLogs.CreateLog();
        const string secret = "dummysecret";
        WriteThoughtEvent(log, " env example JULES_API_KEY=" + secret);
        var events = TestRunLogs.ReadShared(log.EventsPath);
        var thought = events.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Single(line => line.Contains("\"type\":\"thought\"", StringComparison.Ordinal));
        using var document = JsonDocument.Parse(thought);
        Assert.EndsWith("}", thought, StringComparison.Ordinal);
        Assert.DoesNotContain(secret, thought, StringComparison.Ordinal);
        Assert.Contains(SecretRedactor.Replacement, thought, StringComparison.Ordinal);
        Assert.Equal(JsonValueKind.Object, document.RootElement.ValueKind);
    }

    private static void WriteThoughtEvent(IAgentRunLog log, string data)
    {
        var payload = JsonSerializer.SerializeToElement(new { type = "thought", data });
        log.WriteAgentEvent("thought", payload, null);
        log.AppendHumanFragment("thought", data);
    }

    private static List<string> HumanLines(string text, string marker)
    {
        return text.Replace("\r\n", "\n", StringComparison.Ordinal)
            .Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Where(line => line.Contains(" " + marker, StringComparison.Ordinal)
                || line.Contains(" " + marker.TrimEnd(':') + ":", StringComparison.Ordinal))
            .ToList();
    }

    private static async Task WaitForHeartbeatLoopAsync()
    {
        await Task.Delay(50);
    }
}

internal sealed class ThrowingProcessLifetime : IProcessLifetime
{
    public int Id => throw new InvalidOperationException("heartbeat process probe failed");

    public bool HasExited => throw new InvalidOperationException("heartbeat process probe failed");

    public DateTimeOffset StartedAt => throw new InvalidOperationException("heartbeat process probe failed");
}

public class AgentRunLogDirectoryTests
{
    private static readonly object EnvironmentLock = new();

    [Fact]
    public void GetDefaultLogDirectoryUsesUserProfileWhenOverrideIsAbsent()
    {
        lock (EnvironmentLock)
        {
            using (OverrideLogDirectory(null))
            {
                var expected = Path.GetFullPath(
                    Path.Combine(
                        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                        ".codex-agent-facade",
                        "runs"));
                Assert.Equal(expected, AgentRunLogFactory.GetDefaultLogDirectory());
            }
        }
    }

    [Fact]
    public void GetDefaultLogDirectoryPrefersEnvironmentOverride()
    {
        lock (EnvironmentLock)
        {
            var overrideDir = Directory.CreateTempSubdirectory("caf-logdir-").FullName;
            using (OverrideLogDirectory(overrideDir))
            {
                Assert.Equal(Path.GetFullPath(overrideDir), AgentRunLogFactory.GetDefaultLogDirectory());
            }
        }
    }

    [Fact]
    public void GetDefaultLogDirectoryIgnoresWhitespaceOverride()
    {
        lock (EnvironmentLock)
        {
            using (OverrideLogDirectory("   "))
            {
                var expected = Path.GetFullPath(
                    Path.Combine(
                        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                        ".codex-agent-facade",
                        "runs"));
                Assert.Equal(expected, AgentRunLogFactory.GetDefaultLogDirectory());
            }
        }
    }

    [Fact]
    public void GetDefaultLogDirectoryExpandsEnvironmentVariables()
    {
        lock (EnvironmentLock)
        {
            using (OverrideLogDirectory("%USERPROFILE%\\.codex-agent-facade-override-test"))
            {
                var expected = Path.GetFullPath(
                    Path.Combine(
                        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                        ".codex-agent-facade-override-test"));
                Assert.Equal(expected, AgentRunLogFactory.GetDefaultLogDirectory());
            }
        }
    }

    [Fact]
    public void GetDefaultLogDirectoryResolvesRelativeOverrideAgainstUserProfile()
    {
        lock (EnvironmentLock)
        {
            using (OverrideLogDirectory("relative-caf-log-dir"))
            {
                var expected = Path.GetFullPath(
                    Path.Combine(
                        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                        "relative-caf-log-dir"));
                Assert.Equal(expected, AgentRunLogFactory.GetDefaultLogDirectory());
            }
        }
    }

    [Fact]
    public void NormalizeLogDirectoryDoesNotKeepWindowsDriveRelativePaths()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var expected = Path.GetFullPath(
            Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                "logs"));
        Assert.Equal(expected, AgentRunLogFactory.NormalizeLogDirectory("C:logs"));
        Assert.Equal(expected, AgentRunLogFactory.NormalizeLogDirectory(@"\logs"));
    }

    [Fact]
    public void ExplicitConstructorDirectoryIgnoresEnvironmentOverride()
    {
        lock (EnvironmentLock)
        {
            var injected = Directory.CreateTempSubdirectory("caf-injected-").FullName;
            using (OverrideLogDirectory(Directory.CreateTempSubdirectory("caf-env-").FullName))
            {
                var factory = new AgentRunLogFactory(injected, TimeProvider.System);
                Assert.Equal(Path.GetFullPath(injected), factory.LogDirectory);
            }
        }
    }

    private static IDisposable OverrideLogDirectory(string? value)
    {
        var previous = Environment.GetEnvironmentVariable(AgentRunLogFactory.LogDirectoryEnvironmentVariable);
        Environment.SetEnvironmentVariable(AgentRunLogFactory.LogDirectoryEnvironmentVariable, value);
        return new EnvironmentVariableRestore(AgentRunLogFactory.LogDirectoryEnvironmentVariable, previous);
    }

    private sealed class EnvironmentVariableRestore : IDisposable
    {
        private readonly string _name;
        private readonly string? _previous;

        public EnvironmentVariableRestore(string name, string? previous)
        {
            _name = name;
            _previous = previous;
        }

        public void Dispose()
        {
            Environment.SetEnvironmentVariable(_name, _previous);
        }
    }
}

public class SecretRedactorTests
{
    [Fact]
    public void RedactTextCoversModernGitHubAndOpenAiPrefixes()
    {
        var gho = "gho_" + new string('a', 36);
        var ghu = "ghu_" + new string('b', 36);
        var ghs = "ghs_" + new string('c', 36);
        var ghr = "ghr_" + new string('d', 36);
        const string projectKey = "sk-proj-abcdefghijklmnopqrstuvwxyz";
        var text = "tokens " + gho + " " + ghu + " " + ghs + " " + ghr + " " + projectKey;
        var redacted = SecretRedactor.RedactText(text);
        Assert.DoesNotContain(gho, redacted, StringComparison.Ordinal);
        Assert.DoesNotContain(ghu, redacted, StringComparison.Ordinal);
        Assert.DoesNotContain(ghs, redacted, StringComparison.Ordinal);
        Assert.DoesNotContain(ghr, redacted, StringComparison.Ordinal);
        Assert.DoesNotContain(projectKey, redacted, StringComparison.Ordinal);
        Assert.Contains(SecretRedactor.Replacement, redacted, StringComparison.Ordinal);
    }

    [Fact]
    public void RedactTextRedactsJsonSecretPropertyValues()
    {
        const string input = """{"apiKey":"literal-secret","path":"src/main.rs"}""";
        var redacted = SecretRedactor.RedactText(input);
        Assert.DoesNotContain("literal-secret", redacted, StringComparison.Ordinal);
        Assert.Contains("\"apiKey\":\"" + SecretRedactor.Replacement + "\"", redacted, StringComparison.Ordinal);
        Assert.Contains("src/main.rs", redacted, StringComparison.Ordinal);
    }
}

/// <summary>
/// MCP 公開契約が「丸投げ必須」へ後退していないことを検証する。
/// 全文一致ではなく、caller の plan / split / worker prompt 構成を禁止しないこと、
/// Facade は worker task を意味的に書き換えないこと、skills は Driver が変換する場合があること、
/// request_id が distinct job 単位であること、start_agent が毎回 complete RPC であることを見る。
/// </summary>
[Collection("http-host")]
public class McpPublicContractTests
{
    [Fact]
    public void SourceContractAllowsCallerConstructedWorkerJobs()
    {
        AssertWorkerDelegationContract(McpPublicContract.ServerInstructions);
        AssertWorkerDelegationContract(McpPublicContract.StartAgentDescription);
        AssertWaitFirstContract(McpPublicContract.ServerInstructions);
        AssertWaitFirstContract(McpPublicContract.StartAgentDescription);
        AssertWaitFirstContract(McpPublicContract.GetAgentJobDescription);
        AssertNormalWaitContract(McpPublicContract.ServerInstructions);
        AssertNormalWaitContract(McpPublicContract.StartAgentDescription);
        AssertNormalWaitContract(McpPublicContract.WaitAgentJobDescription);
        AssertNormalWaitContract(McpPublicContract.WaitTimeoutSecondsDescription);
        Assert.Contains("timeout_seconds", McpPublicContract.WaitAgentJobDescription, StringComparison.Ordinal);
        Assert.DoesNotContain("Poll get_agent_job", McpPublicContract.WaitAgentJobDescription, StringComparison.Ordinal);
        AssertWorkerPromptContract(McpPublicContract.PromptDescription);
        AssertRequestIdContract(McpPublicContract.RequestIdDescription);
        AssertWorkingDirectoryContract(McpPublicContract.WorkingDirectoryDescription);
        AssertCompleteRpcContract(McpPublicContract.ServerInstructions);
        AssertCompleteRpcContract(McpPublicContract.StartAgentDescription);
        AssertSkillsContract(McpPublicContract.SkillsDescription);
        AssertDoesNotContainLegacyPassthroughPhrases(
            McpPublicContract.ServerInstructions
            + "\n" + McpPublicContract.StartAgentDescription
            + "\n" + McpPublicContract.PromptDescription
            + "\n" + McpPublicContract.RequestIdDescription
            + "\n" + McpPublicContract.WorkingDirectoryDescription
            + "\n" + McpPublicContract.SkillsDescription);
        Assert.Contains("recovery=", McpPublicContract.ServerInstructions, StringComparison.Ordinal);
        Assert.Contains("recovery.sessionId", McpPublicContract.ServerInstructions, StringComparison.Ordinal);
        Assert.Contains("recovery.status='bound'", McpPublicContract.GetAgentJobDescription, StringComparison.Ordinal);
        Assert.Contains("recovery.status='unavailable'", McpPublicContract.GetAgentJobDescription, StringComparison.Ordinal);
        Assert.Contains("recovery.reason", McpPublicContract.GetAgentJobDescription, StringComparison.Ordinal);
    }

    [Fact]
    public void ReadmeAllowsParentAgentWorkerDelegation()
    {
        var readme = File.ReadAllText(Path.Combine(LocateRepoRoot(), "README.md"));
        Assert.Contains("呼び出し側", readme, StringComparison.Ordinal);
        Assert.Contains("計画・分割", readme, StringComparison.Ordinal);
        Assert.Contains("worker prompt", readme, StringComparison.Ordinal);
        Assert.Contains("元の user prompt 全体を転送する必要はない", readme, StringComparison.Ordinal);
        Assert.Contains("distinct な agent job", readme, StringComparison.Ordinal);
        Assert.Contains("同じ `start_agent` の結果を取り損ねた再試行だけ", readme, StringComparison.Ordinal);
        Assert.Contains("同じ Codex thread や同じ外部 agent `session_id` を継続することは、`request_id` の再利用理由にならない", readme, StringComparison.Ordinal);
        Assert.Contains("呼び出しごとに完全な引数セットを渡す RPC", readme, StringComparison.Ordinal);
        Assert.Contains("前回の `working_directory` 等は MCP / Facade 側で暗黙継承されない", readme, StringComparison.Ordinal);
        Assert.Contains("`completed` は Facade が worker の成功結果を確定したことを示す", readme, StringComparison.Ordinal);
        Assert.Contains("grok_internal_prompt_done", readme, StringComparison.Ordinal);
        Assert.Contains("`failure.kind`", readme, StringComparison.Ordinal);
        Assert.Contains("outputKind", readme, StringComparison.Ordinal);
        Assert.DoesNotContain("pollAfterMs", readme, StringComparison.Ordinal);
        Assert.Contains("Facade 自身は planner や orchestrator にならない", readme, StringComparison.Ordinal);
        Assert.Contains("task payload を再解釈しない", readme, StringComparison.Ordinal);
        Assert.Contains("Cursor は現在このフィールドを変換しない", readme, StringComparison.Ordinal);
        Assert.Contains("[--model <model>]", readme, StringComparison.Ordinal);
        Assert.Contains("prompt 本文に現れたモデル名から起動設定を推測しない", readme, StringComparison.Ordinal);
        Assert.Contains("GitHub Copilot と Grok Build は agent 固有の prompt 指示へ変換する", readme, StringComparison.Ordinal);
        Assert.Contains("`wait_agent_job`", readme, StringComparison.Ordinal);
        Assert.Contains("通常の完了待ちは `wait_agent_job(job_id)`", readme, StringComparison.Ordinal);
        Assert.Contains("理由がある場合だけ指定する", readme, StringComparison.Ordinal);
        Assert.Contains("tool_timeout_sec = 1800", readme, StringComparison.Ordinal);
        Assert.Contains("rawOutput", readme, StringComparison.Ordinal);
        Assert.Contains("既定では返さない", readme, StringComparison.Ordinal);
        Assert.DoesNotContain("Codex / Facade は planner や orchestrator にならない", readme, StringComparison.Ordinal);
        Assert.DoesNotContain("作業ごとに呼び出し側が `request_id` を一度生成", readme, StringComparison.Ordinal);
        Assert.DoesNotContain("ユーザーの prompt を構造化 MCP 入力として受け", readme, StringComparison.Ordinal);
        Assert.DoesNotContain("Driver ごとに native 形式へ変換する", readme, StringComparison.Ordinal);
        Assert.DoesNotContain("再解釈・書き換えせず selected agent へ転送する", readme, StringComparison.Ordinal);
    }

    [Fact]
    public async Task PublishedMcpSchemaMatchesWorkerDelegationContract()
    {
        await using var session = await McpHttpTestHost.StartAsync();
        await using var client = await session.CreateClientAsync();

        Assert.Equal(McpPublicContract.ServerInstructions, client.ServerInstructions);

        var tools = await client.ListToolsAsync();
        var start = Assert.Single(tools, tool => tool.Name == "start_agent");
        var get = Assert.Single(tools, tool => tool.Name == "get_agent_job");
        var wait = Assert.Single(tools, tool => tool.Name == "wait_agent_job");
        Assert.Equal(McpPublicContract.StartAgentDescription, start.Description);
        Assert.Equal(McpPublicContract.GetAgentJobDescription, get.Description);
        Assert.Equal(McpPublicContract.WaitAgentJobDescription, wait.Description);
        Assert.Equal(McpPublicContract.WaitTimeoutSecondsDescription, ReadInputPropertyDescription(wait, "timeout_seconds"));
        Assert.True(wait.JsonSchema.TryGetProperty("properties", out var waitPropertiesForTimeout));
        Assert.True(waitPropertiesForTimeout.TryGetProperty("timeout_seconds", out var timeoutSchema));
        var timeoutType = timeoutSchema.GetProperty("type");
        if (timeoutType.ValueKind == JsonValueKind.String)
        {
            Assert.Equal("integer", timeoutType.GetString());
        }
        else
        {
            Assert.Contains("integer", timeoutType.EnumerateArray().Select(item => item.GetString()), StringComparer.Ordinal);
        }
        if (wait.JsonSchema.TryGetProperty("required", out var required))
        {
            Assert.DoesNotContain("timeout_seconds", required.EnumerateArray().Select(item => item.GetString()), StringComparer.Ordinal);
        }
        Assert.False(
            wait.JsonSchema.TryGetProperty("properties", out var waitProperties)
            && waitProperties.TryGetProperty("cancellationToken", out _),
            "wait_agent_job must not expose CancellationToken in the MCP schema.");
        Assert.Equal(McpPublicContract.RequestIdDescription, ReadInputPropertyDescription(start, "request_id"));
        Assert.Equal(McpPublicContract.PromptDescription, ReadInputPropertyDescription(start, "prompt"));
        Assert.Equal(McpPublicContract.WorkingDirectoryDescription, ReadInputPropertyDescription(start, "working_directory"));
        Assert.Equal(McpPublicContract.SkillsDescription, ReadInputPropertyDescription(start, "skills"));
        Assert.Equal(McpPublicContract.AutoApproveDescription, ReadInputPropertyDescription(start, "auto_approve"));
        Assert.Equal(McpPublicContract.ModelDescription, ReadInputPropertyDescription(start, "model"));
        Assert.Equal(McpPublicContract.ReasoningEffortDescription, ReadInputPropertyDescription(start, "reasoning_effort"));
        Assert.Equal(McpPublicContract.FastDescription, ReadInputPropertyDescription(start, "fast"));
        Assert.Equal(McpPublicContract.RunModeDescription, ReadInputPropertyDescription(start, "run_mode"));
        var fastType = start.JsonSchema.GetProperty("properties").GetProperty("fast").GetProperty("type");
        if (fastType.ValueKind == JsonValueKind.String)
        {
            Assert.Equal("boolean", fastType.GetString());
        }
        else
        {
            Assert.Contains("boolean", fastType.EnumerateArray().Select(item => item.GetString()), StringComparer.Ordinal);
        }
        if (start.JsonSchema.TryGetProperty("required", out var startRequired))
        {
            Assert.DoesNotContain(
                "model",
                startRequired.EnumerateArray().Select(item => item.GetString()),
                StringComparer.Ordinal);
            Assert.DoesNotContain(
                "run_mode",
                startRequired.EnumerateArray().Select(item => item.GetString()),
                StringComparer.Ordinal);
        }

        AssertWorkerDelegationContract(client.ServerInstructions + "\n" + start.Description);
        AssertWaitFirstContract(client.ServerInstructions + "\n" + start.Description + "\n" + get.Description + "\n" + wait.Description);
        AssertNormalWaitContract(client.ServerInstructions + "\n" + start.Description + "\n" + wait.Description);
        AssertNormalWaitContract(ReadInputPropertyDescription(wait, "timeout_seconds"));
        AssertWorkerPromptContract(ReadInputPropertyDescription(start, "prompt"));
        AssertRequestIdContract(ReadInputPropertyDescription(start, "request_id"));
        AssertWorkingDirectoryContract(ReadInputPropertyDescription(start, "working_directory"));
        AssertCompleteRpcContract(McpPublicContract.ServerInstructions);
        AssertCompleteRpcContract(McpPublicContract.StartAgentDescription);
        AssertSkillsContract(ReadInputPropertyDescription(start, "skills"));
        AssertDoesNotContainLegacyPassthroughPhrases(
            client.ServerInstructions
            + "\n" + start.Description
            + "\n" + ReadInputPropertyDescription(start, "request_id")
            + "\n" + ReadInputPropertyDescription(start, "prompt")
            + "\n" + ReadInputPropertyDescription(start, "working_directory")
            + "\n" + ReadInputPropertyDescription(start, "skills"));
    }

    [Fact]
    public async Task StartAgentForwardsCallerWorkerPromptUnchangedAndAllowsDistinctRequestIds()
    {
        await using var session = await McpHttpTestHost.StartAsync();
        session.Runner.Result = new ProcessRunResult(
            0,
            "{\"type\":\"text\",\"data\":\"ok\"}\n{\"type\":\"end\",\"sessionId\":\"11111111-1111-1111-1111-111111111111\"}",
            "");

        await using var client = await session.CreateClientAsync();
        const string firstPrompt = "Implement only the parser tests. Do not change production code.";
        const string secondPrompt = "Fix the failing parser assertion. Leave other files unchanged.";

        var first = await CallStartAgentAsync(client, "req-worker-a", AgentFacade.GrokBuildAgent, firstPrompt);
        await WaitForMcpJobAsync(client, first.JobId);
        Assert.Equal(firstPrompt, ReadGrokPrompt(session.Runner.LastRequest!));

        var second = await CallStartAgentAsync(client, "req-worker-b", AgentFacade.GrokBuildAgent, secondPrompt);
        await WaitForMcpJobAsync(client, second.JobId);
        Assert.NotEqual(first.JobId, second.JobId);
        Assert.Equal(secondPrompt, ReadGrokPrompt(session.Runner.LastRequest!));
        Assert.Equal(2, session.Runner.CallCount);

        var retry = await CallStartAgentAsync(client, "req-worker-a", AgentFacade.GrokBuildAgent, firstPrompt);
        Assert.Equal(first.JobId, retry.JobId);
        Assert.Equal(2, session.Runner.CallCount);
    }

    [Fact]
    public async Task StartAgentTranslatesSkillsOnlyForDriversThatSupportIt()
    {
        await using var session = await McpHttpTestHost.StartAsync();
        await using var client = await session.CreateClientAsync();
        const string task = "Implement only the parser tests. Do not change production code.";
        string[] skills = ["review"];

        session.Runner.Result = CopilotStdout();
        await StartAndWaitAsync(client, "req-skill-copilot", AgentFacade.GitHubCopilotAgent, task, skills);
        Assert.Equal("Use the /review skill.\n" + task, session.Runner.LastRequest!.StandardInputText);
        Assert.Contains(task, session.Runner.LastRequest.StandardInputText, StringComparison.Ordinal);

        session.Runner.Result = GrokStdout();
        await StartAndWaitAsync(client, "req-skill-grok", AgentFacade.GrokBuildAgent, task, skills);
        var grokPrompt = ReadGrokPrompt(session.Runner.LastRequest!);
        Assert.Equal("/review\n" + task, grokPrompt);
        Assert.EndsWith(task, grokPrompt, StringComparison.Ordinal);

        session.Runner.Result = CursorStdout();
        await StartAndWaitAsync(client, "req-skill-cursor", AgentFacade.CursorAgent, task, skills);
        Assert.Equal(task, session.Runner.LastRequest!.Arguments[^1]);
        Assert.DoesNotContain("/review", session.Runner.LastRequest.Arguments, StringComparer.Ordinal);
        Assert.DoesNotContain("Use the /review skill.", session.Runner.LastRequest.Arguments, StringComparer.Ordinal);
        Assert.Equal(3, session.Runner.CallCount);
    }

    [Fact]
    public async Task StartAgentForwardsModelToEachDriverAndLeavesPromptUnchanged()
    {
        await using var session = await McpHttpTestHost.StartAsync();
        await using var client = await session.CreateClientAsync();
        const string prompt = "Mention model gpt-5 in the notes. Do not treat that sentence as a launch setting.";

        session.Runner.Result = CursorStdout();
        await StartAndWaitAsync(
            client,
            "req-model-cursor",
            AgentFacade.CursorAgent,
            prompt,
            model: "composer-2",
            sessionId: "33333333-3333-3333-3333-333333333333");
        Assert.Equal(prompt, session.Runner.LastRequest!.Arguments[^1]);
        Assert.Contains("--model", session.Runner.LastRequest.Arguments);
        Assert.Contains("composer-2", session.Runner.LastRequest.Arguments);
        Assert.Contains("--resume", session.Runner.LastRequest.Arguments);
        Assert.Contains("33333333-3333-3333-3333-333333333333", session.Runner.LastRequest.Arguments);
        Assert.DoesNotContain("gpt-5", session.Runner.LastRequest.Arguments);

        session.Runner.Result = CopilotStdout();
        await StartAndWaitAsync(client, "req-model-copilot", AgentFacade.GitHubCopilotAgent, prompt, model: "gpt-5.4");
        Assert.Equal(prompt, session.Runner.LastRequest!.StandardInputText);
        Assert.Contains("--model", session.Runner.LastRequest.Arguments);
        Assert.Contains("gpt-5.4", session.Runner.LastRequest.Arguments);
        Assert.DoesNotContain(prompt, session.Runner.LastRequest.Arguments);

        session.Runner.Result = GrokStdout();
        await StartAndWaitAsync(client, "req-model-grok", AgentFacade.GrokBuildAgent, prompt, model: "grok-4");
        Assert.Equal(prompt, ReadGrokPrompt(session.Runner.LastRequest!));
        Assert.Contains("--model", session.Runner.LastRequest.Arguments);
        Assert.Contains("grok-4", session.Runner.LastRequest.Arguments);

        session.Runner.Result = CursorStdout();
        await StartAndWaitAsync(client, "req-model-omit", AgentFacade.CursorAgent, prompt);
        Assert.DoesNotContain("--model", session.Runner.LastRequest!.Arguments);
        Assert.Equal(prompt, session.Runner.LastRequest.Arguments[^1]);

        session.Runner.Result = CursorStdout();
        await StartAndWaitAsync(client, "req-model-empty", AgentFacade.CursorAgent, prompt, model: "");
        Assert.DoesNotContain("--model", session.Runner.LastRequest!.Arguments);
    }

    [Fact]
    public async Task StartAgentForwardsFastFalseAsExplicitProviderSetting()
    {
        await using var session = await McpHttpTestHost.StartAsync();
        await using var client = await session.CreateClientAsync();
        session.Runner.Result = CursorStdout();
        await StartAndWaitAsync(client, "req-cursor-fast-false", AgentFacade.CursorAgent, "check",
            model: "composer-2.5", fast: false);
        var cursorArguments = session.Runner.LastRequest!.Arguments;
        var cursorModelIndex = -1;
        for (var index = 0; index < cursorArguments.Count; index++)
        {
            if (cursorArguments[index] == "--model")
            {
                cursorModelIndex = index;
                break;
            }
        }

        Assert.Equal("composer-2.5", cursorArguments[cursorModelIndex + 1]);

        session.Runner.Result = CodexStdout();
        await StartAndWaitAsync(client, "req-codex-fast-false", AgentFacade.CodexAgent, "check",
            model: "gpt-6-luna", reasoningEffort: "low", fast: false);
        Assert.Contains("service_tier=\"default\"", session.Runner.LastRequest!.Arguments);
        Assert.Contains("model_reasoning_effort=\"low\"", session.Runner.LastRequest.Arguments);
    }

    [Fact]
    public async Task StartAgentRejectsFastForUnsupportedDriversAndRejectsChangedOptionRetry()
    {
        await using var session = await McpHttpTestHost.StartAsync();
        await using var client = await session.CreateClientAsync();
        var call = await client.CallToolAsync("start_agent", new Dictionary<string, object?>
        {
            ["request_id"] = "req-fast-copilot-rejected",
            ["agent"] = AgentFacade.GitHubCopilotAgent,
            ["prompt"] = "check",
            ["working_directory"] = Path.GetTempPath(),
            ["fast"] = false,
        });
        Assert.True(call.IsError == true);
        Assert.Equal(0, session.Runner.CallCount);

        session.Runner.Result = CodexStdout();
        var started = await CallStartAgentAsync(client, "req-fast-retry-change", AgentFacade.CodexAgent, "check",
            model: "gpt-6-luna", reasoningEffort: "low", fast: false);
        await WaitForMcpJobAsync(client, started.JobId);
        var changed = await client.CallToolAsync("start_agent", new Dictionary<string, object?>
        {
            ["request_id"] = "req-fast-retry-change",
            ["agent"] = AgentFacade.CodexAgent,
            ["prompt"] = "check",
            ["working_directory"] = Path.GetTempPath(),
            ["model"] = "gpt-6-luna",
            ["reasoning_effort"] = "low",
            ["fast"] = true,
        });
        Assert.True(changed.IsError == true);
        Assert.Equal(1, session.Runner.CallCount);
    }

    [Fact]
    public async Task StartAgentSchemaRejectsNonBooleanFastAndUnsafeEffort()
    {
        await using var session = await McpHttpTestHost.StartAsync();
        await using var client = await session.CreateClientAsync();
        foreach (var (name, value) in new[] { ("fast", (object?)"false"), ("reasoning_effort", (object?)"low\nmedium") })
        {
            var arguments = new Dictionary<string, object?>
            {
                ["request_id"] = "req-invalid-" + name,
                ["agent"] = AgentFacade.CodexAgent,
                ["prompt"] = "hello",
                ["working_directory"] = Path.GetTempPath(),
                [name] = value,
            };
            var call = await client.CallToolAsync("start_agent", arguments);
            Assert.True(call.IsError == true);
        }

        Assert.Equal(0, session.Runner.CallCount);
    }

    private static void AssertWorkerDelegationContract(string text)
    {
        Assert.False(string.IsNullOrWhiteSpace(text));
        Assert.Contains("caller", text, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("worker prompt", text, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("does not plan", text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Do not replan or split the task", text, StringComparison.Ordinal);
        Assert.DoesNotContain("Pass the user prompt through", text, StringComparison.Ordinal);
    }

    private static void AssertWaitFirstContract(string text)
    {
        Assert.Contains("wait_agent_job", text, StringComparison.Ordinal);
        Assert.DoesNotContain("Poll get_agent_job", text, StringComparison.Ordinal);
    }

    private static void AssertNormalWaitContract(string text)
    {
        Assert.Contains("omit", text, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("only", text, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("300", text, StringComparison.Ordinal);
    }

    private static void AssertWorkerPromptContract(string text)
    {
        Assert.Contains("worker prompt constructed by the caller", text, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("does not reinterpret this task payload", text, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("need not be the original user prompt", text, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("skills", text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("forwarded unchanged", text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("User prompt forwarded to the selected agent", text, StringComparison.Ordinal);
    }

    private static void AssertRequestIdContract(string text)
    {
        Assert.Contains("distinct", text, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("lost", text, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("session", text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("For each user task generate one request_id", text, StringComparison.Ordinal);
    }

    private static void AssertWorkingDirectoryContract(string text)
    {
        Assert.Contains("every start_agent call", text, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("not retained", text, StringComparison.OrdinalIgnoreCase);
    }

    private static void AssertCompleteRpcContract(string text)
    {
        Assert.Contains("request_id, agent, prompt, and working_directory", text, StringComparison.Ordinal);
    }

    private static void AssertSkillsContract(string text)
    {
        Assert.Contains("GitHub Copilot and Grok Build translate", text, StringComparison.Ordinal);
        Assert.Contains("Cursor and Codex currently do not translate this field", text, StringComparison.Ordinal);
        Assert.Contains("worker prompt", text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Each driver converts them to that agent's native invocation", text, StringComparison.Ordinal);
    }

    private static void AssertDoesNotContainLegacyPassthroughPhrases(string text)
    {
        string[] forbidden =
        [
            "Do not replan or split the task",
            "Pass the user prompt through",
            "For each user task generate one request_id",
            "User prompt forwarded to the selected agent",
            "This facade does not plan or split the task",
            "forwards that supplied worker prompt unchanged",
            "forwarded unchanged to the selected external agent",
            "Each driver converts them to that agent's native invocation",
        ];
        foreach (var phrase in forbidden)
        {
            Assert.DoesNotContain(phrase, text, StringComparison.Ordinal);
        }
    }

    private static string ReadInputPropertyDescription(McpClientTool tool, string propertyName)
    {
        if (!tool.JsonSchema.TryGetProperty("properties", out var properties)
            || !properties.TryGetProperty(propertyName, out var property)
            || !property.TryGetProperty("description", out var description))
        {
            throw new InvalidOperationException(
                "start_agent input schema is missing description for " + propertyName + ".");
        }

        var value = description.GetString();
        Assert.False(string.IsNullOrWhiteSpace(value), propertyName + " description is empty.");
        return value;
    }

    private static string LocateRepoRoot([CallerFilePath] string? callerFile = null)
    {
        var seeds = new List<string> { Directory.GetCurrentDirectory() };
        if (!string.IsNullOrEmpty(callerFile))
        {
            var testsDir = Path.GetDirectoryName(callerFile);
            if (!string.IsNullOrEmpty(testsDir))
            {
                seeds.Add(Path.GetFullPath(Path.Combine(testsDir, "..")));
            }
        }

        foreach (var seed in seeds)
        {
            for (var dir = new DirectoryInfo(seed); dir is not null; dir = dir.Parent)
            {
                if (File.Exists(Path.Combine(dir.FullName, "README.md"))
                    && Directory.Exists(Path.Combine(dir.FullName, "src")))
                {
                    return dir.FullName;
                }
            }
        }

        throw new InvalidOperationException("Could not locate repository root.");
    }

    private static string ReadGrokPrompt(ProcessRunRequest request)
    {
        for (var i = 0; i < request.Arguments.Count - 1; i++)
        {
            if (request.Arguments[i] == "-p")
            {
                return request.Arguments[i + 1];
            }
        }

        Assert.Fail("Grok launch is missing -p prompt.");
        return "";
    }

    private static ProcessRunResult GrokStdout()
    {
        return new ProcessRunResult(
            0,
            "{\"type\":\"text\",\"data\":\"ok\"}\n{\"type\":\"end\",\"sessionId\":\"11111111-1111-1111-1111-111111111111\"}",
            "");
    }

    private static ProcessRunResult CopilotStdout()
    {
        return new ProcessRunResult(
            0,
            """
            {"type":"assistant.message","data":{"content":"ok"}}
            {"type":"result","sessionId":"22222222-2222-2222-2222-222222222222","exitCode":0}
            """,
            "");
    }

    private static ProcessRunResult CursorStdout()
    {
        return new ProcessRunResult(
            0,
            """{"type":"result","subtype":"success","result":"ok","session_id":"33333333-3333-3333-3333-333333333333"}""",
            "");
    }

    private static ProcessRunResult CodexStdout()
    {
        return new ProcessRunResult(0,
            "{\"type\":\"thread.started\",\"thread_id\":\"thread-mcp\"}\n"
            + "{\"type\":\"item.completed\",\"item\":{\"type\":\"agent_message\",\"text\":\"ok\"}}\n"
            + "{\"type\":\"turn.completed\"}", "");
    }

    private static async Task<AgentJobPublicSnapshot> StartAndWaitAsync(
        McpClient client,
        string requestId,
        string agent,
        string prompt,
        IReadOnlyList<string>? skills = null,
        string? model = null,
        string? sessionId = null,
        string? reasoningEffort = null,
        bool? fast = null)
    {
        var started = await CallStartAgentAsync(client, requestId, agent, prompt, skills, model, sessionId, reasoningEffort, fast);
        return await WaitForMcpJobAsync(client, started.JobId);
    }

    private static async Task<AgentJobPublicSnapshot> CallStartAgentAsync(
        McpClient client,
        string requestId,
        string agent,
        string prompt,
        IReadOnlyList<string>? skills = null,
        string? model = null,
        string? sessionId = null,
        string? reasoningEffort = null,
        bool? fast = null)
    {
        var arguments = new Dictionary<string, object?>
        {
            ["request_id"] = requestId,
            ["agent"] = agent,
            ["prompt"] = prompt,
            ["working_directory"] = Path.GetTempPath(),
        };
        if (skills is not null)
        {
            arguments["skills"] = skills.ToArray();
        }

        if (model is not null)
        {
            arguments["model"] = model;
        }

        if (sessionId is not null)
        {
            arguments["session_id"] = sessionId;
        }

        if (reasoningEffort is not null)
        {
            arguments["reasoning_effort"] = reasoningEffort;
        }

        if (fast is not null)
        {
            arguments["fast"] = fast.Value;
        }

        var call = await client.CallToolAsync("start_agent", arguments);
        var text = string.Concat(call.Content.OfType<TextContentBlock>().Select(block => block.Text));
        Assert.True(call.IsError != true, text);
        var result = JsonSerializer.Deserialize<AgentJobPublicSnapshot>(text, AgentJson.Options);
        Assert.NotNull(result);
        McpPublicJsonAssert.Compact(text);
        return result;
    }

    private static async Task<AgentJobPublicSnapshot> WaitForMcpJobAsync(McpClient client, string jobId)
    {
        for (var i = 0; i < 100; i++)
        {
            var call = await client.CallToolAsync(
                "get_agent_job",
                new Dictionary<string, object?> { ["job_id"] = jobId });
            var text = string.Concat(call.Content.OfType<TextContentBlock>().Select(block => block.Text));
            Assert.True(call.IsError != true, text);
            var snapshot = JsonSerializer.Deserialize<AgentJobPublicSnapshot>(text, AgentJson.Options);
            Assert.NotNull(snapshot);
            McpPublicJsonAssert.Compact(text);
            if (snapshot.Status != AgentJobStatus.Running)
            {
                return snapshot;
            }

            await Task.Delay(20);
        }

        throw new TimeoutException("job did not finish: " + jobId);
    }
}

[Collection("http-host")]
public class McpHttpHostTests
{
    private static readonly object EnvironmentLock = new();

    [Fact]
    public void FromEnvironmentThrowsWhenTokenIsMissing()
    {
        lock (EnvironmentLock)
        {
            using (OverrideEnv(McpHttpHost.TokenEnvironmentVariable, null))
            using (OverrideEnv(McpHttpHost.PortEnvironmentVariable, null))
            {
                var ex = Assert.Throws<InvalidOperationException>(McpHttpHost.FromEnvironment);
                Assert.Contains(McpHttpHost.TokenEnvironmentVariable, ex.Message, StringComparison.Ordinal);
            }
        }
    }

    [Fact]
    public void FromEnvironmentThrowsWhenPortIsInvalid()
    {
        lock (EnvironmentLock)
        {
            using (OverrideEnv(McpHttpHost.TokenEnvironmentVariable, "secret"))
            using (OverrideEnv(McpHttpHost.PortEnvironmentVariable, "0"))
            {
                var ex = Assert.Throws<ArgumentException>(McpHttpHost.FromEnvironment);
                Assert.Contains(McpHttpHost.PortEnvironmentVariable, ex.Message, StringComparison.Ordinal);
            }
        }
    }

    [Fact]
    public void FromEnvironmentUsesDefaultPort()
    {
        lock (EnvironmentLock)
        {
            using (OverrideEnv(McpHttpHost.TokenEnvironmentVariable, "secret"))
            using (OverrideEnv(McpHttpHost.PortEnvironmentVariable, null))
            {
                var options = McpHttpHost.FromEnvironment();
                Assert.Equal("secret", options.Token);
                Assert.Equal(McpHttpHost.DefaultPort, options.Port);
            }
        }
    }

    [Fact]
    public void CreateThrowsWhenTokenIsBlank()
    {
        var ex = Assert.Throws<ArgumentException>(() => McpHttpHost.Create(
            [],
            new McpHttpHostOptions { Token = "  ", Port = 0 }));
        Assert.Contains("Token is required", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task BindsLoopbackOnlyAndServesStartAndGet()
    {
        await using var session = await McpHttpTestHost.StartAsync();
        session.Runner.Result = GrokResult("ok", "22222222-2222-2222-2222-222222222222");

        var addresses = session.App.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!;
        Assert.NotEmpty(addresses.Addresses);
        Assert.All(addresses.Addresses, address =>
            Assert.StartsWith("http://127.0.0.1:", address, StringComparison.Ordinal));
        Assert.DoesNotContain(addresses.Addresses, address =>
            address.Contains("0.0.0.0", StringComparison.Ordinal)
            || address.Contains("[::]", StringComparison.OrdinalIgnoreCase));

        await using var client = await session.CreateClientAsync();
        var started = await CallStartAgentAsync(client, "req-http-1", AgentFacade.GrokBuildAgent, "hello");
        var payload = await WaitForMcpJobAsync(client, started.JobId);
        Assert.Equal(AgentJobStatus.Completed, payload.Status);
        Assert.Equal(AgentFacade.GrokBuildAgent, payload.Result!.Agent);
        Assert.Equal("ok", payload.Result.OutputText);
        Assert.Equal(TestRunLogs.RequiredArgument(session.Runner.LastRequest!.Arguments, "--session-id"), payload.Result.SessionId);
        Assert.Equal(1, session.Runner.CallCount);
        Assert.Equal("grok", session.Runner.LastRequest!.FileName);
    }

    [Fact]
    public async Task MissingOrInvalidBearerReturns401()
    {
        await using var session = await McpHttpTestHost.StartAsync();
        using var http = new HttpClient();

        var missing = new HttpRequestMessage(HttpMethod.Post, session.Endpoint)
        {
            Content = new StringContent("{}", Encoding.UTF8, "application/json"),
        };
        missing.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        missing.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        using (var missingResponse = await http.SendAsync(missing))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, missingResponse.StatusCode);
        }

        var wrong = new HttpRequestMessage(HttpMethod.Post, session.Endpoint)
        {
            Content = new StringContent("{}", Encoding.UTF8, "application/json"),
        };
        wrong.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "wrong-token");
        wrong.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        using (var wrongResponse = await http.SendAsync(wrong))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, wrongResponse.StatusCode);
        }

        Assert.Equal(0, session.Runner.CallCount);
    }

    [Fact]
    public async Task DisallowedHostIsRejected()
    {
        await using var session = await McpHttpTestHost.StartAsync();
        using var http = new HttpClient();
        var request = new HttpRequestMessage(HttpMethod.Post, session.Endpoint)
        {
            Content = new StringContent("{}", Encoding.UTF8, "application/json"),
        };
        request.Headers.Host = "evil.example";
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", session.Token);
        using var response = await http.SendAsync(request);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(0, session.Runner.CallCount);
    }

    [Fact]
    public async Task TwoClientsShareOneHostWithoutSessionHeader()
    {
        await using var session = await McpHttpTestHost.StartAsync();
        session.Runner.Result = GrokResult("hi", "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");

        await using var first = await session.CreateClientAsync();
        var firstStarted = await CallStartAgentAsync(first, "req-share-1", AgentFacade.GrokBuildAgent, "one");
        var firstResult = await WaitForMcpJobAsync(first, firstStarted.JobId);
        Assert.Equal("hi", firstResult.Result!.OutputText);

        await using var second = await session.CreateClientAsync();
        var t1 = StartAndWaitAsync(second, "req-share-2", AgentFacade.GrokBuildAgent, "two");
        await using var third = await session.CreateClientAsync();
        var t2 = StartAndWaitAsync(third, "req-share-3", AgentFacade.GrokBuildAgent, "three");
        await Task.WhenAll(t1, t2);

        Assert.Equal(3, session.Runner.CallCount);
        Assert.Equal("hi", (await t1).Result!.OutputText);
        Assert.Equal("hi", (await t2).Result!.OutputText);
    }

    [Fact]
    public async Task ReconnectCanPollRunningJob()
    {
        await using var session = await McpHttpTestHost.StartAsync();
        session.Runner.Result = GrokResult("later", "bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb");
        session.Runner.Gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var starter = await session.CreateClientAsync();
        var started = await CallStartAgentAsync(starter, "req-reconnect", AgentFacade.GrokBuildAgent, "hello");
        Assert.Equal(AgentJobStatus.Running, started.Status);

        await using var recovered = await session.CreateClientAsync();
        var polled = await CallGetAgentJobAsync(recovered, started.JobId);
        Assert.Equal(AgentJobStatus.Running, polled.Status);
        Assert.Equal(started.JobId, polled.JobId);
        Assert.Equal(1, session.Runner.CallCount);

        session.Runner.Gate.SetResult(true);
        var completed = await WaitForMcpJobAsync(recovered, started.JobId);
        Assert.Equal("later", completed.Result!.OutputText);
    }

    [Fact]
    public async Task LostStartResultIsRecoveredByRequestId()
    {
        await using var session = await McpHttpTestHost.StartAsync();
        session.Runner.Result = GrokResult("once", "cccccccc-cccc-cccc-cccc-cccccccccccc");
        session.Runner.Gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var first = await session.CreateClientAsync();
        var started = await CallStartAgentAsync(first, "req-lost-start", AgentFacade.GrokBuildAgent, "hello");

        await using var retry = await session.CreateClientAsync();
        var recovered = await CallStartAgentAsync(retry, "req-lost-start", AgentFacade.GrokBuildAgent, "hello");
        Assert.Equal(started.JobId, recovered.JobId);
        Assert.Equal(1, session.Runner.CallCount);

        session.Runner.Gate.SetResult(true);
        var completed = await WaitForMcpJobAsync(retry, recovered.JobId);
        Assert.Equal("once", completed.Result!.OutputText);
        Assert.Equal(1, session.Runner.CallCount);
    }

    [Fact]
    public async Task UnknownJobIdIsToolError()
    {
        await using var session = await McpHttpTestHost.StartAsync();
        await using var client = await session.CreateClientAsync();
        var call = await client.CallToolAsync(
            "get_agent_job",
            new Dictionary<string, object?> { ["job_id"] = "missing-job" });
        Assert.True(call.IsError);
        var text = string.Concat(call.Content.OfType<TextContentBlock>().Select(block => block.Text));
        Assert.Contains("Unknown job", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CancelAgentJobStopsRunner()
    {
        await using var session = await McpHttpTestHost.StartAsync();
        session.Runner.Result = GrokResult("nope", "dddddddd-dddd-dddd-dddd-dddddddddddd");
        session.Runner.Gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var client = await session.CreateClientAsync();
        var started = await CallStartAgentAsync(client, "req-http-cancel", AgentFacade.GrokBuildAgent, "hello");
        var cancelled = await CallCancelAgentJobAsync(client, started.JobId);
        Assert.Equal(AgentJobStatus.Cancelled, cancelled.Status);

        for (var i = 0; i < 100 && !session.Runner.LastCancellationToken.IsCancellationRequested; i++)
        {
            await Task.Delay(20);
        }

        Assert.True(session.Runner.LastCancellationToken.IsCancellationRequested);
        var snapshot = await CallGetAgentJobAsync(client, started.JobId);
        Assert.Equal(AgentJobStatus.Cancelled, snapshot.Status);
    }

    [Fact]
    public async Task ServerLogCorrelatesMcpPollingWithCompletedJob()
    {
        await using var session = await McpHttpTestHost.StartAsync();
        session.Runner.Result = GrokResult("safe-result", "eeeeeeee-eeee-eeee-eeee-eeeeeeeeeeee");
        session.Runner.Gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var client = await session.CreateClientAsync();
        var started = await CallStartAgentAsync(client, "req-observe", AgentFacade.GrokBuildAgent, "observe");
        Assert.Equal(AgentJobStatus.Running, started.Status);

        var running = await CallGetAgentJobAsync(client, started.JobId);
        Assert.Equal(AgentJobStatus.Running, running.Status);

        session.Runner.Gate.SetResult(true);
        var completed = await WaitForMcpJobAsync(client, started.JobId);
        Assert.Equal(AgentJobStatus.Completed, completed.Status);

        var logFactory = session.App.Services.GetRequiredService<NLog.LogFactory>();
        logFactory.Flush();
        var contents = TestRunLogs.ReadShared(FacadeLogging.GetLogFilePath(session.ServerLogDirectory));
        Assert.Contains("MCP tool=start_agent phase=started", contents, StringComparison.Ordinal);
        Assert.Contains("MCP tool=start_agent phase=completed", contents, StringComparison.Ordinal);
        Assert.Contains("agent=grok-build", contents, StringComparison.Ordinal);
        Assert.Contains("MCP tool=get_agent_job phase=completed", contents, StringComparison.Ordinal);
        Assert.Contains("status=running", contents, StringComparison.Ordinal);
        Assert.Contains("status=completed", contents, StringComparison.Ordinal);
        Assert.Contains("terminal=false", contents, StringComparison.Ordinal);
        Assert.Contains("terminal=true", contents, StringComparison.Ordinal);
        Assert.DoesNotContain("pollAfterMs", contents, StringComparison.Ordinal);
        Assert.Contains("durationMs=", contents, StringComparison.Ordinal);
        Assert.Contains("JOB phase=completed jobId=" + started.JobId + " status=completed exitCode=0", contents, StringComparison.Ordinal);
        Assert.Contains("jobId=" + started.JobId, contents, StringComparison.Ordinal);
        Assert.DoesNotContain("safe-result", contents, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ServerLogRecordsToolErrorsWithoutPromptOrResultContent()
    {
        await using var session = await McpHttpTestHost.StartAsync();
        const string secret = "xai-observability-secret-123";
        session.Runner.Result = GrokResult("safe-result", "ffffffff-ffff-ffff-ffff-ffffffffffff");

        await using var client = await session.CreateClientAsync();
        var unknown = await client.CallToolAsync(
            "get_agent_job",
            new Dictionary<string, object?> { ["job_id"] = "missing-observability-job" });
        Assert.True(unknown.IsError);

        var invalid = await client.CallToolAsync(
            "start_agent",
            new Dictionary<string, object?>
            {
                ["request_id"] = "req-observe-error",
                ["agent"] = AgentFacade.GrokBuildAgent,
                ["prompt"] = secret,
                ["working_directory"] = "",
            });
        Assert.True(invalid.IsError);

        var logFactory = session.App.Services.GetRequiredService<NLog.LogFactory>();
        logFactory.Flush();
        var contents = TestRunLogs.ReadShared(FacadeLogging.GetLogFilePath(session.ServerLogDirectory));
        Assert.Contains("MCP tool=get_agent_job phase=failed", contents, StringComparison.Ordinal);
        Assert.Contains("errorType=KeyNotFoundException", contents, StringComparison.Ordinal);
        Assert.Contains("MCP tool=start_agent phase=failed", contents, StringComparison.Ordinal);
        Assert.Contains("errorType=ArgumentException", contents, StringComparison.Ordinal);
        Assert.Contains("durationMs=", contents, StringComparison.Ordinal);
        Assert.DoesNotContain(secret, contents, StringComparison.Ordinal);
        Assert.DoesNotContain("safe-result", contents, StringComparison.Ordinal);
    }

    [Fact]
    public async Task WaitAgentJobCompletesWithoutPollingGet()
    {
        await using var session = await McpHttpTestHost.StartAsync();
        session.Runner.Result = GrokResult("waited", "12121212-1212-1212-1212-121212121212");
        session.Runner.Gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var client = await session.CreateClientAsync();
        var started = await CallStartAgentAsync(client, "req-wait-complete", AgentFacade.GrokBuildAgent, "hello");
        Assert.Equal(AgentJobStatus.Running, started.Status);

        var wait = CallWaitAgentJobAsync(client, started.JobId, 30);
        session.Runner.Gate.SetResult(true);
        var completed = await wait;
        Assert.Equal(AgentJobStatus.Completed, completed.Status);
        Assert.Equal("waited", completed.Result!.OutputText);
        Assert.False(string.IsNullOrWhiteSpace(completed.Result.TextLogPath));
        Assert.False(string.IsNullOrWhiteSpace(completed.Result.EventsLogPath));
        Assert.Equal(1, session.Runner.CallCount);
    }

    [Fact]
    public async Task WaitAgentJobAllowsOmittedTimeoutAndUsesDefault()
    {
        await using var session = await McpHttpTestHost.StartAsync();
        session.Runner.Result = GrokResult("default-rpc", "16161616-1616-1616-1616-161616161616");
        await using var client = await session.CreateClientAsync();

        var started = await CallStartAgentAsync(client, "req-default-rpc-timeout", AgentFacade.GrokBuildAgent, "hello");
        var call = await client.CallToolAsync(
            "wait_agent_job",
            new Dictionary<string, object?> { ["job_id"] = started.JobId });
        var waited = ReadSnapshot(call);
        Assert.Equal(AgentJobStatus.Completed, waited.Status);
        Assert.Equal("default-rpc", waited.Result!.OutputText);
    }

    [Fact]
    public async Task FailedMcpProjectionIsConsistentAcrossStartGetWaitAndRetry()
    {
        await using var session = await McpHttpTestHost.StartAsync();
        session.Runner.Result = new ProcessRunResult(9, "stdout-secret", "stderr\r\nxai-public-secret-value");
        await using var client = await session.CreateClientAsync();

        var started = await CallStartAgentAsync(client, "req-failed-projection", AgentFacade.GrokBuildAgent, "hello");
        var waited = await WaitForMcpJobAsync(client, started.JobId);
        AssertFailureProjection(waited);

        var gotten = await CallGetAgentJobAsync(client, started.JobId);
        var retried = await CallStartAgentAsync(client, "req-failed-projection", AgentFacade.GrokBuildAgent, "hello");
        var cancelled = await CallCancelAgentJobAsync(client, started.JobId);
        AssertFailureProjection(gotten);
        AssertFailureProjection(retried);
        AssertFailureProjection(cancelled);
        Assert.Equal(waited.Failure, gotten.Failure);
        Assert.Equal(waited.Failure, retried.Failure);
        Assert.Equal(waited.Failure, cancelled.Failure);
        Assert.Equal(1, session.Runner.CallCount);
    }

    [Fact]
    public async Task UnsupportedFastIsReportedAsFailedAcrossMcpAndExactRetry()
    {
        const string warning = "Configured service tier `priority` is not advertised as supported for model `gpt-6-luna` and will be omitted from requests.";
        await using var session = await McpHttpTestHost.StartAsync();
        session.Runner.Result = new ProcessRunResult(0,
            "{\"type\":\"thread.started\",\"thread_id\":\"thread-fast\"}\n"
            + "{\"type\":\"item.completed\",\"item\":{\"type\":\"error\",\"message\":" + JsonSerializer.Serialize(warning) + "}}\n"
            + "{\"type\":\"turn.completed\"}", "");
        await using var client = await session.CreateClientAsync();
        var arguments = new Dictionary<string, object?>
        {
            ["request_id"] = "req-mcp-fast-unsupported",
            ["agent"] = AgentFacade.CodexAgent,
            ["prompt"] = "hello",
            ["working_directory"] = Path.GetTempPath(),
            ["model"] = "gpt-6-luna",
            ["fast"] = true,
        };

        var startCall = await client.CallToolAsync("start_agent", arguments);
        var started = ReadSnapshot(startCall);
        var waited = await WaitForMcpJobAsync(client, started.JobId);
        var retryCall = await client.CallToolAsync("start_agent", arguments);
        var retried = ReadSnapshot(retryCall);

        Assert.Equal(AgentJobStatus.Failed, waited.Status);
        Assert.Equal("option_not_applied", waited.Failure!.Kind);
        Assert.Contains(warning, waited.Failure.Summary, StringComparison.Ordinal);
        Assert.Equal(waited.JobId, retried.JobId);
        Assert.Equal(AgentJobStatus.Failed, retried.Status);
        Assert.Equal(waited.Failure, retried.Failure);
        Assert.Equal(1, session.Runner.CallCount);
    }

    private static void AssertFailureProjection(AgentJobPublicSnapshot snapshot)
    {
        Assert.Equal(AgentJobStatus.Failed, snapshot.Status);
        Assert.Equal("agent job failed. See the server log for details.", snapshot.Error);
        Assert.NotNull(snapshot.Failure);
        Assert.Equal("non_zero_exit", snapshot.Failure!.Kind);
        Assert.Equal(9, snapshot.Failure.ExitCode);
        Assert.True(snapshot.Failure.Summary.Length <= 512);
        Assert.DoesNotContain("xai-public-secret-value", snapshot.Failure.Summary, StringComparison.Ordinal);
        Assert.DoesNotContain('\r', snapshot.Failure.Summary);
        Assert.DoesNotContain('\n', snapshot.Failure.Summary);
        Assert.NotNull(snapshot.Failure.RunId);
        Assert.NotNull(snapshot.Failure.EventsLogPath);
        Assert.NotNull(snapshot.Failure.TextLogPath);
    }

    [Fact]
    public async Task WaitAgentJobTimeoutLeavesWorkerRunning()
    {
        await using var session = await McpHttpTestHost.StartAsync();
        session.Runner.Result = GrokResult("after-timeout", "13131313-1313-1313-1313-131313131313");
        session.Runner.Gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var client = await session.CreateClientAsync();
        var started = await CallStartAgentAsync(client, "req-wait-timeout", AgentFacade.GrokBuildAgent, "hello");
        var timedOut = await CallWaitAgentJobAsync(client, started.JobId, 1);
        Assert.Equal(AgentJobStatus.Running, timedOut.Status);
        Assert.False(session.Runner.LastCancellationToken.IsCancellationRequested);

        session.Runner.Gate.SetResult(true);
        var completed = await CallWaitAgentJobAsync(client, started.JobId, 30);
        Assert.Equal(AgentJobStatus.Completed, completed.Status);
        Assert.Equal("after-timeout", completed.Result!.OutputText);
    }

    [Fact]
    public async Task WaitAgentJobCancelDoesNotCancelWorker()
    {
        await using var session = await McpHttpTestHost.StartAsync();
        session.Runner.Result = GrokResult("still-running", "14141414-1414-1414-1414-141414141414");
        session.Runner.Gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var client = await session.CreateClientAsync();
        var started = await CallStartAgentAsync(client, "req-wait-rpc-cancel", AgentFacade.GrokBuildAgent, "hello");
        using var cts = new CancellationTokenSource();
        var wait = client.CallToolAsync(
            "wait_agent_job",
            new Dictionary<string, object?>
            {
                ["job_id"] = started.JobId,
                ["timeout_seconds"] = 30,
            },
            cancellationToken: cts.Token);
        await Task.Delay(100);
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => wait.AsTask());
        Assert.False(session.Runner.LastCancellationToken.IsCancellationRequested);

        session.Runner.Gate.SetResult(true);
        var completed = await CallWaitAgentJobAsync(client, started.JobId, 30);
        Assert.Equal(AgentJobStatus.Completed, completed.Status);
        Assert.Equal("still-running", completed.Result!.OutputText);
    }

    [Fact]
    public async Task TerminalMcpSnapshotsOmitRawOutputAcrossTools()
    {
        await using var session = await McpHttpTestHost.StartAsync();
        session.Runner.Result = GrokResult("compact-text", "15151515-1515-1515-1515-151515151515");
        session.Runner.Gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var client = await session.CreateClientAsync();
        var started = await CallStartAgentAsync(client, "req-compact", AgentFacade.GrokBuildAgent, "hello");
        session.Runner.Gate.SetResult(true);
        var waited = await CallWaitAgentJobAsync(client, started.JobId, 30);
        Assert.Equal(AgentJobStatus.Completed, waited.Status);

        var retried = await CallStartAgentAsync(client, "req-compact", AgentFacade.GrokBuildAgent, "hello");
        var gotten = await CallGetAgentJobAsync(client, started.JobId);
        Assert.Equal("compact-text", retried.Result!.OutputText);
        Assert.Equal("compact-text", gotten.Result!.OutputText);
        Assert.False(string.IsNullOrWhiteSpace(retried.Result.TextLogPath));
        Assert.Equal(1, session.Runner.CallCount);

        session.Runner.Gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancellable = await CallStartAgentAsync(client, "req-compact-cancel", AgentFacade.GrokBuildAgent, "cancel-me");
        var cancelled = await CallCancelAgentJobAsync(client, cancellable.JobId);
        Assert.Equal(AgentJobStatus.Cancelled, cancelled.Status);
    }

    [Fact]
    public async Task FailedAndCancelledLocalJobsExposeRecoveryAcrossMcpTools()
    {
        await using var session = await McpHttpTestHost.StartAsync();
        await using var client = await session.CreateClientAsync();

        // 1) Codex が thread.started 後に non-zero で失敗した場合、recovery.status=bound と sessionId を返す。
        session.Runner.Result = new ProcessRunResult(
            3,
            "{\"type\":\"thread.started\",\"thread_id\":\"thread-mcp-fail\"}\n",
            "failed");
        var failedStarted = await CallStartAgentAsync(client, "req-mcp-rec-fail", AgentFacade.CodexAgent, "fail-after-bind");
        var failedWaited = await CallWaitAgentJobAsync(client, failedStarted.JobId, 30);
        Assert.Equal(AgentJobStatus.Failed, failedWaited.Status);
        Assert.NotNull(failedWaited.Recovery);
        Assert.Equal(AgentSessionRecoveryStatus.Bound, failedWaited.Recovery!.Status);
        Assert.Equal("thread-mcp-fail", failedWaited.Recovery.SessionId);
        Assert.Equal(SessionBinding.EarlyStream, failedWaited.Recovery.BindingSource);

        var failedGotten = await CallGetAgentJobAsync(client, failedStarted.JobId);
        Assert.Equal(failedWaited.Recovery, failedGotten.Recovery);

        // 2) Grok が起動前 preallocated 後（running 中）に Cancel された場合も bound recovery を返す。
        session.Runner.Result = new ProcessRunResult(0, "", "");
        session.Runner.Gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelStarted = await CallStartAgentAsync(client, "req-mcp-rec-cancel", AgentFacade.GrokBuildAgent, "cancel-after-bind");
        await session.Runner.StartedTask.WaitAsync(TimeSpan.FromSeconds(10));
        var cancelled = await CallCancelAgentJobAsync(client, cancelStarted.JobId);
        session.Runner.Gate.TrySetResult(true);
        Assert.Equal(AgentJobStatus.Cancelled, cancelled.Status);
        Assert.NotNull(cancelled.Recovery);
        Assert.Equal(AgentSessionRecoveryStatus.Bound, cancelled.Recovery!.Status);
        Assert.False(string.IsNullOrWhiteSpace(cancelled.Recovery.SessionId));
        Assert.Equal(SessionBinding.Preallocated, cancelled.Recovery.BindingSource);

        // 3) session_bound 前の失敗では recovery プロパティ自体を省略する。
        session.Runner.Gate = null;
        session.Runner.Result = new ProcessRunResult(9, "not-json\n", "boom");
        var unboundCall = await client.CallToolAsync(
            "start_agent",
            new Dictionary<string, object?>
            {
                ["request_id"] = "req-mcp-rec-unbound",
                ["agent"] = AgentFacade.CodexAgent,
                ["prompt"] = "fail-before-bind",
                ["working_directory"] = Path.GetTempPath(),
            });
        var unboundStarted = ReadSnapshot(unboundCall);
        await CallWaitAgentJobAsync(client, unboundStarted.JobId, 30);
        var getUnboundRaw = await client.CallToolAsync(
            "get_agent_job",
            new Dictionary<string, object?> { ["job_id"] = unboundStarted.JobId });
        var getUnboundJson = ((ModelContextProtocol.Protocol.TextContentBlock)getUnboundRaw.Content.Single()).Text;
        using var unboundDoc = JsonDocument.Parse(getUnboundJson);
        Assert.Equal(AgentJobStatus.Failed, unboundDoc.RootElement.GetProperty("status").GetString());
        Assert.False(unboundDoc.RootElement.TryGetProperty("recovery", out _));
    }

    private static ProcessRunResult GrokResult(string text, string sessionId)
    {
        var stdout = "{\"type\":\"text\",\"data\":" + JsonSerializer.Serialize(text)
            + "}\n{\"type\":\"end\",\"sessionId\":" + JsonSerializer.Serialize(sessionId) + "}";
        return new ProcessRunResult(0, stdout, "");
    }

    private static async Task<AgentJobPublicSnapshot> StartAndWaitAsync(
        McpClient client,
        string requestId,
        string agent,
        string prompt)
    {
        var started = await CallStartAgentAsync(client, requestId, agent, prompt);
        return await WaitForMcpJobAsync(client, started.JobId);
    }

    private static async Task<AgentJobPublicSnapshot> CallStartAgentAsync(
        McpClient client,
        string requestId,
        string agent,
        string prompt)
    {
        var call = await client.CallToolAsync(
            "start_agent",
            new Dictionary<string, object?>
            {
                ["request_id"] = requestId,
                ["agent"] = agent,
                ["prompt"] = prompt,
                ["working_directory"] = Path.GetTempPath(),
            });
        return ReadSnapshot(call);
    }

    private static async Task<AgentJobPublicSnapshot> CallGetAgentJobAsync(McpClient client, string jobId)
    {
        var call = await client.CallToolAsync(
            "get_agent_job",
            new Dictionary<string, object?> { ["job_id"] = jobId });
        return ReadSnapshot(call);
    }

    private static async Task<AgentJobPublicSnapshot> CallWaitAgentJobAsync(McpClient client, string jobId, int timeoutSeconds)
    {
        var call = await client.CallToolAsync(
            "wait_agent_job",
            new Dictionary<string, object?>
            {
                ["job_id"] = jobId,
                ["timeout_seconds"] = timeoutSeconds,
            });
        return ReadSnapshot(call);
    }

    private static async Task<AgentJobPublicSnapshot> CallCancelAgentJobAsync(McpClient client, string jobId)
    {
        var call = await client.CallToolAsync(
            "cancel_agent_job",
            new Dictionary<string, object?> { ["job_id"] = jobId });
        return ReadSnapshot(call);
    }

    private static async Task<AgentJobPublicSnapshot> WaitForMcpJobAsync(McpClient client, string jobId)
    {
        for (var i = 0; i < 100; i++)
        {
            var snapshot = await CallGetAgentJobAsync(client, jobId);
            if (snapshot.Status != AgentJobStatus.Running)
            {
                return snapshot;
            }

            await Task.Delay(20);
        }

        throw new TimeoutException("job did not finish: " + jobId);
    }

    private static AgentJobPublicSnapshot ReadSnapshot(CallToolResult call)
    {
        var text = string.Concat(call.Content.OfType<TextContentBlock>().Select(block => block.Text));
        Assert.True(call.IsError != true, text);
        var result = JsonSerializer.Deserialize<AgentJobPublicSnapshot>(text, AgentJson.Options);
        Assert.NotNull(result);
        McpPublicJsonAssert.Compact(text);
        if (result.Status == AgentJobStatus.Completed)
        {
            Assert.Contains("\"outputText\"", text, StringComparison.Ordinal);
            Assert.Contains("\"eventsLogPath\"", text, StringComparison.Ordinal);
            Assert.Contains("\"textLogPath\"", text, StringComparison.Ordinal);
        }

        return result;
    }

    private static IDisposable OverrideEnv(string name, string? value)
    {
        var previous = Environment.GetEnvironmentVariable(name);
        Environment.SetEnvironmentVariable(name, value);
        return new EnvironmentVariableRestore(name, previous);
    }

    private sealed class EnvironmentVariableRestore : IDisposable
    {
        private readonly string _name;
        private readonly string? _previous;

        public EnvironmentVariableRestore(string name, string? previous)
        {
            _name = name;
            _previous = previous;
        }

        public void Dispose()
        {
            Environment.SetEnvironmentVariable(_name, _previous);
        }
    }
}

internal static class McpPublicJsonAssert
{
    public static void Compact(string json)
    {
        Assert.DoesNotContain("\"rawOutput\"", json, StringComparison.Ordinal);
        Assert.DoesNotContain("\"pollAfterMs\"", json, StringComparison.Ordinal);
    }
}

internal sealed class McpHttpTestHost
{
    public static async Task<McpHttpTestSession> StartAsync()
    {
        var runner = new RecordingProcessRunner();
        var factory = TestRunLogs.CreateFactory();
        var token = "test-token-" + Guid.NewGuid().ToString("N");
        var serverLogDirectory = Directory.CreateTempSubdirectory("caf-serverlog-").FullName;
        var app = McpHttpHost.Create(
            [],
            new McpHttpHostOptions
            {
                Token = token,
                Port = 0,
                ProcessRunner = runner,
                RunLogFactory = factory,
                GitHubCopilotSettings = TestCopilot.SettingsFor(TestCopilot.CreateExecutable()),
                JobStoreDirectory = Directory.CreateTempSubdirectory("caf-jobs-").FullName,
                ServerLogDirectory = serverLogDirectory,
            });
        await app.StartAsync();
        return new McpHttpTestSession(app, runner, token, McpHttpHost.GetMcpEndpoint(app), serverLogDirectory);
    }
}

internal sealed class McpHttpTestSession : IAsyncDisposable
{
    public McpHttpTestSession(
        WebApplication app,
        RecordingProcessRunner runner,
        string token,
        Uri endpoint,
        string serverLogDirectory)
    {
        App = app;
        Runner = runner;
        Token = token;
        Endpoint = endpoint;
        ServerLogDirectory = serverLogDirectory;
    }

    public WebApplication App { get; }
    public RecordingProcessRunner Runner { get; }
    public string Token { get; }
    public Uri Endpoint { get; }
    public string ServerLogDirectory { get; }

    public Task<McpClient> CreateClientAsync()
    {
        var transport = new HttpClientTransport(new HttpClientTransportOptions
        {
            Endpoint = Endpoint,
            TransportMode = HttpTransportMode.StreamableHttp,
            AdditionalHeaders = new Dictionary<string, string>
            {
                ["Authorization"] = "Bearer " + Token,
            },
            EnableStandaloneGetStream = false,
        });
        return McpClient.CreateAsync(transport);
    }

    public async ValueTask DisposeAsync()
    {
        await App.StopAsync();
        await App.DisposeAsync();
    }
}

internal sealed class CapturingLogger : ILogger
{
    public StringBuilder Buffer { get; } = new();

    public IDisposable BeginScope<TState>(TState state)
        where TState : notnull
    {
        return NullScope.Instance;
    }

    public bool IsEnabled(LogLevel logLevel)
    {
        return true;
    }

    public void Log<TState>(
        LogLevel logLevel,
        EventId eventId,
        TState state,
        Exception? exception,
        Func<TState, Exception?, string> formatter)
    {
        Buffer.AppendLine(formatter(state, exception));
        if (exception is not null)
        {
            Buffer.AppendLine(exception.ToString());
        }
    }

    private sealed class NullScope : IDisposable
    {
        public static readonly NullScope Instance = new();

        public void Dispose()
        {
        }
    }
}

internal sealed class CapturingLoggerFactory : ILoggerFactory
{
    public CapturingLogger Logger { get; } = new();

    public void AddProvider(ILoggerProvider provider)
    {
    }

    public ILogger CreateLogger(string categoryName)
    {
        return Logger;
    }

    public void Dispose()
    {
    }
}

[Collection("http-host")]
public class ServerLogTests
{
    [Fact]
    public void DefaultPathIsBesideRunsAndJobs()
    {
        var directory = FacadeLogging.GetDefaultDirectory();
        Assert.Equal(
            Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                "." + AgentRunLogFactory.DefaultProductDirectoryName),
            directory);
        Assert.Equal("server.log", FacadeLogging.FileName);
        Assert.DoesNotContain(
            Path.DirectorySeparatorChar + "runs",
            FacadeLogging.GetLogFilePath(directory),
            StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(
            Path.DirectorySeparatorChar + "jobs",
            FacadeLogging.GetLogFilePath(directory),
            StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void RollingLimitsAreConfigured()
    {
        var directory = Directory.CreateTempSubdirectory("caf-nlog-cfg-").FullName;
        var target = FacadeLogging.CreateFileTarget(directory);
        Assert.Equal(FacadeLogging.ArchiveAboveSizeBytes, target.ArchiveAboveSize);
        Assert.Equal(1 * 1024 * 1024, target.ArchiveAboveSize);
        Assert.Equal(FacadeLogging.MaxArchiveFiles, target.MaxArchiveFiles);
        Assert.InRange(target.MaxArchiveFiles, 3, 5);
        Assert.Equal(FacadeLogging.ArchiveSuffixFormat, target.ArchiveSuffixFormat);
        var rendered = target.FileName.Render(new NLog.LogEventInfo());
        Assert.EndsWith("server.log", rendered, StringComparison.OrdinalIgnoreCase);
        Assert.NotNull(target.ArchiveFileName);
        var archiveRendered = target.ArchiveFileName.Render(new NLog.LogEventInfo());
        Assert.EndsWith("server.log", archiveRendered, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void RollingSettingsCreateBoundedArchives()
    {
        var directory = Directory.CreateTempSubdirectory("caf-nlog-roll-").FullName;
        using var nlog = FacadeLogging.CreateNLogFactory(directory, archiveAboveSizeBytes: 200, maxArchiveFiles: 2);
        using var loggerFactory = FacadeLogging.CreateLoggerFactory(nlog);
        var logger = loggerFactory.CreateLogger(FacadeLogging.LoggerCategory);
        for (var i = 0; i < 80; i++)
        {
            logger.LogInformation("rolling-probe-{Index} {Padding}", i, new string('x', 80));
        }

        nlog.Flush();
        var files = Directory.GetFiles(directory, "server*.log");
        Assert.Contains(files, path => string.Equals(Path.GetFileName(path), "server.log", StringComparison.OrdinalIgnoreCase));
        Assert.True(files.Length > 1);
        Assert.True(files.Length <= 3);
        Assert.All(files, path => Assert.True(new FileInfo(path).Length <= 200 * 4));
    }

    [Fact]
    public async Task HostWritesInformationAndErrorToServerLogWithoutConsoleOrTrace()
    {
        var traceBefore = Trace.Listeners.Cast<TraceListener>().ToArray();
        await using var session = await McpHttpTestHost.StartAsync();
        var nlog = session.App.Services.GetRequiredService<NLog.LogFactory>();
        var logger = session.App.Services.GetRequiredService<ILoggerFactory>().CreateLogger(FacadeLogging.LoggerCategory);
        logger.LogInformation("host-information-probe");
        logger.LogError("host-error-probe");
        nlog.Flush();

        var logPath = FacadeLogging.GetLogFilePath(session.ServerLogDirectory);
        Assert.True(File.Exists(logPath));
        var contents = TestRunLogs.ReadShared(logPath);
        Assert.Contains("host-information-probe", contents, StringComparison.Ordinal);
        Assert.Contains("host-error-probe", contents, StringComparison.Ordinal);

        Assert.Equal(traceBefore.Length, Trace.Listeners.Count);
        Assert.DoesNotContain(Trace.Listeners.Cast<TraceListener>(), listener => listener is ConsoleTraceListener);
    }

    [Fact]
    public async Task ServerLogDoesNotContainBearerToken()
    {
        const string knownSecret = "xai-serverlogsecretvalue99";
        await using var session = await McpHttpTestHost.StartAsync();
        using var http = new HttpClient();
        var missing = new HttpRequestMessage(HttpMethod.Post, session.Endpoint)
        {
            Content = new StringContent("{}", Encoding.UTF8, "application/json"),
        };
        missing.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        using (await http.SendAsync(missing))
        {
        }

        var wrong = new HttpRequestMessage(HttpMethod.Post, session.Endpoint)
        {
            Content = new StringContent("{}", Encoding.UTF8, "application/json"),
        };
        wrong.Headers.Authorization = new AuthenticationHeaderValue("Bearer", session.Token);
        wrong.Headers.Host = "evil.example";
        using (await http.SendAsync(wrong))
        {
        }

        CliJson.TraceException(new InvalidOperationException("Authorization: Bearer " + knownSecret));
        session.App.Services.GetRequiredService<ILoggerFactory>()
            .CreateLogger(FacadeLogging.LoggerCategory)
            .LogError("token={Secret}", knownSecret);
        session.App.Services.GetRequiredService<NLog.LogFactory>().Flush();

        var contents = TestRunLogs.ReadShared(FacadeLogging.GetLogFilePath(session.ServerLogDirectory));
        Assert.DoesNotContain(session.Token, contents, StringComparison.Ordinal);
        Assert.DoesNotContain(knownSecret, contents, StringComparison.Ordinal);
        Assert.Contains(SecretRedactor.Replacement, contents, StringComparison.Ordinal);
    }

    [Fact]
    public async Task HostStartsWithoutConsoleLoggingProvider()
    {
        await using var session = await McpHttpTestHost.StartAsync();
        var addresses = session.App.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>();
        Assert.NotNull(addresses);
        Assert.NotEmpty(addresses.Addresses);
        var factory = session.App.Services.GetRequiredService<ILoggerFactory>();
        Assert.NotSame(NullLoggerFactory.Instance, factory);
        factory.CreateLogger(FacadeLogging.LoggerCategory).LogInformation("startup-without-console");
        session.App.Services.GetRequiredService<NLog.LogFactory>().Flush();
        Assert.True(File.Exists(FacadeLogging.GetLogFilePath(session.ServerLogDirectory)));
    }
}

public class RunLogViewerTests
{
    [Fact]
    public void DefaultConfigPathIsUserProfile()
    {
        Assert.Equal(
            Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                ".codex-agent-facade",
                "config.json"),
            FacadeUserConfig.GetDefaultPath());
    }

    [Fact]
    public void MissingConfigStaysDisabled()
    {
        var path = Path.Combine(Directory.CreateTempSubdirectory("caf-viewer-cfg-").FullName, "config.json");
        var capturing = new CapturingLogger();
        var settings = new FileRunLogViewerSettingsSource(path, capturing).Load();
        Assert.False(settings.Enabled);
        Assert.Equal(0, capturing.Buffer.Length);
    }

    [Fact]
    public void MissingConfigDirectoryStaysDisabledWithoutTrace()
    {
        var path = Path.Combine(Path.GetTempPath(), "caf-viewer-missing-" + Guid.NewGuid().ToString("N"), "config.json");
        var capturing = new CapturingLogger();
        Assert.False(new FileRunLogViewerSettingsSource(path, capturing).Load().Enabled);
        Assert.Equal(0, capturing.Buffer.Length);
    }

    [Fact]
    public void DirectoryConfigPathStaysDisabledAndIsTraced()
    {
        var capturing = new CapturingLogger();
        var path = Directory.CreateTempSubdirectory("caf-viewer-dir-").FullName;
        Assert.False(new FileRunLogViewerSettingsSource(path, capturing).Load().Enabled);
        var text = capturing.Buffer.ToString();
        Assert.Contains("Exception", text, StringComparison.Ordinal);
        Assert.Contains("Failed to read run log viewer settings", text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"runLogViewer\":{}}")]
    public void UnspecifiedEnabledStaysDisabled(string json)
    {
        var settings = Load(json);
        Assert.False(settings.Enabled);
    }

    [Fact]
    public void EnabledFlagPersistsAcrossReaders()
    {
        var path = WriteConfig("{\"runLogViewer\":{\"enabled\":true,\"closeOnCompletion\":false}}");
        Assert.True(new FileRunLogViewerSettingsSource(path).Load().Enabled);
        Assert.True(new FileRunLogViewerSettingsSource(path).Load().Enabled);
        File.WriteAllText(path, "{\"runLogViewer\":{\"enabled\":false}}");
        Assert.False(new FileRunLogViewerSettingsSource(path).Load().Enabled);
    }

    [Fact]
    public void InvalidJsonStaysDisabledAndIsTraced()
    {
        var capturing = new CapturingLogger();
        var settings = Load("{", capturing);
        Assert.False(settings.Enabled);
        var text = capturing.Buffer.ToString();
        Assert.Contains("JsonReaderException", text, StringComparison.Ordinal);
        Assert.Contains("Failed to read run log viewer settings", text, StringComparison.Ordinal);
    }

    [Fact]
    public void NonBooleanEnabledStaysDisabled()
    {
        var capturing = new CapturingLogger();
        Assert.False(Load("{\"runLogViewer\":{\"enabled\":\"true\"}}", capturing).Enabled);
        Assert.Contains("must be a boolean", capturing.Buffer.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void UnreadableConfigStaysDisabledAndIsTraced()
    {
        var capturing = new CapturingLogger();
        var path = Path.Combine(Directory.CreateTempSubdirectory("caf-viewer-lock-").FullName, "config.json");
        using var locked = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
        Assert.False(new FileRunLogViewerSettingsSource(path, capturing).Load().Enabled);
        var text = capturing.Buffer.ToString();
        Assert.Contains("Exception", text, StringComparison.Ordinal);
        Assert.Contains("Failed to read run log viewer settings", text, StringComparison.Ordinal);
    }

    [Fact]
    public void DedicatedWindowCommandTargetsNewWindow()
    {
        var command = WindowsTerminalCommandBuilder.Build(
            "wt.exe",
            "job-1",
            new RunLogViewerCommand(
                @"C:\tools\RunLogViewer.exe",
                [@"C:\runs\job-1.log", @"C:\runs\job-1.events.jsonl"]));
        Assert.Equal(
            [
                "-w",
                "new",
                "new-tab",
                "--suppressApplicationTitle",
                "--title",
                "codex-agent-facade job-1",
                @"C:\tools\RunLogViewer.exe",
                @"C:\runs\job-1.log",
                @"C:\runs\job-1.events.jsonl",
            ],
            command.Arguments);
        Assert.Equal("wt.exe", command.FileName);
        Assert.DoesNotContain("last", command.Arguments);
        Assert.Equal("-w", command.Arguments[0]);
        Assert.Equal("new", command.Arguments[1]);
    }

    [Fact]
    public void CommandLineQuotesWindowTitleAndSemicolons()
    {
        var joined = WindowsCommandLine.Join(
        [
            "-w",
            "new",
            "--title",
            "codex-agent-facade job-1",
            @"C:\Program Files\RunLogViewer.exe",
            @"C:\runs\a;b.log",
        ]);
        Assert.Contains("-w new ", joined, StringComparison.Ordinal);
        Assert.Contains("\"codex-agent-facade job-1\"", joined, StringComparison.Ordinal);
        Assert.Contains("\"C:\\Program Files\\RunLogViewer.exe\"", joined, StringComparison.Ordinal);
        Assert.Contains("\"C:\\runs\\a\\;b.log\"", joined, StringComparison.Ordinal);
        Assert.DoesNotContain("\"C:\\runs\\a;b.log\"", joined, StringComparison.Ordinal);
    }

    [Fact]
    public void PublishedViewerWinsOverSource()
    {
        var root = Directory.CreateTempSubdirectory("caf-viewer-resolve-").FullName;
        var processDir = Path.Combine(root, "publish");
        Directory.CreateDirectory(processDir);
        var exe = Path.Combine(processDir, "RunLogViewer.exe");
        File.WriteAllText(exe, string.Empty);
        Directory.CreateDirectory(Path.Combine(root, "src"));
        File.WriteAllText(Path.Combine(root, "src", "RunLogViewer.cs"), string.Empty);
        var resolver = new RunLogViewerCommandResolver(processDir, [Path.Combine(root, "nested")]);
        var command = resolver.TryResolve(@"C:\runs\j.log", @"C:\runs\j.events.jsonl");
        Assert.NotNull(command);
        Assert.Equal(Path.GetFullPath(exe), command.FileName);
        Assert.Equal([@"C:\runs\j.log", @"C:\runs\j.events.jsonl"], command.Arguments);
    }

    [Fact]
    public void SourceViewerIsUsedWhenPublishIsMissing()
    {
        var root = Directory.CreateTempSubdirectory("caf-viewer-source-").FullName;
        var source = Path.Combine(root, "src", "RunLogViewer.cs");
        Directory.CreateDirectory(Path.GetDirectoryName(source)!);
        File.WriteAllText(source, string.Empty);
        var start = Path.Combine(root, "a", "b");
        Directory.CreateDirectory(start);
        var resolver = new RunLogViewerCommandResolver(Path.Combine(root, "empty"), [start]);
        var command = resolver.TryResolve(@"C:\runs\j.log", @"C:\runs\j.events.jsonl");
        Assert.NotNull(command);
        Assert.Equal("dotnet", command.FileName);
        Assert.Equal(
            ["run", "--file", Path.GetFullPath(source), "--verbosity", "minimal", "--", @"C:\runs\j.log", @"C:\runs\j.events.jsonl"],
            command.Arguments);
    }

    [Fact]
    public void MissingViewerReturnsNull()
    {
        var root = Directory.CreateTempSubdirectory("caf-viewer-none-").FullName;
        var resolver = new RunLogViewerCommandResolver(root, [root]);
        Assert.Null(resolver.TryResolve(@"C:\runs\j.log", @"C:\runs\j.events.jsonl"));
    }

    [Fact]
    public void DisabledViewerDoesNotStartTerminal()
    {
        var starter = new RecordingTerminalStarter();
        var launcher = CreateLauncher(enabled: false, isWindows: true, starter, ViewerCommand());
        launcher.TryLaunch("job-1", @"C:\runs\job-1.log", @"C:\runs\job-1.events.jsonl");
        Assert.Empty(starter.Commands);
    }

    [Fact]
    public void EnabledViewerStartsOneDedicatedWindow()
    {
        var starter = new RecordingTerminalStarter();
        var launcher = CreateLauncher(enabled: true, isWindows: true, starter, ViewerCommand());
        launcher.TryLaunch("job-1", @"C:\runs\job-1.log", @"C:\runs\job-1.events.jsonl");
        launcher.TryLaunch("job-2", @"C:\runs\job-2.log", @"C:\runs\job-2.events.jsonl");
        Assert.Equal(2, starter.Commands.Count);
        Assert.Equal("job-1", JobIdFromTitle(starter.Commands[0]));
        Assert.Equal("job-2", JobIdFromTitle(starter.Commands[1]));
        Assert.Equal("-w", starter.Commands[0].Arguments[0]);
        Assert.Equal("new", starter.Commands[0].Arguments[1]);
        Assert.Contains(@"C:\runs\job-1.log", starter.Commands[0].Arguments);
        Assert.Contains(@"C:\runs\job-2.events.jsonl", starter.Commands[1].Arguments);
    }

    [Fact]
    public void NonWindowsEnabledViewerDoesNotStartTerminal()
    {
        var capturing = new CapturingLogger();
        var starter = new RecordingTerminalStarter();
        var launcher = CreateLauncher(enabled: true, isWindows: false, starter, ViewerCommand(), capturing);
        launcher.TryLaunch("job-1", @"C:\runs\job-1.log", @"C:\runs\job-1.events.jsonl");
        Assert.Empty(starter.Commands);
        Assert.Contains("not used on this OS", capturing.Buffer.ToString(), StringComparison.Ordinal);
        Assert.Contains("job-1", capturing.Buffer.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void MissingViewerExecutableIsWarningAndDoesNotThrow()
    {
        var capturing = new CapturingLogger();
        var starter = new RecordingTerminalStarter();
        var launcher = CreateLauncher(enabled: true, isWindows: true, starter, command: null, capturing);
        launcher.TryLaunch("job-1", @"C:\runs\job-1.log", @"C:\runs\job-1.events.jsonl");
        Assert.Empty(starter.Commands);
        Assert.Contains("was not found", capturing.Buffer.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void TerminalStartFailureIsTracedAndDoesNotThrow()
    {
        var capturing = new CapturingLogger();
        var starter = new RecordingTerminalStarter
        {
            Exception = new InvalidOperationException("wt missing"),
        };
        var launcher = CreateLauncher(enabled: true, isWindows: true, starter, ViewerCommand(), capturing);
        launcher.TryLaunch("job-1", @"C:\runs\job-1.log", @"C:\runs\job-1.events.jsonl");
        var text = capturing.Buffer.ToString();
        Assert.Contains("wt missing", text, StringComparison.Ordinal);
        Assert.Contains("InvalidOperationException", text, StringComparison.Ordinal);
        Assert.Contains("agent job will continue", text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("completed")]
    [InlineData("failed")]
    [InlineData("cancelled")]
    public async Task ViewerExitsAfterTerminalEventAndShowsLog(string type)
    {
        using var pair = new ViewerLogPair();
        pair.AppendLog("hello from agent\n");
        var output = new StringWriter();
        var task = FastSession().RunAsync(pair.LogPath, pair.EventsPath, output, TextWriter.Null, CancellationToken.None);
        await WaitUntilAsync(() => output.ToString().Contains("hello from agent", StringComparison.Ordinal));
        pair.AppendEvents(FacadeEvent(type));
        var code = await task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(0, code);
        Assert.Contains("hello from agent", output.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ViewerShowsFinalLineWrittenBeforeTerminalEvent()
    {
        using var pair = new ViewerLogPair();
        pair.AppendLog("before\n");
        var output = new StringWriter();
        var task = FastSession().RunAsync(pair.LogPath, pair.EventsPath, output, TextWriter.Null, CancellationToken.None);
        await WaitUntilAsync(() => output.ToString().Contains("before", StringComparison.Ordinal));
        pair.AppendLog("final-line\n");
        pair.AppendEvents(FacadeEvent("completed"));
        var code = await task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(0, code);
        Assert.Contains("before", output.ToString(), StringComparison.Ordinal);
        Assert.Contains("final-line", output.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ViewerShowsRealRunLogTerminalLine()
    {
        await using var log = TestRunLogs.CreateLog();
        var output = new StringWriter();
        var task = FastSession().RunAsync(log.TextLogPath, log.EventsPath, output, TextWriter.Null, CancellationToken.None);
        log.AppendHumanFragment("assistant", "work output\n");
        await WaitUntilAsync(() => output.ToString().Contains("work output", StringComparison.Ordinal));
        log.WriteCompleted(new AgentRunResult(
            AgentFacade.GrokBuildAgent,
            "session",
            0,
            "done",
            string.Empty,
            log.RunId,
            log.EventsPath,
            log.TextLogPath));
        var code = await task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(0, code);
        var text = output.ToString();
        Assert.Contains("work output", text, StringComparison.Ordinal);
        Assert.Contains("completed exitCode=0", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task NonFacadeCompletedEventDoesNotStopViewer()
    {
        using var pair = new ViewerLogPair();
        pair.AppendLog("still-running\n");
        var output = new StringWriter();
        var task = FastSession().RunAsync(pair.LogPath, pair.EventsPath, output, TextWriter.Null, CancellationToken.None);
        await WaitUntilAsync(() => output.ToString().Contains("still-running", StringComparison.Ordinal));
        pair.AppendEvents("{\"source\":\"agent\",\"type\":\"completed\"}\n");
        pair.AppendEvents("{\"source\":\"facade\",\"type\":\"heartbeat\"}\n");
        await Task.Delay(80);
        Assert.False(task.IsCompleted);
        pair.AppendLog("after-heartbeat\n");
        pair.AppendEvents(FacadeEvent("failed"));
        var code = await task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(0, code);
        Assert.Contains("after-heartbeat", output.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task PartialTerminalLineDoesNotStopUntilComplete()
    {
        using var pair = new ViewerLogPair();
        pair.AppendLog("partial\n");
        var output = new StringWriter();
        var task = FastSession().RunAsync(pair.LogPath, pair.EventsPath, output, TextWriter.Null, CancellationToken.None);
        await WaitUntilAsync(() => output.ToString().Contains("partial", StringComparison.Ordinal));
        pair.AppendEvents("{\"source\":\"facade\",\"type\":\"comple");
        await Task.Delay(80);
        Assert.False(task.IsCompleted);
        pair.AppendEvents("ted\"}\n");
        var code = await task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(0, code);
    }

    [Fact]
    public async Task InvalidEventLineIsTracedAndViewerContinues()
    {
        using var pair = new ViewerLogPair();
        pair.AppendLog("keep\n");
        var output = new StringWriter();
        var error = new StringWriter();
        var task = FastSession().RunAsync(pair.LogPath, pair.EventsPath, output, error, CancellationToken.None);
        await WaitUntilAsync(() => output.ToString().Contains("keep", StringComparison.Ordinal));
        pair.AppendEvents("not-json\n");
        await WaitUntilAsync(() =>
        {
            var text = error.ToString();
            return text.Contains("JsonException", StringComparison.Ordinal)
                || text.Contains("JsonReaderException", StringComparison.Ordinal);
        });
        Assert.False(task.IsCompleted);
        pair.AppendEvents(FacadeEvent("cancelled"));
        Assert.Equal(0, await task.WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.Contains("keep", output.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ParallelViewersFollowSeparateLogs()
    {
        using var first = new ViewerLogPair();
        using var second = new ViewerLogPair();
        first.AppendLog("one\n");
        second.AppendLog("two\n");
        var firstOutput = new StringWriter();
        var secondOutput = new StringWriter();
        var firstTask = FastSession().RunAsync(first.LogPath, first.EventsPath, firstOutput, TextWriter.Null, CancellationToken.None);
        var secondTask = FastSession().RunAsync(second.LogPath, second.EventsPath, secondOutput, TextWriter.Null, CancellationToken.None);
        await WaitUntilAsync(() => firstOutput.ToString().Contains("one", StringComparison.Ordinal)
            && secondOutput.ToString().Contains("two", StringComparison.Ordinal));
        first.AppendEvents(FacadeEvent("completed"));
        Assert.Equal(0, await firstTask.WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.False(secondTask.IsCompleted);
        second.AppendEvents(FacadeEvent("cancelled"));
        Assert.Equal(0, await secondTask.WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.Contains("one", firstOutput.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("two", firstOutput.ToString(), StringComparison.Ordinal);
        Assert.Contains("two", secondOutput.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task CancellingViewerReturnsWithoutThrowing()
    {
        using var pair = new ViewerLogPair();
        pair.AppendLog("visible\n");
        var output = new StringWriter();
        var error = new StringWriter();
        using var cts = new CancellationTokenSource();
        var task = FastSession().RunAsync(pair.LogPath, pair.EventsPath, output, error, cts.Token);
        await WaitUntilAsync(() => output.ToString().Contains("visible", StringComparison.Ordinal));
        cts.Cancel();
        Assert.Equal(0, await task.WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.Contains("TaskCanceledException", error.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void TailHoldsIncompleteUtf8Sequence()
    {
        var path = Path.Combine(Directory.CreateTempSubdirectory("caf-utf8-").FullName, "log");
        File.WriteAllBytes(path, [0xC3]);
        var tail = new SharedTextTail(path);
        Assert.Equal(string.Empty, tail.ReadNewText());
        using (var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite))
        {
            stream.WriteByte(0xA9);
        }

        Assert.Equal("é", tail.ReadNewText());
        Assert.Equal(0, Utf8TailDecoder.CompleteLength([0xF0, 0x9F, 0x98]));
        Assert.Equal(4, Utf8TailDecoder.CompleteLength([0xF0, 0x9F, 0x98, 0x80]));
    }

    [Fact]
    public void ViewerUsageErrorReturnsNonZero()
    {
        var error = new StringWriter();
        var code = RunLogViewerProgram.RunAsync([], new StringWriter(), error, CancellationToken.None).GetAwaiter().GetResult();
        Assert.Equal(1, code);
        Assert.Contains("Usage: RunLogViewer", error.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void ViewerReadFailureReturnsNonZeroAndTraces()
    {
        var directory = Directory.CreateTempSubdirectory("caf-viewer-bad-").FullName;
        var log = Path.Combine(directory, "job.log");
        var events = Path.Combine(directory, "events.jsonl");
        File.WriteAllText(events, string.Empty);
        using var locked = new FileStream(log, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
        var error = new StringWriter();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        var code = RunLogViewerProgram.RunAsync(
            [log, events],
            new StringWriter(),
            error,
            cts.Token).GetAwaiter().GetResult();
        Assert.Equal(1, code);
        Assert.Contains("Exception", error.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task EachJobLaunchesItsOwnViewer()
    {
        var launcher = new RecordingRunLogViewerLauncher();
        var runner = new RecordingProcessRunner
        {
            Gate = NewGate(),
            Result = GrokStdout("ok"),
        };
        var service = CreateService(launcher, runner);
        var first = service.Start("req-a", Grok("a"));
        var second = service.Start("req-b", Grok("b"));
        await WaitUntilAsync(() => launcher.Count >= 2);
        Assert.Equal(2, launcher.Snapshot().Select(call => call.JobId).Distinct().Count());
        Assert.Contains(launcher.Snapshot(), call => call.JobId == first.JobId && call.TextLogPath.EndsWith(first.JobId + ".log", StringComparison.Ordinal));
        Assert.Contains(launcher.Snapshot(), call => call.JobId == second.JobId && call.EventsLogPath.EndsWith(second.JobId + ".events.jsonl", StringComparison.Ordinal));
        Assert.NotEqual(launcher.Snapshot()[0].TextLogPath, launcher.Snapshot()[1].TextLogPath);
        runner.Gate.SetResult(true);
        Assert.Equal(AgentJobStatus.Completed, (await WaitJobAsync(service, first.JobId)).Status);
        Assert.Equal(AgentJobStatus.Completed, (await WaitJobAsync(service, second.JobId)).Status);
    }

    [Fact]
    public async Task SameRequestIdLaunchesViewerOnce()
    {
        var launcher = new RecordingRunLogViewerLauncher();
        var runner = new RecordingProcessRunner
        {
            Gate = NewGate(),
            Result = GrokStdout("ok"),
        };
        var service = CreateService(launcher, runner);
        var first = service.Start("req-same", Grok("a"));
        var second = service.Start("req-same", Grok("a"));
        Assert.Equal(first.JobId, second.JobId);
        await WaitUntilAsync(() => launcher.Count >= 1);
        await Task.Delay(80);
        Assert.Equal(1, launcher.Count);
        runner.Gate.SetResult(true);
        Assert.Equal(AgentJobStatus.Completed, (await WaitJobAsync(service, first.JobId)).Status);
    }

    [Fact]
    public async Task ViewerLaunchFailureDoesNotFailJob()
    {
        var capturing = new CapturingLoggerFactory();
        var launcher = new ThrowingRunLogViewerLauncher();
        var runner = new RecordingProcessRunner { Result = GrokStdout("still-ok") };
        var service = CreateService(launcher, runner);
        using (FacadeLog.UseLoggerFactory(capturing))
        {
            var started = service.Start("req-viewer-fail", Grok("a"));
            var completed = await WaitJobAsync(service, started.JobId);
            Assert.Equal(AgentJobStatus.Completed, completed.Status);
            Assert.Equal("still-ok", completed.Result!.OutputText);
        }

        Assert.Contains("viewer failed", capturing.Logger.Buffer.ToString(), StringComparison.Ordinal);
        Assert.Contains("InvalidOperationException", capturing.Logger.Buffer.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ClosingViewerDoesNotChangeJobLifetime()
    {
        var launcher = new RecordingRunLogViewerLauncher();
        var runner = new RecordingProcessRunner
        {
            Gate = NewGate(),
            Result = GrokStdout("after-close"),
        };
        var service = CreateService(launcher, runner);
        var started = service.Start("req-close-viewer", Grok("a"));
        await WaitUntilAsync(() => launcher.Count >= 1);
        Assert.Equal(AgentJobStatus.Running, service.Get(started.JobId).Status);
        runner.Gate.SetResult(true);
        var completed = await WaitJobAsync(service, started.JobId);
        Assert.Equal(AgentJobStatus.Completed, completed.Status);
        Assert.Equal("after-close", completed.Result!.OutputText);
        Assert.Equal(1, launcher.Count);
    }

    [Fact]
    public async Task DisabledViewerLeavesJobOnTheExistingPath()
    {
        var starter = new RecordingTerminalStarter();
        var launcher = CreateLauncher(enabled: false, isWindows: true, starter, ViewerCommand());
        var runner = new RecordingProcessRunner { Result = GrokStdout("quiet") };
        var service = CreateService(launcher, runner);
        var started = service.Start("req-off", Grok("a"));
        var completed = await WaitJobAsync(service, started.JobId);
        Assert.Equal(AgentJobStatus.Completed, completed.Status);
        Assert.Empty(starter.Commands);
    }

    private static RunLogViewerSettings Load(string json, ILogger? logger = null)
    {
        return new FileRunLogViewerSettingsSource(WriteConfig(json), logger).Load();
    }

    private static string WriteConfig(string json)
    {
        var path = Path.Combine(Directory.CreateTempSubdirectory("caf-viewer-cfg-").FullName, "config.json");
        File.WriteAllText(path, json);
        return path;
    }

    private static WindowsRunLogViewerLauncher CreateLauncher(
        bool enabled,
        bool isWindows,
        RecordingTerminalStarter starter,
        RunLogViewerCommand? command,
        ILogger? logger = null)
    {
        return new WindowsRunLogViewerLauncher(
            new FixedRunLogViewerSettings(enabled),
            new FakeOperatingSystem(isWindows),
            new FixedViewerCommandResolver(command),
            starter,
            "wt.exe",
            logger);
    }

    private static RunLogViewerCommand ViewerCommand()
    {
        return new RunLogViewerCommand("RunLogViewer.exe", ["log", "events"]);
    }

    private static string JobIdFromTitle(WindowsTerminalLaunchCommand command)
    {
        var titleIndex = command.Arguments.ToList().IndexOf("--title");
        Assert.True(titleIndex >= 0);
        return command.Arguments[titleIndex + 1].Replace("codex-agent-facade ", string.Empty, StringComparison.Ordinal);
    }

    private static RunLogViewerSession FastSession()
    {
        return new RunLogViewerSession(TimeSpan.FromMilliseconds(15));
    }

    private static string FacadeEvent(string type)
    {
        return "{\"source\":\"facade\",\"type\":\"" + type + "\"}\n";
    }

    private static AgentJobService CreateService(IRunLogViewerLauncher launcher, RecordingProcessRunner runner)
    {
        var facade = new AgentFacade(
            TestCopilot.CreateDriver(runner),
            new GrokBuildDriver(runner),
            new CursorCliDriver(runner),
            new CodexCliDriver(runner),
            TestRunLogs.CreateFactory(),
            launcher);
        return new AgentJobService(facade, Directory.CreateTempSubdirectory("caf-viewer-jobs-").FullName);
    }

    private static AgentRunRequest Grok(string prompt)
    {
        return new AgentRunRequest(AgentFacade.GrokBuildAgent, prompt, Path.GetTempPath(), null, null);
    }

    private static ProcessRunResult GrokStdout(string text)
    {
        var stdout = "{\"type\":\"text\",\"data\":" + JsonSerializer.Serialize(text)
            + "}\n{\"type\":\"end\",\"sessionId\":\"aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa\"}";
        return new ProcessRunResult(0, stdout, string.Empty);
    }

    private static TaskCompletionSource<bool> NewGate()
    {
        return new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private static async Task<AgentJobSnapshot> WaitJobAsync(AgentJobService service, string jobId)
    {
        for (var i = 0; i < 200; i++)
        {
            var snapshot = service.Get(jobId);
            if (snapshot.Status != AgentJobStatus.Running)
            {
                return snapshot;
            }

            await Task.Delay(20);
        }

        throw new TimeoutException("job did not finish: " + jobId);
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        for (var i = 0; i < 200; i++)
        {
            if (condition())
            {
                return;
            }

            await Task.Delay(20);
        }

        throw new TimeoutException("condition was not met");
    }

    private sealed class ViewerLogPair : IDisposable
    {
        private readonly string _directory = Directory.CreateTempSubdirectory("caf-viewer-log-").FullName;

        public ViewerLogPair()
        {
            File.WriteAllText(LogPath, string.Empty);
            File.WriteAllText(EventsPath, string.Empty);
        }

        public string LogPath => Path.Combine(_directory, "job.log");

        public string EventsPath => Path.Combine(_directory, "job.events.jsonl");

        public void AppendLog(string text)
        {
            Append(LogPath, text);
        }

        public void AppendEvents(string text)
        {
            Append(EventsPath, text);
        }

        public void Dispose()
        {
            Directory.Delete(_directory, recursive: true);
        }

        private static void Append(string path, string text)
        {
            using var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
            var bytes = Encoding.UTF8.GetBytes(text);
            stream.Write(bytes, 0, bytes.Length);
        }
    }

    private sealed class FixedRunLogViewerSettings : IRunLogViewerSettingsSource
    {
        private readonly bool _enabled;

        public FixedRunLogViewerSettings(bool enabled)
        {
            _enabled = enabled;
        }

        public RunLogViewerSettings Load()
        {
            return new RunLogViewerSettings(_enabled);
        }
    }

    private sealed class FakeOperatingSystem : IOperatingSystemInfo
    {
        public FakeOperatingSystem(bool isWindows)
        {
            IsWindows = isWindows;
        }

        public bool IsWindows { get; }
    }

    private sealed class FixedViewerCommandResolver : IRunLogViewerCommandResolver
    {
        private readonly RunLogViewerCommand? _command;

        public FixedViewerCommandResolver(RunLogViewerCommand? command)
        {
            _command = command;
        }

        public RunLogViewerCommand? TryResolve(string textLogPath, string eventsLogPath)
        {
            if (_command is null)
            {
                return null;
            }

            return new RunLogViewerCommand(_command.FileName, [textLogPath, eventsLogPath]);
        }
    }

    private sealed class RecordingTerminalStarter : IWindowsTerminalProcessStarter
    {
        public List<WindowsTerminalLaunchCommand> Commands { get; } = [];

        public Exception? Exception { get; init; }

        public void Start(WindowsTerminalLaunchCommand command)
        {
            Commands.Add(command);
            if (Exception is not null)
            {
                throw Exception;
            }
        }
    }

    private sealed record RunLogViewerLaunch(string JobId, string TextLogPath, string EventsLogPath);

    private sealed class RecordingRunLogViewerLauncher : IRunLogViewerLauncher
    {
        private readonly object _gate = new();
        private readonly List<RunLogViewerLaunch> _calls = [];

        public int Count
        {
            get
            {
                lock (_gate)
                {
                    return _calls.Count;
                }
            }
        }

        public void TryLaunch(string jobId, string textLogPath, string eventsLogPath)
        {
            lock (_gate)
            {
                _calls.Add(new RunLogViewerLaunch(jobId, textLogPath, eventsLogPath));
            }
        }

        public IReadOnlyList<RunLogViewerLaunch> Snapshot()
        {
            lock (_gate)
            {
                return _calls.ToArray();
            }
        }
    }

    private sealed class ThrowingRunLogViewerLauncher : IRunLogViewerLauncher
    {
        public void TryLaunch(string jobId, string textLogPath, string eventsLogPath)
        {
            throw new InvalidOperationException("viewer failed");
        }
    }
}

[Collection("http-host")]
public class RunLogViewerHostTests
{
    [Fact]
    public async Task TestHostDoesNotLaunchWindowsTerminal()
    {
        await using var session = await McpHttpTestHost.StartAsync();
        var launcher = session.App.Services.GetRequiredService<IRunLogViewerLauncher>();
        Assert.Same(NullRunLogViewerLauncher.Instance, launcher);
    }
}

[Collection("global-facade-logger")]
public class AgentCliLogTests
{
    [Fact]
    public void WritesTraceWhileServerLogIsLocked()
    {
        var directory = Directory.CreateTempSubdirectory("caf-cli-log-").FullName;
        var serverLog = FacadeLogging.GetLogFilePath(directory);
        using (var locked = new FileStream(serverLog, FileMode.CreateNew, FileAccess.Write, FileShare.Read))
        {
            locked.WriteByte(1);
            locked.Flush();
            using var nlog = FacadeLogging.CreateCliNLogFactory(directory, 4242);
            using var loggerFactory = FacadeLogging.CreateLoggerFactory(nlog);
            using (FacadeLog.UseLoggerFactory(loggerFactory))
            {
                CliJson.TraceException(new InvalidOperationException("cli-trace-marker"));
            }
        }

        var text = File.ReadAllText(FacadeLogging.GetCliLogFilePath(directory, 4242));
        Assert.Contains("cli-trace-marker", text, StringComparison.Ordinal);
        Assert.Contains(nameof(InvalidOperationException), text, StringComparison.Ordinal);
        Assert.Equal(1, new FileInfo(serverLog).Length);
    }

    [Fact]
    public void PruneKeepsActiveProcessLogsAndBoundsFinishedLogs()
    {
        var directory = Directory.CreateTempSubdirectory("caf-cli-prune-").FullName;
        var serverLog = Path.Combine(directory, "server.log");
        File.WriteAllText(serverLog, "keep");
        File.WriteAllText(Path.Combine(directory, "cli.not-a-pid.log"), "keep");

        var dead = new List<int>();
        for (var candidate = 2_100_000; dead.Count < 6 && candidate < 2_200_000; candidate++)
        {
            try
            {
                using var process = Process.GetProcessById(candidate);
            }
            catch (ArgumentException)
            {
                dead.Add(candidate);
            }
        }

        Assert.Equal(6, dead.Count);
        var current = dead[0];
        var oldest = dead[^1];
        WriteCliLog(directory, current, DateTime.UtcNow);
        WriteCliLog(directory, Environment.ProcessId, DateTime.UtcNow.AddHours(-8));
        for (var index = 1; index < dead.Count; index++)
        {
            WriteCliLog(directory, dead[index], DateTime.UtcNow.AddHours(-index));
        }

        var archive = Path.Combine(directory, "cli." + oldest.ToString(System.Globalization.CultureInfo.InvariantCulture) + ".log.1");
        File.WriteAllText(archive, "archive");
        File.SetLastWriteTimeUtc(archive, DateTime.UtcNow.AddHours(-7));

        FacadeLogging.PruneCliLogs(directory, current);

        Assert.Equal("keep", File.ReadAllText(serverLog));
        Assert.Equal("keep", File.ReadAllText(Path.Combine(directory, "cli.not-a-pid.log")));
        Assert.True(File.Exists(FacadeLogging.GetCliLogFilePath(directory, current)));
        Assert.True(File.Exists(FacadeLogging.GetCliLogFilePath(directory, Environment.ProcessId)));
        Assert.False(File.Exists(FacadeLogging.GetCliLogFilePath(directory, oldest)));
        Assert.False(File.Exists(Path.Combine(directory, "cli." + oldest.ToString(System.Globalization.CultureInfo.InvariantCulture) + ".log.1")));
        var retained = Directory.GetFiles(directory, "cli.*.log")
            .Select(Path.GetFileName)
            .Count(name => name is not null
                && int.TryParse(name["cli.".Length..].Split('.')[0], System.Globalization.CultureInfo.InvariantCulture, out _));
        Assert.Equal(FacadeLogging.MaxCliLogFiles, retained);
    }

    private static void WriteCliLog(string directory, int processId, DateTime lastWriteUtc)
    {
        var path = FacadeLogging.GetCliLogFilePath(directory, processId);
        File.WriteAllText(path, "log");
        File.SetLastWriteTimeUtc(path, lastWriteUtc);
    }
}

public class AgentCliTests
{
    private const string UnitDiagnosticLogPath = @"C:\facade-cli-test\cli.4242.log";

    [Fact]
    public void TimeoutRangeMatchesWaitBounds()
    {
        Assert.Equal(AgentJobService.MinWaitTimeoutSeconds, AgentCli.MinTimeoutSeconds);
        Assert.Equal(AgentJobService.MaxWaitTimeoutSeconds, AgentCli.MaxTimeoutSeconds);
    }

    [Fact]
    public async Task RejectsArgumentsWithoutStartingAgent()
    {
        await using var writer = new StringWriter();
        var code = AgentCli.WriteInvalidArguments(writer);
        Assert.Equal(AgentCli.ExitInvalidRequest, code);
        Assert.Equal("invalid_request", FailureKind(writer.ToString()));
    }

    [Fact]
    public async Task RejectsUnknownFieldAndExtraJson()
    {
        var facade = CreateFacade(out var runner);
        var unknown = await RunAsync(facade, """{"agent":"github-copilot","prompt":"pong","working_directory":"C:\\work","request_id":"same"}""");
        Assert.Equal(AgentCli.ExitInvalidRequest, unknown.ExitCode);
        Assert.Equal("invalid_request", unknown.FailureKind);
        Assert.Equal(0, runner.CallCount);

        var extra = await RunAsync(facade, """{"agent":"github-copilot","prompt":"pong","working_directory":"C:\\work"}{"agent":"cursor"}""");
        Assert.Equal(AgentCli.ExitInvalidRequest, extra.ExitCode);
        Assert.Equal(0, runner.CallCount);
    }

    [Fact]
    public async Task CompletedResultOmitsRawStreamAndKeepsItInRunLog()
    {
        var facade = CreateFacade(out var runner);
        runner.Result = CopilotSuccess();
        var work = Path.GetTempPath();
        var completed = await RunAsync(facade, Request(new
        {
            Agent = AgentFacade.GitHubCopilotAgent,
            Prompt = "say pong",
            WorkingDirectory = work,
            Model = "gpt-5-mini",
            ReasoningEffort = "low",
        }));

        Assert.Equal(AgentCli.ExitCompleted, completed.ExitCode);
        Assert.Equal("completed", completed.Status);
        Assert.Equal("pong", completed.Root.GetProperty("result").GetProperty("outputText").GetString());
        Assert.Equal(
            TestRunLogs.RequiredArgument(runner.LastRequest!.Arguments, "--session-id"),
            completed.Root.GetProperty("result").GetProperty("sessionId").GetString());
        Assert.False(completed.Root.GetProperty("result").TryGetProperty("rawOutput", out _));
        Assert.DoesNotContain("RAW_TOOL_MARKER", completed.Text, StringComparison.Ordinal);
        var events = TestRunLogs.ReadShared(completed.Root.GetProperty("result").GetProperty("eventsLogPath").GetString()!);
        Assert.Contains("RAW_TOOL_MARKER", events, StringComparison.Ordinal);
        Assert.Contains("--model", runner.LastRequest!.Arguments);
        Assert.Contains("gpt-5-mini", runner.LastRequest.Arguments);
        Assert.Contains("--reasoning-effort", runner.LastRequest.Arguments);
        Assert.Contains("low", runner.LastRequest.Arguments);
        Assert.DoesNotContain("--resume", runner.LastRequest.Arguments);
        Assert.Equal("say pong", runner.LastRequest.StandardInputText);
    }

    [Fact]
    public async Task ContinuationPassesSessionAndCursorCodexOptions()
    {
        var facade = CreateFacade(out var runner);
        runner.Result = CopilotSuccess("sess-existing");
        var continued = await RunAsync(facade, Request(new
        {
            Agent = AgentFacade.GitHubCopilotAgent,
            Prompt = "continue",
            WorkingDirectory = Path.GetTempPath(),
            SessionId = "sess-existing",
        }));
        Assert.Equal(AgentCli.ExitCompleted, continued.ExitCode);
        Assert.Contains("--resume", runner.LastRequest!.Arguments);
        Assert.Contains("sess-existing", runner.LastRequest.Arguments);

        runner.Result = new ProcessRunResult(0,
            "{\"type\":\"system\",\"subtype\":\"init\",\"session_id\":\"c6b62c6f-7ead-4fd6-9922-e952131177ff\"}\n"
            + "{\"type\":\"assistant\",\"message\":{\"role\":\"assistant\",\"content\":[{\"type\":\"text\",\"text\":\"pong\"}]}}\n"
            + "{\"type\":\"result\",\"subtype\":\"success\",\"is_error\":false,\"result\":\"pong\",\"session_id\":\"c6b62c6f-7ead-4fd6-9922-e952131177ff\"}",
            "");
        var cursor = await RunAsync(facade, Request(new
        {
            Agent = AgentFacade.CursorAgent,
            Prompt = "pong",
            WorkingDirectory = @"D:\work",
            Model = "claude-opus-4-8",
            ReasoningEffort = "high",
            Fast = false,
        }));
        Assert.Equal(AgentCli.ExitCompleted, cursor.ExitCode);
        Assert.Contains("claude-opus-4-8-high", runner.LastRequest!.Arguments);
        Assert.DoesNotContain("[", string.Join(" ", runner.LastRequest.Arguments));

        runner.Result = new ProcessRunResult(0,
            "{\"type\":\"thread.started\",\"thread_id\":\"thread-9\"}\n"
            + "{\"type\":\"item.completed\",\"item\":{\"type\":\"agent_message\",\"text\":\"pong\"}}\n"
            + "{\"type\":\"turn.completed\"}",
            "");
        var codex = await RunAsync(facade, Request(new
        {
            Agent = AgentFacade.CodexAgent,
            Prompt = "pong",
            WorkingDirectory = @"D:\work",
            Model = "gpt-6-luna",
            ReasoningEffort = "low",
            Fast = false,
        }));
        Assert.Equal(AgentCli.ExitCompleted, codex.ExitCode);
        Assert.Contains("model_reasoning_effort=\"low\"", runner.LastRequest!.Arguments);
        Assert.Contains("service_tier=\"default\"", runner.LastRequest.Arguments);
        Assert.Contains("gpt-6-luna", runner.LastRequest.Arguments);
    }

    [Fact]
    public async Task RejectsUnsupportedFastBeforeLaunch()
    {
        var facade = CreateFacade(out var runner);
        var rejected = await RunAsync(facade, Request(new
        {
            Agent = AgentFacade.GitHubCopilotAgent,
            Prompt = "pong",
            WorkingDirectory = Path.GetTempPath(),
            Fast = true,
        }));
        Assert.Equal(AgentCli.ExitInvalidRequest, rejected.ExitCode);
        Assert.Equal("invalid_request", rejected.FailureKind);
        Assert.Equal(0, runner.CallCount);
    }

    [Fact]
    public async Task RejectsNullOrBlankSkillBeforeLaunch()
    {
        var facade = CreateFacade(out var runner);
        var directory = JsonSerializer.Serialize(Path.GetTempPath());
        foreach (var skills in new[] { "[null]", "[\"\"]", "[\"  \"]" })
        {
            var rejected = await RunAsync(
                facade,
                "{\"agent\":\"github-copilot\",\"prompt\":\"pong\",\"working_directory\":" + directory + ",\"skills\":" + skills + "}");
            Assert.Equal(AgentCli.ExitInvalidRequest, rejected.ExitCode);
            Assert.Equal("invalid_request", rejected.FailureKind);
            Assert.Contains("skill name is required.", rejected.Text, StringComparison.Ordinal);
        }

        Assert.Equal(0, runner.CallCount);
    }

    [Fact]
    public async Task FailedRunReturnsFailureWithoutRawResult()
    {
        var facade = CreateFacade(out var runner);
        runner.Result = new ProcessRunResult(7, "not-json", "boom");
        var failed = await RunAsync(facade, Request(new
        {
            Agent = AgentFacade.GitHubCopilotAgent,
            Prompt = "pong",
            WorkingDirectory = Path.GetTempPath(),
        }));
        Assert.Equal(AgentCli.ExitFailed, failed.ExitCode);
        Assert.Equal("failed", failed.Status);
        Assert.Equal("non_zero_exit", failed.FailureKind);
        Assert.Equal(AgentCli.RunFailureError(UnitDiagnosticLogPath), failed.Root.GetProperty("error").GetString());
        Assert.DoesNotContain("server log", failed.Text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("server log", AgentCli.StartupFailureError(UnitDiagnosticLogPath), StringComparison.OrdinalIgnoreCase);
        Assert.Contains(UnitDiagnosticLogPath, AgentCli.StartupFailureError(UnitDiagnosticLogPath), StringComparison.Ordinal);
        Assert.False(failed.Root.TryGetProperty("result", out var result) && result.ValueKind != JsonValueKind.Null);
        Assert.Equal(7, failed.Root.GetProperty("failure").GetProperty("exitCode").GetInt32());
        Assert.False(string.IsNullOrWhiteSpace(failed.Root.GetProperty("failure").GetProperty("eventsLogPath").GetString()));
    }

    [Fact]
    public async Task CallerCancellationAndTimeoutStopTheRun()
    {
        var facade = CreateFacade(out var runner);
        runner.Gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        var cancel = await RunAsync(facade, Request(new
        {
            Agent = AgentFacade.GitHubCopilotAgent,
            Prompt = "pong",
            WorkingDirectory = Path.GetTempPath(),
        }), cancelled.Token);
        Assert.Equal(AgentCli.ExitCancelled, cancel.ExitCode);
        Assert.Equal("cancelled", cancel.Status);

        runner.Gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var timedOut = await RunAsync(facade, Request(new
        {
            Agent = AgentFacade.GitHubCopilotAgent,
            Prompt = "pong",
            WorkingDirectory = Path.GetTempPath(),
            TimeoutSeconds = 1,
        }));
        Assert.Equal(AgentCli.ExitTimedOut, timedOut.ExitCode);
        Assert.Equal(AgentCli.StatusTimedOut, timedOut.Status);
        Assert.Equal("timeout", timedOut.FailureKind);
        Assert.False(string.IsNullOrWhiteSpace(timedOut.Root.GetProperty("recovery").GetProperty("sessionId").GetString()));
    }

    [Fact]
    public async Task FailedAndCancelledCliRunsExposeRecoveryOnlyWhenSessionBound()
    {
        var facade = CreateFacade(out var runner);
        runner.Result = new ProcessRunResult(
            4,
            "{\"type\":\"thread.started\",\"thread_id\":\"cli-thread-bound\"}\n",
            "boom");
        var failed = await RunAsync(facade, Request(new
        {
            Agent = AgentFacade.CodexAgent,
            Prompt = "fail after bind",
            WorkingDirectory = Path.GetTempPath(),
        }));
        Assert.Equal(AgentCli.ExitFailed, failed.ExitCode);
        Assert.Equal("bound", failed.Root.GetProperty("recovery").GetProperty("status").GetString());
        Assert.Equal("cli-thread-bound", failed.Root.GetProperty("recovery").GetProperty("sessionId").GetString());
        Assert.Equal(SessionBinding.EarlyStream, failed.Root.GetProperty("recovery").GetProperty("bindingSource").GetString());

        runner.Result = new ProcessRunResult(4, "not-json\n", "boom");
        var unbound = await RunAsync(facade, Request(new
        {
            Agent = AgentFacade.CodexAgent,
            Prompt = "fail before bind",
            WorkingDirectory = Path.GetTempPath(),
        }));
        Assert.Equal(AgentCli.ExitFailed, unbound.ExitCode);
        Assert.False(unbound.Root.TryGetProperty("recovery", out _));
    }

    [Fact]
    public async Task DriverMarkedArgumentExceptionReturnsExitFailedNotInvalidRequest()
    {
        var runner = new DecodingFailureProcessRunner();
        var facade = new AgentFacade(
            TestCopilot.CreateDriver(runner),
            new GrokBuildDriver(runner),
            new CursorCliDriver(runner),
            new CodexCliDriver(runner),
            TestRunLogs.CreateFactory(),
            NullRunLogViewerLauncher.Instance);
        var failed = await RunAsync(facade, Request(new
        {
            Agent = AgentFacade.CodexAgent,
            Prompt = "trigger decode error",
            WorkingDirectory = Path.GetTempPath(),
        }));
        Assert.Equal(AgentCli.ExitFailed, failed.ExitCode);
        Assert.Equal("failed", failed.Status);
        Assert.Equal("internal_error", failed.FailureKind);
        Assert.Equal(AgentCli.RunFailureError(UnitDiagnosticLogPath), failed.Root.GetProperty("error").GetString());
        Assert.Equal("bound", failed.Root.GetProperty("recovery").GetProperty("status").GetString());
        Assert.Equal("bound-on-decode-error", failed.Root.GetProperty("recovery").GetProperty("sessionId").GetString());
    }

    private sealed class DecodingFailureProcessRunner : IProcessRunner
    {
        public Task<ProcessRunResult> RunAsync(ProcessRunRequest request, CancellationToken cancellationToken)
        {
            request.OnProcessStarted?.Invoke(new StubProcessLifetime());
            request.StdoutLineCallback?.Invoke("{\"type\":\"thread.started\",\"thread_id\":\"bound-on-decode-error\"}");
            throw new DecoderFallbackException("Unable to translate bytes [9D] at index 13 from specified code page to Unicode.");
        }
    }

    private static ProcessRunResult CopilotSuccess(string sessionId = "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa")
    {
        return new ProcessRunResult(
            0,
            "{\"type\":\"assistant.turn_start\"}\n"
            + "{\"type\":\"assistant.message\",\"data\":{\"content\":\"pong\"}}\n"
            + "{\"type\":\"tool\",\"name\":\"RAW_TOOL_MARKER\"}\n"
            + "{\"type\":\"assistant.turn_end\"}\n"
            + "{\"type\":\"result\",\"sessionId\":\"" + sessionId + "\"}\n",
            "");
    }

    private static AgentFacade CreateFacade(out RecordingProcessRunner runner)
    {
        runner = new RecordingProcessRunner();
        return new AgentFacade(
            TestCopilot.CreateDriver(runner),
            new GrokBuildDriver(runner),
            new CursorCliDriver(runner),
            new CodexCliDriver(runner),
            TestRunLogs.CreateFactory(),
            NullRunLogViewerLauncher.Instance);
    }

    private static string Request(object payload)
    {
        return JsonSerializer.Serialize(payload, new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        });
    }

    private static async Task<CliJsonResult> RunAsync(AgentFacade facade, string json, CancellationToken cancellationToken = default)
    {
        await using var writer = new StringWriter();
        var code = await AgentCli.ExecuteAsync(facade, json, writer, cancellationToken, UnitDiagnosticLogPath);
        var text = writer.ToString();
        using var document = JsonDocument.Parse(text);
        return new CliJsonResult(code, text, document.RootElement.Clone());
    }

    private static string? FailureKind(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.GetProperty("failure").GetProperty("kind").GetString();
    }

    private sealed record CliJsonResult(int ExitCode, string Text, JsonElement Root)
    {
        public string? Status => Root.GetProperty("status").GetString();

        public string? FailureKind => Root.TryGetProperty("failure", out var failure) && failure.ValueKind == JsonValueKind.Object
            ? failure.GetProperty("kind").GetString()
            : null;
    }
}

public class AgentCliProcessTests
{
    private static readonly SemaphoreSlim PublishGate = new(1, 1);
    private static PublishedTools? Published;

    [Fact]
    public async Task CallerProcessReceivesNewAndContinuedResults()
    {
        var tools = await PublishAsync();
        var created = await RunAsync(tools, AgentFacade.GitHubCopilotAgent, "say pong", sessionId: null, model: "gpt-5-mini", reasoningEffort: "low");
        Assert.Equal(AgentCli.ExitCompleted, created.ExitCode);
        Assert.Equal(string.Empty, created.StandardError);
        Assert.Equal("pong", created.ResultText);
        Assert.DoesNotContain("RAW_TOOL_MARKER", created.StandardOutput, StringComparison.Ordinal);
        Assert.Contains("RAW_TOOL_MARKER", await File.ReadAllTextAsync(created.EventsLogPath), StringComparison.Ordinal);
        Assert.DoesNotContain("--resume", created.Arguments);
        Assert.Contains("--model", created.Arguments);
        Assert.Contains("gpt-5-mini", created.Arguments);
        Assert.Equal("say pong", created.StandardInput);
        Assert.False(Directory.Exists(Path.Combine(created.Home, ".codex-agent-facade", "jobs")));

        var continued = await RunAsync(tools, AgentFacade.GitHubCopilotAgent, "continue", sessionId: "sess-copilot");
        Assert.Equal(AgentCli.ExitCompleted, continued.ExitCode);
        Assert.Contains("--resume", continued.Arguments);
        Assert.Contains("sess-copilot", continued.Arguments);
    }

    [Fact]
    public async Task PassesCursorGrokAndCodexOptionsThroughTheProcess()
    {
        var tools = await PublishAsync();
        var cursor = await RunAsync(
            tools,
            AgentFacade.CursorAgent,
            "pong",
            sessionId: null,
            model: "claude-opus-4-8",
            reasoningEffort: "high",
            fast: false);
        Assert.Equal(AgentCli.ExitCompleted, cursor.ExitCode);
        Assert.Contains("claude-opus-4-8-high", cursor.Arguments);
        Assert.DoesNotContain("[", string.Join(" ", cursor.Arguments));
        Assert.Equal("pong", cursor.ResultText);

        var grok = await RunAsync(
            tools,
            AgentFacade.GrokBuildAgent,
            "pong",
            sessionId: "22222222-2222-2222-2222-222222222222",
            model: "grok-4.6",
            reasoningEffort: "high");
        Assert.Equal(AgentCli.ExitCompleted, grok.ExitCode);
        Assert.Contains("--resume", grok.Arguments);
        Assert.Contains("grok-4.6", grok.Arguments);
        Assert.Contains("--reasoning-effort", grok.Arguments);
        Assert.Equal("pong", grok.ResultText);

        var codex = await RunAsync(
            tools,
            AgentFacade.CodexAgent,
            "pong",
            sessionId: "thread-keep",
            model: "gpt-6-luna",
            reasoningEffort: "low",
            fast: false,
            environment: new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["FAKE_AGENT_THREAD_ID"] = "thread-keep",
            });
        Assert.Equal(AgentCli.ExitCompleted, codex.ExitCode);
        Assert.Contains("resume", codex.Arguments);
        Assert.Contains("thread-keep", codex.Arguments);
        Assert.Contains("service_tier=\"default\"", codex.Arguments);
        Assert.Contains("model_reasoning_effort=\"low\"", codex.Arguments);
        Assert.Equal("pong", codex.StandardInput);
    }

    [Fact]
    public async Task ReportsFailureTimeoutAndKill()
    {
        var tools = await PublishAsync();
        var invalid = await RunAsync(tools, AgentFacade.GitHubCopilotAgent, "pong", sessionId: null, fast: true);
        Assert.Equal(AgentCli.ExitInvalidRequest, invalid.ExitCode);
        Assert.Equal("invalid_request", invalid.FailureKind);
        Assert.False(File.Exists(Path.Combine(invalid.Capture, "pid.txt")));

        var failed = await RunAsync(
            tools,
            AgentFacade.GitHubCopilotAgent,
            "pong",
            sessionId: null,
            environment: new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["FAKE_AGENT_EXIT_CODE"] = "7",
            });
        Assert.Equal(AgentCli.ExitFailed, failed.ExitCode);
        Assert.Equal("non_zero_exit", failed.FailureKind);
        Assert.Equal(7, failed.FailureExitCode);
        var diagnosticLog = FacadeLogging.GetCliLogFilePath(
            Path.Combine(failed.Home, ".codex-agent-facade"),
            failed.CliProcessId);
        using (var failedJson = JsonDocument.Parse(failed.StandardOutput))
        {
            Assert.Equal(AgentCli.RunFailureError(diagnosticLog), failedJson.RootElement.GetProperty("error").GetString());
        }

        Assert.DoesNotContain("server log", failed.StandardOutput, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(string.Empty, failed.StandardError);
        var trace = await File.ReadAllTextAsync(diagnosticLog);
        Assert.Contains(nameof(InvalidOperationException), trace, StringComparison.Ordinal);

        var timedOut = await RunAsync(
            tools,
            AgentFacade.GitHubCopilotAgent,
            "pong",
            sessionId: null,
            timeoutSeconds: 5,
            environment: new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["FAKE_AGENT_SLEEP_MS"] = "60000",
            });
        Assert.Equal(AgentCli.ExitTimedOut, timedOut.ExitCode);
        Assert.Equal("timeout", timedOut.FailureKind);
        Assert.False(await WaitUntilDeadAsync(timedOut.AgentPid));

        var killed = await RunAndKillAsync(tools);
        Assert.False(await WaitUntilDeadAsync(killed));
    }

    [Fact]
    public async Task WritesSeparateTracesWhileServerLogIsLocked()
    {
        var tools = await PublishAsync();
        var home = Directory.CreateTempSubdirectory("caf-cli-home-").FullName;
        var logDirectory = Path.Combine(home, ".codex-agent-facade");
        Directory.CreateDirectory(logDirectory);
        var serverLog = Path.Combine(logDirectory, "server.log");
        await using var locked = new FileStream(serverLog, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
        locked.WriteByte(1);
        await locked.FlushAsync();
        var first = StartAsync(
            tools,
            "{",
            [],
            Merge(home, Directory.CreateTempSubdirectory("caf-cli-capture-").FullName, null),
            CancellationToken.None);
        var second = StartAsync(
            tools,
            "{",
            [],
            Merge(home, Directory.CreateTempSubdirectory("caf-cli-capture-").FullName, null),
            CancellationToken.None);
        var results = await Task.WhenAll(first, second);
        Assert.All(results, result =>
        {
            Assert.Equal(AgentCli.ExitInvalidRequest, result.ExitCode);
            Assert.Equal("invalid_request", result.FailureKind);
        });
        var cliLogs = Directory.GetFiles(logDirectory, "cli.*.log");
        Assert.Equal(2, cliLogs.Length);
        foreach (var path in cliLogs)
        {
            var text = await File.ReadAllTextAsync(path);
            Assert.Contains(nameof(JsonException), text, StringComparison.Ordinal);
        }

        Assert.Equal(1, new FileInfo(serverLog).Length);
    }

    [Fact]
    public async Task ReportsControlledErrorWhenDiagnosticLogCannotBeCreated()
    {
        var tools = await PublishAsync();
        var blockedHome = Path.Combine(Path.GetTempPath(), "caf-cli-file-home-" + Guid.NewGuid().ToString("N"));
        await File.WriteAllTextAsync(blockedHome, "not-a-directory");
        var result = await StartAsync(
            tools,
            "{}",
            [],
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["USERPROFILE"] = blockedHome,
            },
            CancellationToken.None);
        Assert.Equal(AgentCli.ExitFailed, result.ExitCode);
        Assert.Contains(nameof(IOException), result.StandardError, StringComparison.Ordinal);
        Assert.Contains(AgentCli.DiagnosticLogUnavailableError, result.StandardError, StringComparison.Ordinal);
        Assert.DoesNotContain("server log", result.StandardError, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(string.Empty, result.StandardOutput.Trim());
    }

    [Fact]
    public async Task RejectsCommandLineArguments()
    {
        var tools = await PublishAsync();
        var result = await StartAsync(tools, "ignored", ["--help"], new Dictionary<string, string>(StringComparer.Ordinal), CancellationToken.None);
        Assert.Equal(AgentCli.ExitInvalidRequest, result.ExitCode);
        Assert.Equal("invalid_request", result.FailureKind);
    }

    private static async Task<int> RunAndKillAsync(PublishedTools tools)
    {
        var home = Directory.CreateTempSubdirectory("caf-cli-home-").FullName;
        var capture = Directory.CreateTempSubdirectory("caf-cli-capture-").FullName;
        var work = Directory.CreateTempSubdirectory("caf-cli-work-").FullName;
        var json = Request(new
        {
            Agent = AgentFacade.GitHubCopilotAgent,
            Prompt = "sleep",
            WorkingDirectory = work,
        });
        using var process = StartProcess(tools, home, capture, json, new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["FAKE_AGENT_SLEEP_MS"] = "60000",
        }, []);
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        await process.StandardInput.WriteAsync(json);
        process.StandardInput.Close();
        var pid = await WaitForPidAsync(capture, process);
        process.Kill(entireProcessTree: false);
        await process.WaitForExitAsync();
        _ = await stdout;
        _ = await stderr;
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (IsProcessAlive(pid) && DateTime.UtcNow < deadline)
        {
            await Task.Delay(50);
        }

        return pid;
    }

    private static async Task<bool> WaitUntilDeadAsync(int pid)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (DateTime.UtcNow < deadline)
        {
            if (!IsProcessAlive(pid))
            {
                return false;
            }

            await Task.Delay(50);
        }

        return IsProcessAlive(pid);
    }

    private static async Task<ProcessObservation> RunAsync(
        PublishedTools tools,
        string agent,
        string prompt,
        string? sessionId,
        string? model = null,
        string? reasoningEffort = null,
        bool? fast = null,
        int? timeoutSeconds = null,
        IReadOnlyDictionary<string, string>? environment = null)
    {
        var home = Directory.CreateTempSubdirectory("caf-cli-home-").FullName;
        var capture = Directory.CreateTempSubdirectory("caf-cli-capture-").FullName;
        var work = Directory.CreateTempSubdirectory("caf-cli-work-").FullName;
        var json = Request(new
        {
            Agent = agent,
            Prompt = prompt,
            WorkingDirectory = work,
            SessionId = sessionId,
            Model = model,
            ReasoningEffort = reasoningEffort,
            Fast = fast,
            TimeoutSeconds = timeoutSeconds,
        });
        var result = await StartAsync(tools, json, [], Merge(home, capture, environment), CancellationToken.None);
        result.Home = home;
        result.Capture = capture;
        if (File.Exists(Path.Combine(capture, "args.json")))
        {
            result.Arguments = JsonSerializer.Deserialize<string[]>(await File.ReadAllTextAsync(Path.Combine(capture, "args.json"))) ?? [];
        }

        if (File.Exists(Path.Combine(capture, "stdin.txt")))
        {
            result.StandardInput = await File.ReadAllTextAsync(Path.Combine(capture, "stdin.txt"));
        }

        if (File.Exists(Path.Combine(capture, "pid.txt")))
        {
            result.AgentPid = int.Parse(await File.ReadAllTextAsync(Path.Combine(capture, "pid.txt")), System.Globalization.CultureInfo.InvariantCulture);
        }

        return result;
    }

    private static Dictionary<string, string> Merge(string home, string capture, IReadOnlyDictionary<string, string>? extra)
    {
        var environment = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["USERPROFILE"] = home,
            ["FAKE_AGENT_CAPTURE"] = capture,
        };
        if (extra is not null)
        {
            foreach (var pair in extra)
            {
                environment[pair.Key] = pair.Value;
            }
        }

        return environment;
    }

    private static async Task<ProcessObservation> StartAsync(
        PublishedTools tools,
        string json,
        string[] arguments,
        IReadOnlyDictionary<string, string> environment,
        CancellationToken cancellationToken)
    {
        var home = environment.TryGetValue("USERPROFILE", out var configuredHome)
            ? configuredHome
            : Directory.CreateTempSubdirectory("caf-cli-home-").FullName;
        var capture = environment.TryGetValue("FAKE_AGENT_CAPTURE", out var configuredCapture)
            ? configuredCapture
            : Directory.CreateTempSubdirectory("caf-cli-capture-").FullName;
        using var process = StartProcess(tools, home, capture, json, environment, arguments);
        var stdoutTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var stderrTask = process.StandardError.ReadToEndAsync(cancellationToken);
        if (arguments.Length == 0)
        {
            await process.StandardInput.WriteAsync(json.AsMemory(), cancellationToken);
            process.StandardInput.Close();
        }

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
        await process.WaitForExitAsync(linked.Token);
        var observation = new ProcessObservation
        {
            ExitCode = process.ExitCode,
            CliProcessId = process.Id,
            StandardOutput = await stdoutTask,
            StandardError = await stderrTask,
            Home = home,
            Capture = capture,
        };
        if (observation.ExitCode == AgentCli.ExitCompleted)
        {
            using var document = JsonDocument.Parse(observation.StandardOutput);
            observation.ResultText = document.RootElement.GetProperty("result").GetProperty("outputText").GetString();
            observation.EventsLogPath = document.RootElement.GetProperty("result").GetProperty("eventsLogPath").GetString() ?? string.Empty;
        }
        else if (!string.IsNullOrWhiteSpace(observation.StandardOutput))
        {
            using var document = JsonDocument.Parse(observation.StandardOutput);
            observation.FailureKind = document.RootElement.GetProperty("failure").GetProperty("kind").GetString();
            if (document.RootElement.GetProperty("failure").TryGetProperty("exitCode", out var exitCode)
                && exitCode.ValueKind == JsonValueKind.Number)
            {
                observation.FailureExitCode = exitCode.GetInt32();
            }
        }

        return observation;
    }

    private static Process StartProcess(
        PublishedTools tools,
        string home,
        string capture,
        string json,
        IReadOnlyDictionary<string, string> environment,
        string[] arguments)
    {
        var start = new ProcessStartInfo(tools.CliPath)
        {
            WorkingDirectory = capture,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
            StandardErrorEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
        };
        foreach (var argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        WriteCopilotConfig(home, tools);
        start.Environment["PATH"] = tools.FakeBin + Path.PathSeparator + Environment.GetEnvironmentVariable("PATH");
        start.Environment["USERPROFILE"] = home;
        start.Environment["FAKE_AGENT_CAPTURE"] = capture;
        foreach (var pair in environment)
        {
            start.Environment[pair.Key] = pair.Value;
        }

        return Process.Start(start) ?? throw new InvalidOperationException("Failed to start the CLI.");
    }

    private static void WriteCopilotConfig(string home, PublishedTools tools)
    {
        // 診断ログを作れない試験は USERPROFILE をファイルにする。設定は書けないので CLI の失敗に任せる。
        if (!Directory.Exists(home))
        {
            return;
        }

        var copilotDirectory = tools.FakeBin.Split(Path.PathSeparator)[0];
        var executable = Path.Combine(copilotDirectory, OperatingSystem.IsWindows() ? "copilot.exe" : "copilot");
        var directory = Path.Combine(home, ".codex-agent-facade");
        Directory.CreateDirectory(directory);
        File.WriteAllText(
            Path.Combine(directory, FacadeUserConfig.FileName),
            JsonSerializer.Serialize(new Dictionary<string, Dictionary<string, string>>
            {
                ["githubCopilot"] = new Dictionary<string, string> { ["executable"] = executable },
            }));
    }

    private static async Task<int> WaitForPidAsync(string capture, Process process)
    {
        var path = Path.Combine(capture, "pid.txt");
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (DateTime.UtcNow < deadline)
        {
            if (File.Exists(path))
            {
                return int.Parse(await File.ReadAllTextAsync(path), System.Globalization.CultureInfo.InvariantCulture);
            }

            if (process.HasExited)
            {
                throw new InvalidOperationException("CLI exited before the fake agent wrote a pid. exit=" + process.ExitCode);
            }

            await Task.Delay(50);
        }

        throw new TimeoutException("Fake agent did not write a pid.");
    }

    private static bool IsProcessAlive(int pid)
    {
        try
        {
            var process = Process.GetProcessById(pid);
            return !process.HasExited;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    private static string Request(object payload)
    {
        return JsonSerializer.Serialize(payload, new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        });
    }

    private static async Task<PublishedTools> PublishAsync()
    {
        await PublishGate.WaitAsync();
        try
        {
            if (Published is not null)
            {
                return Published;
            }

            var root = LocateRepoRoot();
            var output = Directory.CreateTempSubdirectory("caf-cli-publish-").FullName;
            var fake = Path.Combine(output, "fake");
            Directory.CreateDirectory(fake);
            await PublishTool(root, Path.Combine(root, "src", "CodexAgentFacadeCli.cs"), Path.Combine(output, "cli"), null);
            await PublishTool(root, Path.Combine(root, "tests", "fakes", "agent-stub.cs"), Path.Combine(fake, "copilot"), "copilot");
            await PublishTool(root, Path.Combine(root, "tests", "fakes", "agent-stub.cs"), Path.Combine(fake, "grok"), "grok");
            await PublishTool(root, Path.Combine(root, "tests", "fakes", "agent-stub.cs"), Path.Combine(fake, "codex"), "codex");
            await PublishTool(root, Path.Combine(root, "tests", "fakes", "agent-stub.cs"), Path.Combine(fake, "cursor"), "cursor-stub");
            await File.WriteAllTextAsync(Path.Combine(fake, "cursor", "cursor-agent.ps1"), """
                & "$PSScriptRoot\cursor-stub.exe" @args
                exit $LASTEXITCODE
                """);
            Published = new PublishedTools(
                Path.Combine(output, "cli", "CodexAgentFacadeCli.exe"),
                string.Join(Path.PathSeparator, Path.Combine(fake, "copilot"), Path.Combine(fake, "grok"), Path.Combine(fake, "codex"), Path.Combine(fake, "cursor")));
            return Published;
        }
        finally
        {
            PublishGate.Release();
        }
    }

    private static async Task PublishTool(string root, string source, string output, string? assemblyName)
    {
        var arguments = "publish \"" + source + "\" -c Release --self-contained false -o \"" + output + "\" --nologo";
        if (!string.IsNullOrWhiteSpace(assemblyName))
        {
            arguments += " -p:AssemblyName=" + assemblyName;
        }

        using var process = Process.Start(new ProcessStartInfo("dotnet", arguments)
        {
            WorkingDirectory = root,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        }) ?? throw new InvalidOperationException("Failed to start dotnet publish.");
        var stdout = await process.StandardOutput.ReadToEndAsync();
        var stderr = await process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException("dotnet publish failed (" + process.ExitCode + "): " + stderr + stdout);
        }
    }

    private static string LocateRepoRoot([CallerFilePath] string? callerFile = null)
    {
        var seeds = new List<string> { Directory.GetCurrentDirectory() };
        if (!string.IsNullOrEmpty(callerFile))
        {
            var testsDir = Path.GetDirectoryName(callerFile);
            if (!string.IsNullOrEmpty(testsDir))
            {
                seeds.Add(Path.GetFullPath(Path.Combine(testsDir, "..")));
            }
        }

        foreach (var seed in seeds)
        {
            for (var dir = new DirectoryInfo(seed); dir is not null; dir = dir.Parent)
            {
                if (File.Exists(Path.Combine(dir.FullName, "src", "CodexAgentFacadeCli.cs")))
                {
                    return dir.FullName;
                }
            }
        }

        throw new InvalidOperationException("Could not locate repository root.");
    }

    private sealed record PublishedTools(string CliPath, string FakeBin);

    private sealed class ProcessObservation
    {
        public int ExitCode { get; set; }
        public int CliProcessId { get; set; }
        public string StandardOutput { get; set; } = string.Empty;
        public string StandardError { get; set; } = string.Empty;
        public string Home { get; set; } = string.Empty;
        public string Capture { get; set; } = string.Empty;
        public string? ResultText { get; set; }
        public string EventsLogPath { get; set; } = string.Empty;
        public string? FailureKind { get; set; }
        public int? FailureExitCode { get; set; }
        public string[] Arguments { get; set; } = [];
        public string StandardInput { get; set; } = string.Empty;
        public int AgentPid { get; set; }
    }
}

/// <summary>
/// 実 Grok Build CLI を使う opt-in 試験。CI では走らない。
/// 再実行: <c>$env:CODEX_AGENT_FACADE_GROK_LIVE='1'; dotnet run --file tests/CodexAgentFacade.Tests.cs</c>
/// ログイン済みの grok、モデル grok-4.7、user skill dotnet-file-based-apps が必要。
/// MCP host はプロセス共通 logger を入れ替えるため、他の host 試験と同じ collection で直列化する。
/// </summary>
[Collection("http-host")]
public class GrokBuildLiveTests
{
    private const string LiveEnvironmentVariable = "CODEX_AGENT_FACADE_GROK_LIVE";

    [Fact]
    public async Task LiveHeadlessMcpAndCliContract()
    {
        Assert.SkipUnless(
            string.Equals(Environment.GetEnvironmentVariable(LiveEnvironmentVariable), "1", StringComparison.Ordinal),
            "Set " + LiveEnvironmentVariable + "=1 to run the live Grok Build CLI test.");

        var root = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "caf-grok-live",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        var runs = Path.Combine(root, "runs");
        Directory.CreateDirectory(runs);
        var logs = new AgentRunLogFactory(runs, TimeProvider.System);
        var facade = new AgentFacade(
            new GitHubCopilotDriver(new ProcessRunner()),
            new GrokBuildDriver(new ProcessRunner()),
            new CursorCliDriver(new ProcessRunner()),
            new CodexCliDriver(new ProcessRunner()),
            logs);

        var driverDir = Path.Combine(root, "driver");
        Directory.CreateDirectory(driverDir);
        await AssertGrokFailureAsync(
            facade,
            Request(driverDir, "Reply with exactly the word pong. Do not use tools.", model: "not-a-real-model"),
            "non_zero_exit");
        await AssertGrokFailureAsync(
            facade,
            Request(driverDir, "Reply with exactly the word pong. Do not use tools.", model: "grok-4.7", effort: "none"),
            "non_zero_exit");

        var started = await RunLiveAsync(
            facade,
            Request(driverDir, "Reply with exactly the word pong. Do not use tools.", model: "grok-4.7", effort: "low"));
        Assert.Contains("pong", started.OutputText, StringComparison.OrdinalIgnoreCase);
        Assert.False(string.IsNullOrWhiteSpace(started.SessionId));
        Assert.Contains(Path.GetFileName(driverDir), started.RawOutput, StringComparison.OrdinalIgnoreCase);
        AssertApplied(driverDir, started.SessionId, "grok-4.7", "low");
        AssertRunLog(started, "grok-4.7", "low", alwaysApprove: true);

        var continued = await RunLiveAsync(
            facade,
            Request(driverDir, "Reply with exactly the word pingpong. Do not use tools.", model: "grok-4.7", effort: "low", sessionId: started.SessionId));
        Assert.Equal(started.SessionId, continued.SessionId);
        Assert.Contains("pingpong", continued.OutputText, StringComparison.OrdinalIgnoreCase);
        AssertApplied(driverDir, continued.SessionId, "grok-4.7", "low");

        var skillDir = Path.Combine(root, "skill");
        Directory.CreateDirectory(skillDir);
        var skill = await RunLiveAsync(
            facade,
            Request(
                skillDir,
                "State only the exact NuGet directive token required by the invoked skill. Do not modify files. Do not use tools.",
                model: "grok-4.7",
                skills: ["$dotnet-file-based-apps"]));
        Assert.Contains("#:package", skill.OutputText, StringComparison.Ordinal);

        var quietDir = Path.Combine(root, "no-approve");
        Directory.CreateDirectory(quietDir);
        var quiet = await RunLiveAsync(
            facade,
            Request(quietDir, "Reply with exactly the word pong. Do not use tools.", autoApprove: false));
        Assert.Contains("pong", quiet.OutputText, StringComparison.OrdinalIgnoreCase);
        AssertRunLog(quiet, model: null, effort: null, alwaysApprove: false);

        await AssertMcpAsync(root, logs);
        await AssertCliAsync(root, runs);
    }

    private static AgentRunRequest Request(
        string directory,
        string prompt,
        string? model = null,
        string? effort = null,
        string? sessionId = null,
        bool autoApprove = true,
        IReadOnlyList<string>? skills = null)
    {
        return new AgentRunRequest(
            AgentFacade.GrokBuildAgent,
            prompt,
            directory,
            sessionId,
            skills,
            autoApprove,
            model,
            effort);
    }

    private static async Task<AgentRunResult> RunLiveAsync(AgentFacade facade, AgentRunRequest request)
    {
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        return await facade.RunAsync(request, onStdoutLine: null, cancellation.Token);
    }

    private static async Task AssertGrokFailureAsync(AgentFacade facade, AgentRunRequest request, string kind)
    {
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => facade.RunAsync(request, onStdoutLine: null, cancellation.Token));
        Assert.Equal(kind, ex.Data[CliJson.FailureKindKey]);
    }

    private static void AssertApplied(string workingDirectory, string sessionId, string model, string effort)
    {
        var encoded = Uri.EscapeDataString(workingDirectory);
        var path = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            ".grok",
            "sessions",
            encoded,
            sessionId,
            "summary.json");
        Assert.True(File.Exists(path), path);
        using var document = JsonDocument.Parse(File.ReadAllText(path));
        Assert.Equal(model, document.RootElement.GetProperty("current_model_id").GetString());
        Assert.Equal(effort, document.RootElement.GetProperty("reasoning_effort").GetString());
    }

    private static void AssertRunLog(AgentRunResult result, string? model, string? effort, bool alwaysApprove)
    {
        Assert.True(File.Exists(result.EventsLogPath));
        Assert.True(File.Exists(result.TextLogPath));
        var events = TestRunLogs.ReadShared(result.EventsLogPath);
        var text = TestRunLogs.ReadShared(result.TextLogPath);
        Assert.Contains(result.SessionId, text, StringComparison.Ordinal);
        Assert.Contains("assistant:", text, StringComparison.Ordinal);
        if (alwaysApprove)
        {
            Assert.Contains("--always-approve", events, StringComparison.Ordinal);
        }
        else
        {
            Assert.DoesNotContain("--always-approve", events, StringComparison.Ordinal);
        }

        if (model is not null)
        {
            Assert.Contains("\"--model\"", events, StringComparison.Ordinal);
            Assert.Contains(model, events, StringComparison.Ordinal);
        }

        if (effort is not null)
        {
            Assert.Contains("\"--reasoning-effort\"", events, StringComparison.Ordinal);
            Assert.Contains(effort, events, StringComparison.Ordinal);
        }
    }

    private static async Task AssertMcpAsync(string root, AgentRunLogFactory logs)
    {
        var directory = Path.Combine(root, "mcp");
        Directory.CreateDirectory(directory);
        var token = "live-token-" + Guid.NewGuid().ToString("N");
        var app = McpHttpHost.Create(
            [],
            new McpHttpHostOptions
            {
                Token = token,
                Port = 0,
                ProcessRunner = new ProcessRunner(),
                RunLogFactory = logs,
                JobStoreDirectory = Path.Combine(root, "jobs"),
                ServerLogDirectory = Path.Combine(root, "server-log"),
                RunLogViewerLauncher = NullRunLogViewerLauncher.Instance,
            });
        await app.StartAsync();
        string? jobId = null;
        try
        {
            var transport = new HttpClientTransport(new HttpClientTransportOptions
            {
                Endpoint = McpHttpHost.GetMcpEndpoint(app),
                TransportMode = HttpTransportMode.StreamableHttp,
                AdditionalHeaders = new Dictionary<string, string>
                {
                    ["Authorization"] = "Bearer " + token,
                },
                EnableStandaloneGetStream = false,
            });
            await using var client = await McpClient.CreateAsync(transport);
            var startedCall = await client.CallToolAsync("start_agent", new Dictionary<string, object?>
            {
                ["request_id"] = "grok-live-mcp",
                ["agent"] = AgentFacade.GrokBuildAgent,
                ["prompt"] = "Reply with exactly the word pong. Do not use tools.",
                ["working_directory"] = directory,
                ["auto_approve"] = true,
                ["model"] = "grok-4.7",
                ["reasoning_effort"] = "low",
            });
            var startedText = string.Concat(startedCall.Content.OfType<TextContentBlock>().Select(block => block.Text));
            Assert.True(startedCall.IsError != true, startedText);
            var started = JsonSerializer.Deserialize<AgentJobPublicSnapshot>(startedText, AgentJson.Options);
            Assert.NotNull(started);
            jobId = started!.JobId;
            var waitedCall = await client.CallToolAsync("wait_agent_job", new Dictionary<string, object?>
            {
                ["job_id"] = jobId,
                ["timeout_seconds"] = 180,
            });
            var waitedText = string.Concat(waitedCall.Content.OfType<TextContentBlock>().Select(block => block.Text));
            Assert.True(waitedCall.IsError != true, waitedText);
            var waited = JsonSerializer.Deserialize<AgentJobPublicSnapshot>(waitedText, AgentJson.Options);
            Assert.NotNull(waited);
            Assert.Equal(AgentJobStatus.Completed, waited!.Status);
            Assert.Contains("pong", waited.Result!.OutputText, StringComparison.OrdinalIgnoreCase);
            AssertApplied(directory, waited.Result.SessionId, "grok-4.7", "low");
        }
        finally
        {
            try
            {
                if (jobId is not null)
                {
                    app.Services.GetRequiredService<AgentJobService>().Cancel(jobId);
                }
            }
            finally
            {
                await app.StopAsync();
                await app.DisposeAsync();
            }
        }
    }

    private static async Task AssertCliAsync(string root, string runs)
    {
        var directory = Path.Combine(root, "cli");
        Directory.CreateDirectory(directory);
        var cliHome = Path.Combine(root, "cli-home");
        Directory.CreateDirectory(cliHome);
        JunctionToRealProfile(cliHome, ".grok");
        JunctionToRealProfile(cliHome, ".agents");
        var repo = FindRepoRoot();
        var psi = new ProcessStartInfo
        {
            FileName = "dotnet",
            WorkingDirectory = repo,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        psi.ArgumentList.Add("run");
        psi.ArgumentList.Add("--file");
        psi.ArgumentList.Add(Path.Combine(repo, "src", "CodexAgentFacadeCli.cs"));
        psi.Environment["USERPROFILE"] = cliHome;
        psi.Environment[AgentRunLogFactory.LogDirectoryEnvironmentVariable] = runs;
        using var process = new Process { StartInfo = psi };
        Assert.True(process.Start());
        var request = JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["agent"] = AgentFacade.GrokBuildAgent,
            ["prompt"] = "Reply with exactly the word pong. Do not use tools.",
            ["working_directory"] = directory,
            ["auto_approve"] = true,
            ["model"] = "grok-4.7",
            ["reasoning_effort"] = "low",
            ["timeout_seconds"] = 180,
        });
        await process.StandardInput.WriteAsync(request);
        process.StandardInput.Close();
        var stdoutTask = process.StandardOutput.ReadToEndAsync();
        var stderrTask = process.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(4));
        try
        {
            await process.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException ex)
        {
            CliJson.TraceException(ex);
            process.Kill(entireProcessTree: true);
            throw new TimeoutException("CodexAgentFacadeCli did not exit. stderr: " + await stderrTask, ex);
        }

        var stdout = await stdoutTask;
        var stderr = await stderrTask;
        Assert.Equal(0, process.ExitCode);
        var line = stdout.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries).LastOrDefault(text => text.TrimStart().StartsWith("{", StringComparison.Ordinal));
        Assert.False(string.IsNullOrWhiteSpace(line), stdout + stderr);
        var response = JsonSerializer.Deserialize<AgentCliResponse>(line, AgentJson.Options);
        Assert.NotNull(response);
        Assert.Equal(AgentJobStatus.Completed, response!.Status);
        Assert.Contains("pong", response.Result!.OutputText, StringComparison.OrdinalIgnoreCase);
        AssertApplied(directory, response.Result.SessionId, "grok-4.7", "low");
        // 成功経路は例外をトレースしないため cli.*.log は作られない。
        // ディレクトリが試験用 home にできることと、viewer 設定を読まないことを確認する。
        var isolatedProduct = Path.Combine(cliHome, ".codex-agent-facade");
        Assert.True(Directory.Exists(isolatedProduct), isolatedProduct);
        Assert.False(File.Exists(Path.Combine(isolatedProduct, FacadeUserConfig.FileName)));
    }

    /// <summary>
    /// Grok の認証と skill は実プロファイルのジャンクションで維持し、Facade 製品ディレクトリは試験用 home に作らせる。
    /// </summary>
    private static void JunctionToRealProfile(string home, string directoryName)
    {
        var source = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            directoryName);
        if (!Directory.Exists(source))
        {
            return;
        }

        var link = Path.Combine(home, directoryName);
        using var process = Process.Start(new ProcessStartInfo
        {
            FileName = "cmd.exe",
            ArgumentList = { "/c", "mklink", "/J", link, source },
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        }) ?? throw new InvalidOperationException("Could not start mklink.");
        process.WaitForExit();
        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException(
                "Could not link " + directoryName + ". " + process.StandardError.ReadToEnd());
        }
    }

    private static string FindRepoRoot([CallerFilePath] string callerFile = "")
    {
        var testsDir = Path.GetDirectoryName(callerFile);
        if (!string.IsNullOrEmpty(testsDir))
        {
            var root = Path.GetFullPath(Path.Combine(testsDir, ".."));
            if (File.Exists(Path.Combine(root, "src", "CodexAgentFacadeCli.cs")))
            {
                return root;
            }
        }

        throw new InvalidOperationException("Could not locate repository root.");
    }
}
