using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Xunit;

/// <summary>
/// Issue #35 の実測3イベントを、機密と実在パスを除いた fixture として固定する。
/// 時刻とプロセス停止はスタブで行い、実 Grok と実ユーザーログは読まない。
/// </summary>
public class GrokInternalCompletionTests
{
    internal const int Pid = 56368;
    internal const string SessionId = "01a15136-771a-7363-924b-9e5bb063b27b";
    internal const string PromptId = "ca33ed71-5085-487c-98d4-360d23921419";
    internal const string Version = "1.0.62";
    internal const string OtherVersion = "9.9.9";
    internal const string SampleCwd = @"D:\work\sample";
    internal static readonly DateTimeOffset Launch = Parse("2026-10-18T22:51:24.557Z");
    internal static readonly DateTimeOffset DoneAt = Parse("2026-10-19T00:59:04.377Z");

    [Fact]
    public void RecoveryTimingIsInternalAndFixed()
    {
        Assert.Equal(TimeSpan.FromMinutes(5), GrokBuildDriver.IdleBeforeLogCheck);
        Assert.Equal(TimeSpan.FromSeconds(15), GrokBuildDriver.LogRecheckInterval);
        Assert.Equal(TimeSpan.FromSeconds(10), ProcessRunner.ForcedTerminationBudget);
        Assert.Equal("grok_internal_prompt_done", GrokBuildDriver.InternalPromptDoneReason);
    }

    [Fact]
    public async Task MeasuredEventsRescueReportWithoutEndOrExitCode()
    {
        using var harness = new GrokRescueHarness();
        var result = await harness.RescueAsync(Request(), MeasuredLog());

        Assert.Equal("report", result.OutputText);
        Assert.Equal("assistant_transcript", result.OutputKind);
        Assert.Equal(SessionId, result.SessionId);
        Assert.Null(result.ExitCode);
        Assert.Equal(GrokBuildDriver.InternalPromptDoneReason, result.CompletionReason);
        Assert.Equal(new GrokCompletionEvidence(Pid, SessionId, PromptId, DoneAt, Version), result.CompletionEvidence);
        Assert.Equal(new ProcessTerminationInfo(ProcessTerminationStatus.Unconfirmed, false), result.ProcessTermination);
        Assert.DoesNotContain(SampleCwd, result.OutputText, StringComparison.Ordinal);
        Assert.True(harness.Runner.LastRequest!.Completion!.IsSignaled);
        var events = TestRunLogs.ReadShared(result.EventsLogPath);
        Assert.DoesNotContain(SampleCwd, events, StringComparison.Ordinal);
        Assert.DoesNotContain("shell.handle_prompt.done", events, StringComparison.Ordinal);
    }

    [Fact]
    public async Task DifferentGrokVersionStillRescuesWhenShapeMatches()
    {
        using var harness = new GrokRescueHarness();
        var result = await harness.RescueAsync(Request(effort: null), MeasuredLog(version: OtherVersion));
        Assert.Equal(OtherVersion, result.CompletionEvidence!.GrokVersion);
        Assert.Equal(PromptId, result.CompletionEvidence.PromptId);
    }

    [Fact]
    public async Task ResumeMatchesSessionLoadedRecord()
    {
        using var harness = new GrokRescueHarness();
        var result = await harness.RescueAsync(Request(sessionId: SessionId), MeasuredLog(sessionMessage: "session loaded"));
        Assert.Equal(SessionId, result.SessionId);
        Assert.Equal(PromptId, result.CompletionEvidence!.PromptId);
    }

    [Fact]
    public async Task SessionRecordedBeforeTheWatchStartsStillRescues()
    {
        using var harness = new GrokRescueHarness();
        harness.Runner.StartedAtClock = () => Launch;
        harness.Time.Advance(TimeSpan.FromSeconds(30));
        var result = await harness.RescueAsync(Request(), MeasuredLog());
        Assert.Equal(PromptId, result.CompletionEvidence!.PromptId);
        Assert.Equal(GrokBuildDriver.InternalPromptDoneReason, result.CompletionReason);
    }

    [Fact]
    public async Task DoesNotRescueBeforeFiveIdleMinutes()
    {
        using var harness = new GrokRescueHarness();
        var run = harness.Start(Request());
        await harness.StartedAsync();
        harness.EmitReport();
        harness.Append(MeasuredLog());
        harness.Time.Advance(GrokBuildDriver.IdleBeforeLogCheck - TimeSpan.FromSeconds(1));
        await Task.Delay(50);
        Assert.False(run.IsCompleted);
        Assert.Equal(0, harness.Log.Reads);
        harness.Time.Advance(TimeSpan.FromSeconds(1));
        var result = await harness.AwaitRunAsync(run);
        Assert.Equal("report", result.OutputText);
        Assert.Equal(GrokBuildDriver.InternalPromptDoneReason, result.CompletionReason);
    }

    [Fact]
    public async Task LaterCompletionIsSeenOnTheNextRecheck()
    {
        using var harness = new GrokRescueHarness();
        var run = harness.Start(Request());
        await harness.StartedAsync();
        harness.EmitReport();
        harness.Append(MeasuredLog(includeDone: false));
        await harness.AdvanceUntilReadAsync(run, 1);
        Assert.False(run.IsCompleted);
        harness.Append(DoneLine() + "\n");
        harness.Time.Advance(GrokBuildDriver.LogRecheckInterval);
        var result = await harness.AwaitRunAsync(run);
        Assert.Equal(PromptId, result.CompletionEvidence!.PromptId);
        Assert.True(harness.Log.Reads >= 2);
    }

    [Fact]
    public async Task ProcessingProgressRestartsTheIdleWindow()
    {
        using var harness = new GrokRescueHarness();
        var run = harness.Start(Request());
        await harness.StartedAsync();
        harness.EmitReport();
        harness.Append(MeasuredLog());
        harness.Time.Advance(TimeSpan.FromMinutes(4));
        harness.Runner.EmitStdout("""{"type":"tool_call","toolName":"read_file"}""");
        harness.Runner.EmitStdout("""{"type":"plan","entries":[]}""");
        await Task.Delay(30);
        harness.Time.Advance(TimeSpan.FromMinutes(4));
        await Task.Delay(30);
        Assert.False(run.IsCompleted);
        harness.Time.Advance(TimeSpan.FromMinutes(1));
        var result = await harness.AwaitRunAsync(run);
        Assert.Equal("report", result.OutputText);
    }

    [Fact]
    public async Task BackgroundOutputDoesNotDelayTheFirstCheck()
    {
        using var harness = new GrokRescueHarness();
        var run = harness.Start(Request());
        await harness.StartedAsync();
        harness.EmitReport();
        harness.Append(MeasuredLog());
        harness.Time.Advance(TimeSpan.FromMinutes(4));
        harness.Runner.EmitStdout("""{"type":"available_commands","tools":["read_file"]}""");
        harness.Runner.EmitStdout("""{"type":"usage","usage":{"input_tokens":1}}""");
        harness.Runner.EmitStdout("""{"type":"thought","data":""}""");
        harness.Runner.EmitStdout("""{"type":"status","data":"still"}""");
        harness.Runner.EmitStdout("   ");
        harness.Runner.EmitStderr("background");
        harness.Time.Advance(TimeSpan.FromMinutes(1));
        var result = await harness.AwaitRunAsync(run);
        Assert.Equal("report", result.OutputText);
        Assert.Equal(GrokBuildDriver.InternalPromptDoneReason, result.CompletionReason);
    }

    [Fact]
    public async Task PartialDoneLineIsCompletedOnTheNextRead()
    {
        using var harness = new GrokRescueHarness();
        var run = harness.Start(Request());
        await harness.StartedAsync();
        harness.EmitReport();
        var done = DoneLine();
        harness.Append(MeasuredLog(includeDone: false) + done[..^4]);
        await harness.AdvanceUntilReadAsync(run, 1);
        Assert.False(run.IsCompleted);
        harness.Append(done[^4..] + "\n");
        harness.Time.Advance(GrokBuildDriver.LogRecheckInterval);
        var result = await harness.AwaitRunAsync(run);
        Assert.Equal(DoneAt, result.CompletionEvidence!.CompletedAt);
    }

    [Fact]
    public async Task OutputAfterConfirmationDoesNotChangeTheReport()
    {
        using var harness = new GrokRescueHarness();
        harness.Runner.LinesAfterSignal = ["""{"type":"text","data":"MORE"}"""];
        var result = await harness.RescueAsync(Request(), MeasuredLog());
        Assert.Equal("report", result.OutputText);
        Assert.Equal(string.Empty, result.RawOutput);
    }

    [Fact]
    public async Task NonZeroKillCodeStaysCompleted()
    {
        using var harness = new GrokRescueHarness();
        harness.Runner.CompletionResult = new ProcessRunResult(
            1,
            string.Empty,
            string.Empty,
            new ProcessTerminationInfo(ProcessTerminationStatus.Exited, true));
        var result = await harness.RescueAsync(Request(), MeasuredLog());
        Assert.Equal(1, result.ExitCode);
        Assert.Equal(ProcessTerminationStatus.Exited, result.ProcessTermination!.Status);
        Assert.True(result.ProcessTermination.OutputRecoveryCompleted);
        Assert.Equal("report", result.OutputText);
    }

    [Fact]
    public async Task AlreadyExitedProcessIsNotRescued()
    {
        using var harness = new GrokRescueHarness();
        harness.Runner.ProcessLifetime.HasExited = true;
        var run = harness.Start(Request());
        await harness.StartedAsync();
        harness.EmitReport();
        harness.Append(MeasuredLog());
        await harness.AdvanceUntilReadAsync(run, 1);
        Assert.False(harness.Runner.LastRequest!.Completion!.IsSignaled);
        harness.Runner.CompleteNaturally(new ProcessRunResult(1, """{"type":"text","data":"natural"}""", "exited"));
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => harness.AwaitRunAsync(run));
        Assert.Equal("non_zero_exit", ex.Data[CliJson.FailureKindKey]);
    }

    [Fact]
    public async Task UnacceptedRescueKeepsNaturalNonZeroExit()
    {
        using var harness = new GrokRescueHarness();
        harness.Runner.CompletionResult = new ProcessRunResult(1, string.Empty, "exited");
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => harness.RescueAsync(Request(), MeasuredLog()));
        Assert.Equal("non_zero_exit", ex.Data[CliJson.FailureKindKey]);
        Assert.True(harness.Runner.LastRequest!.Completion!.IsSignaled);
    }

    [Fact]
    public async Task StopFailureKeepsTheReportAndOmitsExitCode()
    {
        using var harness = new GrokRescueHarness();
        harness.Runner.CompletionResult = new ProcessRunResult(
            null,
            string.Empty,
            string.Empty,
            new ProcessTerminationInfo(ProcessTerminationStatus.Failed, false));
        var result = await harness.RescueAsync(Request(), MeasuredLog());
        Assert.Null(result.ExitCode);
        Assert.Equal(ProcessTerminationStatus.Failed, result.ProcessTermination!.Status);
        Assert.False(result.ProcessTermination.OutputRecoveryCompleted);
        Assert.Equal("report", result.OutputText);
        Assert.Equal(GrokBuildDriver.InternalPromptDoneReason, result.CompletionReason);
    }

    [Fact]
    public async Task CancellationAfterConfirmationIsNotAUserCancel()
    {
        using var harness = new GrokRescueHarness();
        harness.Runner.ExceptionAfterSignal = new OperationCanceledException("internal stop");
        var result = await harness.RescueAsync(Request(), MeasuredLog());
        Assert.Equal("report", result.OutputText);
        Assert.Null(result.ExitCode);
        Assert.Equal(ProcessTerminationStatus.Unconfirmed, result.ProcessTermination!.Status);
        Assert.False(result.ProcessTermination.OutputRecoveryCompleted);
    }

    [Fact]
    public async Task NaturalExitBeforeConfirmationKeepsTheExistingPath()
    {
        using var harness = new GrokRescueHarness();
        var run = harness.Start(Request());
        await harness.StartedAsync();
        harness.Runner.CompleteNaturally(new ProcessRunResult(
            0,
            """
            {"type":"text","data":"natural"}
            {"type":"end","sessionId":"22222222-2222-2222-2222-222222222222"}
            """,
            ""));
        var result = await harness.AwaitRunAsync(run);
        Assert.Equal("natural", result.OutputText);
        Assert.Equal(SessionId, result.SessionId);
        Assert.Equal(0, result.ExitCode);
        Assert.Null(result.CompletionReason);
        Assert.Null(result.CompletionEvidence);
        Assert.Null(result.ProcessTermination);
        Assert.False(harness.Runner.LastRequest!.Completion!.IsSignaled);
    }

    [Fact]
    public async Task UserCancelBeforeConfirmationStaysCancelled()
    {
        using var harness = new GrokRescueHarness();
        using var cancellation = new CancellationTokenSource();
        var run = harness.Start(Request(), cancellation.Token);
        await harness.StartedAsync();
        harness.Append(MeasuredLog());
        harness.EmitReport();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => harness.AwaitRunAsync(run));
        Assert.False(harness.Runner.LastRequest!.Completion!.IsSignaled);
    }

    [Fact]
    public async Task IgnoredReasoningEffortIsNotRescued()
    {
        using var harness = new GrokRescueHarness();
        var run = harness.Start(Request());
        await harness.StartedAsync();
        harness.EmitReport();
        harness.Runner.EmitStderr("ignoring --effort/--reasoning-effort high");
        harness.Append(MeasuredLog());
        harness.Time.Advance(GrokBuildDriver.IdleBeforeLogCheck);
        await Task.Delay(50);
        Assert.False(run.IsCompleted);
        Assert.False(harness.Runner.LastRequest!.Completion!.IsSignaled);
        harness.Runner.CompleteNaturally(new ProcessRunResult(
            0,
            """
            {"type":"text","data":"report"}
            {"type":"end","sessionId":"22222222-2222-2222-2222-222222222222"}
            """,
            "ignoring --effort/--reasoning-effort high"));
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => harness.AwaitRunAsync(run));
        Assert.Equal("option_not_applied", ex.Data[CliJson.FailureKindKey]);
    }

    [Fact]
    public async Task ReturnedEffortWarningFailsAfterInternalSuccess()
    {
        using var harness = new GrokRescueHarness();
        harness.Runner.CompletionResult = new ProcessRunResult(
            null,
            string.Empty,
            "ignoring --effort/--reasoning-effort high",
            new ProcessTerminationInfo(ProcessTerminationStatus.Exited, true));
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => harness.RescueAsync(Request(), MeasuredLog()));
        Assert.Equal("option_not_applied", ex.Data[CliJson.FailureKindKey]);
    }

    [Theory]
    [InlineData("other-pid")]
    [InlineData("other-session")]
    [InlineData("other-prompt")]
    [InlineData("before-launch")]
    [InlineData("queue-only")]
    [InlineData("second-start")]
    [InlineData("ok-false")]
    [InlineData("ok-string")]
    [InlineData("no-done")]
    [InlineData("version-changed")]
    [InlineData("resume-mismatch")]
    [InlineData("invalid-json")]
    [InlineData("empty-body")]
    public async Task DoesNotRescueUnrelatedOrIncompleteEvidence(string kind)
    {
        using var harness = new GrokRescueHarness();
        var run = harness.Start(Request(sessionId: kind == "resume-mismatch" ? SessionId : null));
        await harness.StartedAsync();
        if (kind != "empty-body")
        {
            harness.EmitReport();
        }

        harness.Append(RejectedLog(kind));
        await harness.AdvanceUntilReadAsync(run, 1);
        harness.Time.Advance(GrokBuildDriver.LogRecheckInterval);
        await Task.Delay(40);
        Assert.False(run.IsCompleted);
        Assert.False(harness.Runner.LastRequest!.Completion!.IsSignaled);
        harness.Runner.CompleteNaturally(new ProcessRunResult(
            0,
            "{\"type\":\"text\",\"data\":\"natural\"}\n{\"type\":\"end\",\"sessionId\":\"" + SessionId + "\"}",
            ""));
        var result = await harness.AwaitRunAsync(run);
        Assert.Null(result.CompletionReason);
        Assert.Equal(0, result.ExitCode);
        Assert.Contains("natural", result.OutputText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task PastLogBeforeTheCursorIsIgnored()
    {
        var directory = Directory.CreateTempSubdirectory("caf-grok-old-").FullName;
        var path = Path.Combine(directory, "unified.jsonl");
        await File.WriteAllTextAsync(path, MeasuredLog());
        using var harness = new GrokRescueHarness(path);
        var run = harness.Start(Request());
        await harness.StartedAsync();
        harness.EmitReport();
        await harness.AdvanceUntilReadAsync(run, 1);
        harness.Time.Advance(GrokBuildDriver.LogRecheckInterval);
        await Task.Delay(40);
        Assert.False(run.IsCompleted);
        harness.Runner.CompleteNaturally(new ProcessRunResult(
            0,
            """
            {"type":"text","data":"natural"}
            {"type":"end","sessionId":"22222222-2222-2222-2222-222222222222"}
            """,
            ""));
        var result = await harness.AwaitRunAsync(run);
        Assert.Null(result.CompletionReason);
    }

    [Fact]
    public async Task ReplacedLogDisablesRecovery()
    {
        var directory = Directory.CreateTempSubdirectory("caf-grok-replaced-").FullName;
        var path = Path.Combine(directory, "unified.jsonl");
        await File.WriteAllTextAsync(path, new string('x', 64) + "\n");
        using var harness = new GrokRescueHarness(path);
        var run = harness.Start(Request());
        await harness.StartedAsync();
        harness.EmitReport();
        await File.WriteAllTextAsync(path, "short");
        await harness.AdvanceUntilReadAsync(run, 1);
        Assert.False(run.IsCompleted);
        harness.Runner.CompleteNaturally(NaturalResult());
        var result = await harness.AwaitRunAsync(run);
        Assert.Null(result.CompletionReason);
    }

    [Fact]
    public async Task ReadExceptionDisablesRecoveryWithoutFailingTheRun()
    {
        var reader = new ThrowingGrokLogReader();
        var time = new FakeTimeProvider(Launch);
        var runner = NewRunner();
        var driver = new GrokBuildDriver(runner, time, reader);
        var run = driver.RunAsync(Request(effort: null), TestRunLogs.CreateLog(time), null, CancellationToken.None);
        await runner.StartedTask.WaitAsync(TimeSpan.FromSeconds(5));
        runner.EmitStdout("""{"type":"text","data":"report"}""");
        time.Advance(GrokBuildDriver.IdleBeforeLogCheck);
        await Task.Delay(50);
        Assert.False(run.IsCompleted);
        Assert.True(reader.Reads >= 1);
        runner.CompleteNaturally(NaturalResult());
        var result = await run.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Null(result.CompletionReason);
        Assert.Contains("natural", result.OutputText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task McpCliAndJobStoreShareTheRescueContract()
    {
        using var harness = new GrokRescueHarness();
        harness.Runner.CompletionResult = new ProcessRunResult(
            1,
            string.Empty,
            string.Empty,
            new ProcessTerminationInfo(ProcessTerminationStatus.Exited, false));
        var store = Directory.CreateTempSubdirectory("caf-grok-jobs-").FullName;
        var service = new AgentJobService(harness.CreateFacade(), store, harness.Time);
        var tools = new AgentTools(service, NullLoggerFactory.Instance);
        var request = Request();
        var startedJson = tools.StartAgent(
            "req-rescue",
            request.Agent,
            request.Prompt,
            request.WorkingDirectory,
            reasoning_effort: request.ReasoningEffort);
        using (var startedDocument = JsonDocument.Parse(startedJson))
        {
            Assert.Equal(AgentJobStatus.Running, startedDocument.RootElement.GetProperty("status").GetString());
            Assert.False(startedDocument.RootElement.TryGetProperty("result", out _));
        }

        await harness.StartedAsync();
        harness.EmitReport();
        harness.Append(MeasuredLog());
        harness.Time.Advance(GrokBuildDriver.IdleBeforeLogCheck);
        var jobId = JsonDocument.Parse(startedJson).RootElement.GetProperty("jobId").GetString()!;
        var waitedJson = await tools.WaitAgentJob(jobId, timeout_seconds: 30);
        var gotJson = tools.GetAgentJob(jobId);
        AssertRescueJson(waitedJson, exitCode: 1, outputRecovery: false, status: ProcessTerminationStatus.Exited);
        AssertRescueJson(gotJson, exitCode: 1, outputRecovery: false, status: ProcessTerminationStatus.Exited);

        var reloaded = new AgentJobService(harness.CreateFacade(), store, harness.Time)
            .Start("req-rescue", request);
        Assert.Equal(AgentJobStatus.Completed, reloaded.Status);
        Assert.Equal(1, reloaded.Result!.ExitCode);
        Assert.Equal(PromptId, reloaded.Result.CompletionEvidence!.PromptId);
        var saved = await File.ReadAllTextAsync(Directory.EnumerateFiles(store, "req-*.json").Single());
        Assert.Contains("grok_internal_prompt_done", saved, StringComparison.Ordinal);
        Assert.DoesNotContain(SampleCwd, saved, StringComparison.Ordinal);
        Assert.DoesNotContain("shell.handle_prompt", saved, StringComparison.Ordinal);

        var events = TestRunLogs.ReadShared(reloaded.Result.EventsLogPath);
        var text = TestRunLogs.ReadShared(reloaded.Result.TextLogPath);
        Assert.Contains("\"completionReason\":\"grok_internal_prompt_done\"", events, StringComparison.Ordinal);
        Assert.Contains(PromptId, events, StringComparison.Ordinal);
        Assert.Contains("completionReason=grok_internal_prompt_done", text, StringComparison.Ordinal);
        Assert.Contains("exitCode=1", text, StringComparison.Ordinal);
        Assert.DoesNotContain(SampleCwd, events, StringComparison.Ordinal);
    }

    [Fact]
    public async Task OmittedExitCodeIsAbsentFromPublicJson()
    {
        using var harness = new GrokRescueHarness();
        var stdout = new StringWriter();
        var facade = harness.CreateFacade();
        var executing = AgentCli.ExecuteAsync(
            facade,
            CliRequest(Request(effort: null)),
            stdout,
            CancellationToken.None,
            Path.Combine(harness.Root, "cli.log"));
        await harness.StartedAsync();
        harness.EmitReport();
        harness.Append(MeasuredLog());
        harness.Time.Advance(GrokBuildDriver.IdleBeforeLogCheck);
        Assert.Equal(AgentCli.ExitCompleted, await executing.WaitAsync(TimeSpan.FromSeconds(5)));
        using var document = JsonDocument.Parse(stdout.ToString());
        var result = document.RootElement.GetProperty("result");
        Assert.False(result.TryGetProperty("exitCode", out _));
        Assert.Equal("report", result.GetProperty("outputText").GetString());
        Assert.Equal(ProcessTerminationStatus.Unconfirmed, result.GetProperty("processTermination").GetProperty("status").GetString());
    }

    [Fact]
    public async Task OtherAgentsDoNotReceiveACompletionSignal()
    {
        var cases = new (string Agent, string Stdout)[]
        {
            (AgentFacade.GitHubCopilotAgent, """{"type":"assistant","text":"ok","sessionId":"11111111-1111-1111-1111-111111111111"}"""),
            (AgentFacade.CursorAgent, """{"type":"system","subtype":"init","session_id":"c6b62c6f-7ead-4fd6-9922-e952131177ff"}""" + "\n" + """{"type":"assistant","message":{"role":"assistant","content":[{"type":"text","text":"ok"}]}}""" + "\n" + """{"type":"result","subtype":"success","is_error":false,"result":"ok","session_id":"c6b62c6f-7ead-4fd6-9922-e952131177ff"}"""),
            (AgentFacade.CodexAgent, """{"type":"thread.started","thread_id":"thread-2"}""" + "\n" + """{"type":"item.completed","item":{"type":"agent_message","text":"ok"}}""" + "\n" + """{"type":"turn.completed"}"""),
        };
        foreach (var (agent, stdout) in cases)
        {
            var facade = AgentFacadeTests.CreateFacade(out var runner, out _);
            runner.Result = new ProcessRunResult(0, stdout, "");
            var result = await facade.RunAsync(
                new AgentRunRequest(agent, "hello", Path.GetTempPath(), null, null),
                null,
                CancellationToken.None);
            Assert.Null(runner.LastRequest!.Completion);
            Assert.Null(result.CompletionReason);
            Assert.Null(result.ProcessTermination);
            Assert.Equal(0, result.ExitCode);
        }
    }

    [Fact]
    public void OldSavedResultWithoutRescueFieldsStillLoads()
    {
        const string json = """
            {"jobId":"job-old","requestId":"req-old","status":"completed","requestFingerprint":"abc","result":{"agent":"github-copilot","sessionId":"sess-old","exitCode":0,"outputText":"old","rawOutput":"","runId":"run-old","eventsLogPath":"events","textLogPath":"text","outputKind":"final_response"}}
            """;
        var record = JsonSerializer.Deserialize<AgentJobRecord>(json, AgentJson.Options);
        Assert.NotNull(record);
        Assert.Equal(0, record!.Result!.ExitCode);
        Assert.Null(record.Result.CompletionReason);
        Assert.Null(record.Result.CompletionEvidence);
        Assert.Null(record.Result.ProcessTermination);
        var projected = JsonSerializer.Serialize(AgentJobPublicProjection.From(record.Result), AgentJson.Options);
        using var document = JsonDocument.Parse(projected);
        Assert.Equal(0, document.RootElement.GetProperty("exitCode").GetInt32());
        Assert.False(document.RootElement.TryGetProperty("completionReason", out _));
        Assert.False(document.RootElement.TryGetProperty("completionEvidence", out _));
        Assert.False(document.RootElement.TryGetProperty("processTermination", out _));
    }

    private static void AssertRescueJson(string json, int exitCode, bool outputRecovery, string status)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        Assert.Equal(AgentJobStatus.Completed, root.GetProperty("status").GetString());
        var result = root.GetProperty("result");
        Assert.Equal(exitCode, result.GetProperty("exitCode").GetInt32());
        Assert.Equal("report", result.GetProperty("outputText").GetString());
        Assert.Equal("assistant_transcript", result.GetProperty("outputKind").GetString());
        Assert.Equal(GrokBuildDriver.InternalPromptDoneReason, result.GetProperty("completionReason").GetString());
        var evidence = result.GetProperty("completionEvidence");
        Assert.Equal(Pid, evidence.GetProperty("pid").GetInt32());
        Assert.Equal(SessionId, evidence.GetProperty("sessionId").GetString());
        Assert.Equal(PromptId, evidence.GetProperty("promptId").GetString());
        Assert.Equal(Version, evidence.GetProperty("grokVersion").GetString());
        Assert.Equal(DoneAt, evidence.GetProperty("completedAt").GetDateTimeOffset());
        var termination = result.GetProperty("processTermination");
        Assert.Equal(status, termination.GetProperty("status").GetString());
        Assert.Equal(outputRecovery, termination.GetProperty("outputRecoveryCompleted").GetBoolean());
        Assert.DoesNotContain(SampleCwd, json, StringComparison.Ordinal);
        Assert.False(result.TryGetProperty("rawOutput", out _));
    }

    private static string CliRequest(AgentRunRequest request)
    {
        return JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["agent"] = request.Agent,
            ["prompt"] = request.Prompt,
            ["working_directory"] = request.WorkingDirectory,
            ["auto_approve"] = request.AutoApprove,
            ["reasoning_effort"] = request.ReasoningEffort,
        }, new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
            DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
        });
    }

    private static AgentRunRequest Request(string? sessionId = null, string? effort = "high")
    {
        return new AgentRunRequest(
            AgentFacade.GrokBuildAgent,
            "go",
            Path.GetTempPath(),
            sessionId,
            null,
            ReasoningEffort: effort);
    }

    private static ProcessRunResult NaturalResult()
    {
        return new ProcessRunResult(
            0,
            """
            {"type":"text","data":"natural"}
            {"type":"end","sessionId":"22222222-2222-2222-2222-222222222222"}
            """,
            "");
    }

    private static RecordingProcessRunner NewRunner()
    {
        var runner = new RecordingProcessRunner
        {
            HoldForCompletion = true,
            CompletionResult = new ProcessRunResult(
                null,
                string.Empty,
                string.Empty,
                new ProcessTerminationInfo(ProcessTerminationStatus.Unconfirmed, false)),
            StartedAtClock = () => Launch,
        };
        runner.ProcessLifetime.Id = Pid;
        return runner;
    }

    private static string RejectedLog(string kind)
    {
        return kind switch
        {
            "other-pid" => MeasuredLog(pid: Pid + 1),
            "other-session" => MeasuredLog(includeDone: false)
                + Shell("2026-10-19T00:59:04.377Z", "shell.handle_prompt.done", Pid, "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa", Version, new { prompt_id = PromptId, ok = true })
                + "\n",
            "other-prompt" => MeasuredLog(includeDone: false)
                + DoneLine(promptId: "bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb")
                + "\n",
            "before-launch" => MeasuredLog(
                sessionTs: "2026-10-18T22:51:24.000Z",
                startTs: "2026-10-18T22:51:24.100Z",
                doneTs: "2026-10-18T22:51:24.200Z"),
            "queue-only" => Shell("2026-10-18T22:51:27.300Z", "shell.prompt.queued", Pid, SessionId, Version, new { prompt_id = "task-completed-sample-a" }) + "\n",
            "second-start" => MeasuredLog(includeDone: false)
                + Shell("2026-10-18T22:51:28.000Z", "shell.handle_prompt.start", Pid, SessionId, Version, new { prompt_id = "cccccccc-cccc-cccc-cccc-cccccccccccc", block_count = 1 })
                + "\n"
                + DoneLine()
                + "\n",
            "ok-false" => MeasuredLog(ok: false),
            "ok-string" => MeasuredLog(includeDone: false) + """{"ts":"2026-10-19T00:59:04.377Z","src":"shell","pid":56368,"ver":"1.0.62","lvl":"info","sid":"01a15136-771a-7363-924b-9e5bb063b27b","msg":"shell.handle_prompt.done","ctx":{"prompt_id":"ca33ed71-5085-487c-98d4-360d23921419","ok":"true"}}""" + "\n",
            "no-done" => MeasuredLog(includeDone: false),
            "version-changed" => MeasuredLog(includeDone: false) + DoneLine(version: OtherVersion) + "\n",
            "resume-mismatch" => MeasuredLog(sessionId: "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa"),
            "invalid-json" => "{not-json}\n",
            "empty-body" => MeasuredLog(),
            _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unknown rejection fixture."),
        };
    }

    [Fact]
    public async Task MonitorWaitWithTurn1DoneAnd5MinuteSilenceDoesNotRescueAndCompletesAfterTurn2End()
    {
        using var harness = new GrokRescueHarness();
        var run = harness.Start(Request());
        await harness.StartedAsync();
        harness.Runner.EmitStdout("""{"type":"text","data":"turn1 "}""");
        harness.Runner.EmitStdout("""{"type":"tool_call","toolCallId":"call_m1","toolName":"Monitor","kind":"think"}""");
        harness.Runner.EmitStdout("""{"type":"tool_call_update","toolCallId":"call_m1","status":"completed","rawOutput":{"type":"Monitor","taskId":"bg1","status":"monitoring","command":"sleep 3"}}""");
        harness.Append(
            MeasuredLog(includeDone: false)
            + Shell("2026-10-18T22:51:28.000Z", "shell.tool.exec_done", Pid, SessionId, Version, new { tool_name = "monitor", tool_call_id = "call_m1", success = true })
            + "\n"
            + DoneLine()
            + "\n");

        // Turn 1 完了後に 5 分以上無音でも monitor が未解消の間は強制終了・早期回収しない。
        await harness.AdvanceUntilReadAsync(run, minimumReads: 3);
        Assert.False(run.IsCompleted);
        Assert.False(harness.Runner.LastRequest!.Completion!.IsSignaled);

        // Monitor 完了 → Turn 2 wake → 自然終了 (end)
        harness.Runner.EmitStdout("""{"type":"tool_call_update","toolCallId":"call_out1","status":"completed","rawOutput":{"type":"TaskOutput","Result":{"task_id":"bg1","status":"completed","exitCode":0}}}""");
        harness.Append(
            Shell("2026-10-18T23:00:00.000Z", "shell.task_wake.bridge_admission", Pid, SessionId, Version, new { admitted = true, enqueued = true, monitor = true, task_id = "bg1" })
            + "\n"
            + Shell("2026-10-18T23:00:00.100Z", "shell.handle_prompt.start", Pid, SessionId, Version, new { prompt_id = "task-completed-bg1", block_count = 1 })
            + "\n"
            + DoneLine("2026-10-18T23:00:02.000Z", Pid, SessionId, "task-completed-bg1", Version, ok: true)
            + "\n");
        harness.Runner.EmitStdout("""{"type":"text","data":"turn2 done"}""");
        harness.Runner.EmitStdout("""{"type":"end","stopReason":"end_turn","sessionId":"01a15136-771a-7363-924b-9e5bb063b27b"}""");
        harness.Runner.CompleteNaturally(new ProcessRunResult(0, string.Empty, string.Empty));

        var result = await harness.AwaitRunAsync(run);
        Assert.Equal(0, result.ExitCode);
        Assert.Null(result.CompletionReason);
        Assert.Null(result.CompletionEvidence);
        Assert.Equal("turn1 turn2 done", result.OutputText);
        Assert.Null(result.ProcessTermination);
    }

    [Fact]
    public async Task MultiTurnWakePostTurn2HangRescuesTurn2WhenAllMonitorsResolved()
    {
        using var harness = new GrokRescueHarness();
        var run = harness.Start(Request());
        await harness.StartedAsync();
        harness.Runner.EmitStdout("""{"type":"text","data":"turn1 "}""");
        harness.Runner.EmitStdout("""{"type":"tool_call","toolCallId":"call_m1","toolName":"Monitor","kind":"think"}""");
        harness.Runner.EmitStdout("""{"type":"tool_call_update","toolCallId":"call_m1","status":"completed","rawOutput":{"type":"Monitor","taskId":"bg1","status":"monitoring"}}""");
        harness.Append(
            MeasuredLog(includeDone: false)
            + Shell("2026-10-18T22:51:28.000Z", "shell.tool.exec_done", Pid, SessionId, Version, new { tool_name = "monitor", tool_call_id = "call_m1", success = true })
            + "\n"
            + DoneLine()
            + "\n");

        await harness.AdvanceUntilReadAsync(run, minimumReads: 2);
        Assert.False(run.IsCompleted);

        // Turn 2 で monitor が解消し、Turn 2 自体の完了後に end 無しでハングする場合は Turn 2 を回収する。
        harness.Runner.EmitStdout("""{"type":"text","data":"turn2 body"}""");
        harness.Append(
            Shell("2026-10-18T23:00:00.000Z", "shell.task_wake.bridge_admission", Pid, SessionId, Version, new { admitted = true, enqueued = true, monitor = true, task_id = "bg1" })
            + "\n"
            + Shell("2026-10-18T23:00:00.100Z", "shell.handle_prompt.start", Pid, SessionId, Version, new { prompt_id = "task-completed-bg1", block_count = 1 })
            + "\n"
            + DoneLine("2026-10-18T23:00:02.000Z", Pid, SessionId, "task-completed-bg1", Version, ok: true)
            + "\n");

        await harness.AdvanceUntilReadAsync(run, minimumReads: harness.Log.Reads + 1);
        var result = await harness.AwaitRunAsync(run);
        Assert.Equal(GrokBuildDriver.InternalPromptDoneReason, result.CompletionReason);
        Assert.Equal("task-completed-bg1", result.CompletionEvidence?.PromptId);
        Assert.Equal("turn1 turn2 body", result.OutputText);
        Assert.NotNull(result.ProcessTermination);
    }

    [Theory]
    [InlineData("task-output")]
    [InlineData("kill-task")]
    [InlineData("monitor-timed-out-true")]
    [InlineData("monitor-exit-code")]
    public async Task ResolvedBackgroundWorkBeforeTurn1DonePreservesIssue35HangRescue(string resolutionKind)
    {
        using var harness = new GrokRescueHarness();
        var run = harness.Start(Request());
        await harness.StartedAsync();
        harness.Runner.EmitStdout("""{"type":"text","data":"report"}""");
        harness.Runner.EmitStdout("""{"type":"tool_call","toolCallId":"call_m1","toolName":"Monitor","kind":"think"}""");
        harness.Runner.EmitStdout("""{"type":"tool_call_update","toolCallId":"call_m1","status":"completed","rawOutput":{"type":"Monitor","taskId":"bg1","status":"monitoring"}}""");
        var followUp = resolutionKind switch
        {
            "task-output" => """{"type":"tool_call_update","toolCallId":"call_out1","status":"completed","rawOutput":{"type":"TaskOutput","Result":{"task_id":"bg1","status":"completed","exitCode":0}}}""",
            "kill-task" => """{"type":"tool_call_update","toolCallId":"call_kill1","status":"completed","rawOutput":{"type":"KillTask","Result":{"task_id":"bg1","outcome":"killed"}}}""",
            "monitor-timed-out-true" => """{"type":"tool_call_update","toolCallId":"call_m1","status":"completed","rawOutput":{"type":"Monitor","taskId":"bg1","timed_out":true}}""",
            "monitor-exit-code" => """{"type":"tool_call_update","toolCallId":"call_m1","status":"completed","rawOutput":{"type":"Monitor","taskId":"bg1","timed_out":false,"exit_code":0}}""",
            _ => throw new ArgumentOutOfRangeException(nameof(resolutionKind), resolutionKind, null),
        };
        harness.Runner.EmitStdout(followUp);
        harness.Append(
            MeasuredLog(includeDone: false)
            + Shell("2026-10-18T22:51:28.000Z", "shell.tool.exec_done", Pid, SessionId, Version, new { tool_name = "monitor", tool_call_id = "call_m1", success = true })
            + "\n"
            + DoneLine()
            + "\n");

        harness.Time.Advance(GrokBuildDriver.IdleBeforeLogCheck);
        var result = await harness.AwaitRunAsync(run);
        Assert.Equal(GrokBuildDriver.InternalPromptDoneReason, result.CompletionReason);
        Assert.Equal(PromptId, result.CompletionEvidence?.PromptId);
        Assert.NotNull(result.ProcessTermination);
    }

    [Theory]
    [InlineData("unresolved-monitor-no-end")]
    [InlineData("unresolved-monitor-with-end")]
    [InlineData("background-bash-no-end")]
    [InlineData("background-bash-in-flight-with-end")]
    [InlineData("spawn-subagent-bg-with-end")]
    [InlineData("ambiguous-monitor-without-id")]
    [InlineData("monitor-timed-out-false-only")]
    public async Task PrematureExitWithUnresolvedBackgroundWorkFailsAndPreservesSessionId(string caseKind)
    {
        using var harness = new GrokRescueHarness();
        await using var runLog = TestRunLogs.CreateLog(harness.Time);
        var run = harness.Driver.RunAsync(Request(), runLog, onStdoutLine: null, CancellationToken.None);
        await harness.StartedAsync();
        harness.Runner.EmitStdout("""{"type":"text","data":"partial"}""");

        switch (caseKind)
        {
            case "unresolved-monitor-no-end":
                harness.Runner.EmitStdout("""{"type":"tool_call","toolCallId":"call_m1","toolName":"Monitor","kind":"think"}""");
                harness.Runner.EmitStdout("""{"type":"tool_call_update","toolCallId":"call_m1","status":"completed","rawOutput":{"type":"Monitor","taskId":"bg1","status":"monitoring"}}""");
                break;
            case "unresolved-monitor-with-end":
                harness.Runner.EmitStdout("""{"type":"tool_call","toolCallId":"call_m1","toolName":"Monitor","kind":"think"}""");
                harness.Runner.EmitStdout("""{"type":"tool_call_update","toolCallId":"call_m1","status":"completed","rawOutput":{"type":"Monitor","taskId":"bg1","status":"monitoring"}}""");
                harness.Runner.CompleteNaturally(NaturalResult());
                break;
            case "background-bash-no-end":
                harness.Runner.EmitStdout("""{"type":"tool_call","toolCallId":"call_b1","toolName":"Bash","kind":"execute","rawInput":{"command":"sleep 10","run_in_background":true}}""");
                harness.Runner.EmitStdout("""{"type":"tool_call_update","toolCallId":"call_b1","status":"completed","rawOutput":{"type":"BackgroundTaskStarted","taskId":"bg_bash"}}""");
                break;
            case "background-bash-in-flight-with-end":
                harness.Runner.EmitStdout("""{"type":"tool_call","toolCallId":"call_b1","toolName":"Bash","kind":"execute","rawInput":{"command":"sleep 10","run_in_background":true}}""");
                harness.Runner.CompleteNaturally(NaturalResult());
                break;
            case "spawn-subagent-bg-with-end":
                harness.Runner.EmitStdout("""{"type":"tool_call","toolCallId":"call_s1","toolName":"spawn_subagent","kind":"other","rawInput":{"background":true}}""");
                harness.Runner.EmitStdout("""{"type":"tool_call_update","toolCallId":"call_s1","status":"completed","rawOutput":{"text":"subagent_id: sub_1"}}""");
                harness.Runner.CompleteNaturally(NaturalResult());
                break;
            case "ambiguous-monitor-without-id":
                harness.Runner.EmitStdout("""{"type":"tool_call","toolName":"Monitor","kind":"think"}""");
                break;
            case "monitor-timed-out-false-only":
                harness.Runner.EmitStdout("""{"type":"tool_call","toolCallId":"call_m1","toolName":"Monitor","kind":"think"}""");
                harness.Runner.EmitStdout("""{"type":"tool_call_update","toolCallId":"call_m1","status":"completed","rawOutput":{"type":"Monitor","taskId":"bg1","status":"monitoring"}}""");
                harness.Runner.EmitStdout("""{"type":"tool_call_update","toolCallId":"call_m1","status":"completed","rawOutput":{"type":"Monitor","taskId":"bg1","timed_out":false}}""");
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(caseKind), caseKind, null);
        }

        if (caseKind is not ("unresolved-monitor-with-end" or "spawn-subagent-bg-with-end" or "background-bash-in-flight-with-end"))
        {
            harness.Runner.CompleteNaturally(new ProcessRunResult(0, string.Empty, string.Empty));
        }

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(async () => await run.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal("grok_incomplete_background_wait", failure.Data[CliJson.FailureKindKey]);
        Assert.Equal(SessionId, runLog.BoundSessionId);
    }

    [Theory]
    [InlineData("non-terminal-stop-reason")]
    [InlineData("no-end-prompt-failed")]
    [InlineData("no-end-prompt-in-flight")]
    [InlineData("no-end-wake-pending")]
    [InlineData("no-end-unreadable-log")]
    [InlineData("no-end-empty-log")]
    [InlineData("end-with-wake-conflict")]
    [InlineData("end-with-queued-followup")]
    public async Task NaturalExitWithIndeterminateStateFailsAndPreservesSessionId(string caseKind)
    {
        using var harness = new GrokRescueHarness();
        IGrokUnifiedLogReader reader = caseKind == "no-end-unreadable-log"
            ? new ThrowingGrokLogReader()
            : harness.Log;
        var driver = new GrokBuildDriver(harness.Runner, harness.Time, reader, allocateSessionId: static () => SessionId);
        await using var runLog = TestRunLogs.CreateLog(harness.Time);
        var run = driver.RunAsync(Request(), runLog, onStdoutLine: null, CancellationToken.None);
        await harness.StartedAsync();
        harness.Runner.EmitStdout("""{"type":"text","data":"partial"}""");

        switch (caseKind)
        {
            case "non-terminal-stop-reason":
                harness.Runner.EmitStdout("""{"type":"end","stopReason":"tool_use","sessionId":"01a15136-771a-7363-924b-9e5bb063b27b"}""");
                break;
            case "no-end-prompt-failed":
                harness.Append(MeasuredLog(ok: false));
                break;
            case "no-end-prompt-in-flight":
                harness.Append(MeasuredLog(includeDone: false));
                break;
            case "no-end-wake-pending":
                harness.Append(
                    MeasuredLog()
                    + Shell("2026-10-18T23:00:00.000Z", "shell.task_wake.bridge_admission", Pid, SessionId, Version, new { admitted = true, enqueued = true, monitor = true, task_id = "bg1" })
                    + "\n");
                break;
            case "no-end-unreadable-log":
            case "no-end-empty-log":
                break;
            case "end-with-wake-conflict":
                harness.Append(
                    MeasuredLog()
                    + Shell("2026-10-18T23:00:00.000Z", "shell.task_wake.bridge_admission", Pid, SessionId, Version, new { admitted = true, enqueued = true, monitor = true, task_id = "bg1" })
                    + "\n");
                harness.Runner.CompleteNaturally(NaturalResult());
                break;
            case "end-with-queued-followup":
                harness.Append(
                    MeasuredLog()
                    + Shell("2026-10-18T23:00:00.000Z", "shell.prompt.queued", Pid, SessionId, Version, new { prompt_id = "followup-prompt-1" })
                    + "\n");
                harness.Runner.CompleteNaturally(NaturalResult());
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(caseKind), caseKind, null);
        }

        if (caseKind is not ("end-with-wake-conflict" or "end-with-queued-followup"))
        {
            harness.Runner.CompleteNaturally(new ProcessRunResult(0, string.Empty, string.Empty));
        }

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(async () => await run.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal("grok_internal_state_indeterminate", failure.Data[CliJson.FailureKindKey]);
        Assert.Equal(SessionId, runLog.BoundSessionId);
    }

    [Fact]
    public async Task RetrievedTaskWakeAllowsNaturalEndTurn()
    {
        using var harness = new GrokRescueHarness();
        var run = harness.Start(Request());
        await harness.StartedAsync();
        const string taskId = "37943b18-5bf8-4cd0-94d2-87352f0d15cf";
        harness.Runner.EmitStdout("""{"type":"text","data":"final answer"}""");
        EmitBackgroundTask(harness.Runner, "call_bg", taskId);
        harness.Append(MeasuredLog(includeDone: false) + TaskWakeLog(taskId));
        EmitTerminalTaskOutput(harness.Runner, "call_out", taskId, "failed");
        harness.Append(DoneLine() + "\n");
        harness.Runner.EmitStdout("""{"type":"end","stopReason":"end_turn","sessionId":"01a15136-771a-7363-924b-9e5bb063b27b"}""");
        harness.Runner.CompleteNaturally(new ProcessRunResult(0, string.Empty, string.Empty));

        var result = await harness.AwaitRunAsync(run);
        Assert.Equal(0, result.ExitCode);
        Assert.Null(result.CompletionReason);
        Assert.Equal("final answer", result.OutputText);
        Assert.Equal(SessionId, result.SessionId);
    }

    [Fact]
    public async Task UnretrievedTaskWakeFailsNaturalExitAndNamesTheTask()
    {
        using var harness = new GrokRescueHarness();
        var run = harness.Start(Request());
        await harness.StartedAsync();
        const string taskId = "37943b18-5bf8-4cd0-94d2-87352f0d15cf";
        harness.Runner.EmitStdout("""{"type":"text","data":"partial"}""");
        EmitBackgroundTask(harness.Runner, "call_bg", taskId);
        harness.Append(MeasuredLog(includeDone: false) + TaskWakeLog(taskId) + DoneLine() + "\n");

        await harness.AdvanceUntilReadAsync(run, minimumReads: 1);
        Assert.False(run.IsCompleted);

        harness.Runner.EmitStdout("""{"type":"end","stopReason":"end_turn","sessionId":"01a15136-771a-7363-924b-9e5bb063b27b"}""");
        harness.Runner.CompleteNaturally(new ProcessRunResult(0, string.Empty, string.Empty));
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(async () => await harness.AwaitRunAsync(run));
        Assert.Equal("grok_internal_state_indeterminate", failure.Data[CliJson.FailureKindKey]);
        Assert.Contains(taskId, failure.Message, StringComparison.Ordinal);
        var summary = Assert.IsType<string>(failure.Data[CliJson.FailureSummaryKey]);
        Assert.Contains(taskId, summary, StringComparison.Ordinal);
    }

    [Fact]
    public async Task BackgroundBashCompletionAndAlreadyExitedAllowNaturalEndTurn()
    {
        using var harness = new GrokRescueHarness();
        var run = harness.Start(Request());
        await harness.StartedAsync();
        const string taskId = "call-986e3ffe-13f9-47d2-9a70-65173764107f-49";
        const string toolCallId = "call_bg";
        harness.Runner.EmitStdout("""{"type":"text","data":"final answer"}""");
        EmitBashUpdate(harness.Runner, toolCallId, "in_progress", 0);
        EmitRunningBackgroundTask(harness.Runner, toolCallId, taskId);
        harness.Append(MeasuredLog(includeDone: false) + UnstartedTaskWakeLog(taskId));
        EmitBashUpdate(harness.Runner, toolCallId, null, 0);
        EmitAlreadyExited(harness.Runner, "call_kill", taskId);
        harness.Append(DoneLine() + "\n");
        harness.Runner.EmitStdout("""{"type":"end","stopReason":"end_turn","sessionId":"01a15136-771a-7363-924b-9e5bb063b27b"}""");
        harness.Runner.CompleteNaturally(new ProcessRunResult(0, string.Empty, string.Empty));

        var result = await harness.AwaitRunAsync(run);
        Assert.Equal(0, result.ExitCode);
        Assert.Null(result.CompletionReason);
        Assert.Equal("final answer", result.OutputText);
        Assert.Equal(SessionId, result.SessionId);
    }

    [Fact]
    public async Task BackgroundBashCompletionAloneAllowsNaturalEndTurn()
    {
        using var harness = new GrokRescueHarness();
        var run = harness.Start(Request());
        await harness.StartedAsync();
        const string taskId = "37943b18-5bf8-4cd0-94d2-87352f0d15cf";
        harness.Runner.EmitStdout("""{"type":"text","data":"final answer"}""");
        EmitRunningBackgroundTask(harness.Runner, "call_bg", taskId);
        harness.Append(MeasuredLog(includeDone: false) + TaskWakeLog(taskId));
        EmitBashUpdate(harness.Runner, "call_bg", null, 1);
        harness.Append(DoneLine() + "\n");
        harness.Runner.EmitStdout("""{"type":"end","stopReason":"end_turn","sessionId":"01a15136-771a-7363-924b-9e5bb063b27b"}""");
        harness.Runner.CompleteNaturally(new ProcessRunResult(0, string.Empty, string.Empty));

        var result = await harness.AwaitRunAsync(run);
        Assert.Equal(0, result.ExitCode);
        Assert.Null(result.CompletionReason);
        Assert.Equal("final answer", result.OutputText);
        Assert.Equal(SessionId, result.SessionId);
    }

    [Fact]
    public async Task AlreadyExitedAloneAllowsNaturalEndTurn()
    {
        using var harness = new GrokRescueHarness();
        var run = harness.Start(Request());
        await harness.StartedAsync();
        const string taskId = "37943b18-5bf8-4cd0-94d2-87352f0d15cf";
        harness.Runner.EmitStdout("""{"type":"text","data":"final answer"}""");
        EmitRunningBackgroundTask(harness.Runner, "call_bg", taskId);
        harness.Append(MeasuredLog(includeDone: false) + TaskWakeLog(taskId));
        EmitAlreadyExited(harness.Runner, "call_kill", taskId);
        harness.Append(DoneLine() + "\n");
        harness.Runner.EmitStdout("""{"type":"end","stopReason":"end_turn","sessionId":"01a15136-771a-7363-924b-9e5bb063b27b"}""");
        harness.Runner.CompleteNaturally(new ProcessRunResult(0, string.Empty, string.Empty));

        var result = await harness.AwaitRunAsync(run);
        Assert.Equal(0, result.ExitCode);
        Assert.Null(result.CompletionReason);
        Assert.Equal("final answer", result.OutputText);
        Assert.Equal(SessionId, result.SessionId);
    }

    [Fact]
    public async Task StartBlockedWithoutBashOrAlreadyExitedFailsNaturalEndTurn()
    {
        using var harness = new GrokRescueHarness();
        var run = harness.Start(Request());
        await harness.StartedAsync();
        const string taskId = "37943b18-5bf8-4cd0-94d2-87352f0d15cf";
        harness.Runner.EmitStdout("""{"type":"text","data":"partial"}""");
        EmitRunningBackgroundTask(harness.Runner, "call_bg", taskId);
        harness.Append(MeasuredLog(includeDone: false) + UnstartedTaskWakeLog(taskId) + DoneLine() + "\n");

        await harness.AdvanceUntilReadAsync(run, minimumReads: 1);
        Assert.False(run.IsCompleted);

        harness.Runner.EmitStdout("""{"type":"end","stopReason":"end_turn","sessionId":"01a15136-771a-7363-924b-9e5bb063b27b"}""");
        harness.Runner.CompleteNaturally(new ProcessRunResult(0, string.Empty, string.Empty));
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(async () => await harness.AwaitRunAsync(run));
        Assert.Equal("grok_internal_state_indeterminate", failure.Data[CliJson.FailureKindKey]);
        Assert.Contains(taskId, failure.Message, StringComparison.Ordinal);
        var summary = Assert.IsType<string>(failure.Data[CliJson.FailureSummaryKey]);
        Assert.Contains(taskId, summary, StringComparison.Ordinal);
    }

    [Fact]
    public async Task BashCompletionOfOneTaskLeavesTheOtherWakeUnretrieved()
    {
        using var harness = new GrokRescueHarness();
        var run = harness.Start(Request());
        await harness.StartedAsync();
        const string retrieved = "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa";
        const string pending = "bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb";
        harness.Runner.EmitStdout("""{"type":"text","data":"partial"}""");
        EmitRunningBackgroundTask(harness.Runner, "call_a", retrieved);
        EmitRunningBackgroundTask(harness.Runner, "call_b", pending);
        harness.Append(MeasuredLog(includeDone: false) + TaskWakeLog(retrieved) + TaskWakeLog(pending) + DoneLine() + "\n");
        EmitBashUpdate(harness.Runner, "call_a", null, 0);

        await harness.AdvanceUntilReadAsync(run, minimumReads: 1);
        Assert.False(run.IsCompleted);

        harness.Runner.EmitStdout("""{"type":"end","stopReason":"end_turn","sessionId":"01a15136-771a-7363-924b-9e5bb063b27b"}""");
        harness.Runner.CompleteNaturally(new ProcessRunResult(0, string.Empty, string.Empty));
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(async () => await harness.AwaitRunAsync(run));
        Assert.Equal("grok_internal_state_indeterminate", failure.Data[CliJson.FailureKindKey]);
        Assert.Contains(pending, failure.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(retrieved, failure.Message, StringComparison.Ordinal);
        var summary = Assert.IsType<string>(failure.Data[CliJson.FailureSummaryKey]);
        Assert.Contains(pending, summary, StringComparison.Ordinal);
        Assert.DoesNotContain(retrieved, summary, StringComparison.Ordinal);
    }

    [Fact]
    public void StartupBashAndStringExitCodeDoNotRetrieveBackgroundCommand()
    {
        using var log = TestRunLogs.CreateLog();
        var accumulator = new GrokStreamAccumulator(log);
        const string taskId = "bg_bash";

        accumulator.OnStdoutLine("""{"type":"tool_call_update","toolCallId":"call_b1","status":"in_progress","rawOutput":{"type":"Bash","exit_code":0}}""");
        Assert.DoesNotContain(taskId, accumulator.GetWatchSnapshot().RetrievedBackgroundTaskIds);

        accumulator.OnStdoutLine("""{"type":"tool_call_update","toolCallId":"call_b1","status":"completed","rawOutput":{"type":"BackgroundTaskStarted","task_id":"bg_bash","status":"running"}}""");
        var started = accumulator.GetWatchSnapshot();
        Assert.DoesNotContain(taskId, started.RetrievedBackgroundTaskIds);
        Assert.True(started.HasPendingBackgroundWork);

        accumulator.OnStdoutLine("""{"type":"tool_call_update","toolCallId":"call_b1","status":"in_progress","rawOutput":{"type":"Bash","exit_code":0}}""");
        var startup = accumulator.GetWatchSnapshot();
        Assert.DoesNotContain(taskId, startup.RetrievedBackgroundTaskIds);
        Assert.False(startup.HasInFlightForegroundTool);
        Assert.True(startup.HasPendingBackgroundWork);

        accumulator.OnStdoutLine("""{"type":"tool_call_update","toolCallId":"call_b1","status":null,"rawOutput":{"type":"Bash","exit_code":"0"}}""");
        Assert.DoesNotContain(taskId, accumulator.GetWatchSnapshot().RetrievedBackgroundTaskIds);

        accumulator.OnStdoutLine("""{"type":"tool_call_update","toolCallId":"call_b1","status":null,"rawOutput":{"type":"Bash","exit_code":0,"output_for_prompt":"hits=1"}}""");
        var retrieved = accumulator.GetWatchSnapshot();
        Assert.Contains(taskId, retrieved.RetrievedBackgroundTaskIds);
        Assert.False(retrieved.HasPendingBackgroundWork);
        Assert.False(retrieved.HasInFlightForegroundTool);
    }

    [Fact]
    public async Task StartingOneQueuedTaskWakeLeavesTheOtherUnretrievedOnNaturalEndTurn()
    {
        using var harness = new GrokRescueHarness();
        var run = harness.Start(Request());
        await harness.StartedAsync();
        const string started = "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa";
        const string pending = "bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb";
        harness.Runner.EmitStdout("""{"type":"text","data":"partial"}""");
        harness.Append(
            MeasuredLog()
            + TaskWakeLog(started)
            + TaskWakeLog(pending)
            + Shell("2026-10-19T01:00:00.100Z", "shell.handle_prompt.start", Pid, SessionId, Version, new { prompt_id = "task-completed-" + started, block_count = 1 })
            + "\n"
            + DoneLine("2026-10-19T01:00:01.000Z", Pid, SessionId, "task-completed-" + started, Version, ok: true)
            + "\n");

        await harness.AdvanceUntilReadAsync(run, minimumReads: 1);
        Assert.False(run.IsCompleted);

        harness.Runner.EmitStdout("""{"type":"end","stopReason":"end_turn","sessionId":"01a15136-771a-7363-924b-9e5bb063b27b"}""");
        harness.Runner.CompleteNaturally(new ProcessRunResult(0, string.Empty, string.Empty));
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(async () => await harness.AwaitRunAsync(run));
        Assert.Equal("grok_internal_state_indeterminate", failure.Data[CliJson.FailureKindKey]);
        Assert.Contains(pending, failure.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(started, failure.Message, StringComparison.Ordinal);
        var summary = Assert.IsType<string>(failure.Data[CliJson.FailureSummaryKey]);
        Assert.Contains(pending, summary, StringComparison.Ordinal);
        Assert.DoesNotContain(started, summary, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RetrievedTaskWakeRescuesCompletedPromptWhenProcessStaysUp()
    {
        using var harness = new GrokRescueHarness();
        var run = harness.Start(Request());
        await harness.StartedAsync();
        const string taskId = "37943b18-5bf8-4cd0-94d2-87352f0d15cf";
        harness.Runner.EmitStdout("""{"type":"text","data":"final answer"}""");
        EmitBackgroundTask(harness.Runner, "call_bg", taskId);
        EmitTerminalTaskOutput(harness.Runner, "call_out", taskId, "failed");
        harness.Append(MeasuredLog(includeDone: false) + TaskWakeLog(taskId) + DoneLine() + "\n");

        await harness.AdvanceUntilReadAsync(run, minimumReads: 1);
        var result = await harness.AwaitRunAsync(run);
        Assert.Equal(GrokBuildDriver.InternalPromptDoneReason, result.CompletionReason);
        Assert.Equal(PromptId, result.CompletionEvidence?.PromptId);
        Assert.Equal("final answer", result.OutputText);
    }

    [Fact]
    public async Task UnrelatedPidAndSessionMonitorEventsDoNotSuppressTargetRescue()
    {
        using var harness = new GrokRescueHarness();
        var run = harness.Start(Request());
        await harness.StartedAsync();
        harness.EmitReport();
        harness.Append(
            Shell("2026-10-18T22:51:28.000Z", "shell.tool.exec_done", Pid + 99, "99999999-9999-9999-9999-999999999999", Version, new { tool_name = "monitor", tool_call_id = "other_call", success = true })
            + "\n"
            + Shell("2026-10-18T22:51:28.100Z", "shell.task_wake.bridge_admission", Pid + 99, "99999999-9999-9999-9999-999999999999", Version, new { admitted = true, enqueued = true, monitor = true, task_id = "other_bg" })
            + "\n"
            + MeasuredLog());

        harness.Time.Advance(GrokBuildDriver.IdleBeforeLogCheck);
        var result = await harness.AwaitRunAsync(run);
        Assert.Equal(GrokBuildDriver.InternalPromptDoneReason, result.CompletionReason);
        Assert.Equal(PromptId, result.CompletionEvidence?.PromptId);
    }

    [Theory]
    [InlineData("turn1-ok-false")]
    [InlineData("turn2-ok-false")]
    public async Task OkFalseInTurn1OrPostWakeTurn2DoesNotRescue(string caseKind)
    {
        using var harness = new GrokRescueHarness();
        var run = harness.Start(Request());
        await harness.StartedAsync();
        harness.Runner.EmitStdout("""{"type":"text","data":"partial"}""");
        if (caseKind == "turn1-ok-false")
        {
            harness.Append(MeasuredLog(ok: false));
        }
        else
        {
            harness.Append(
                MeasuredLog()
                + Shell("2026-10-18T23:00:00.000Z", "shell.task_wake.bridge_admission", Pid, SessionId, Version, new { admitted = true, enqueued = true, monitor = true, task_id = "bg1" })
                + "\n"
                + Shell("2026-10-18T23:00:00.100Z", "shell.handle_prompt.start", Pid, SessionId, Version, new { prompt_id = "task-completed-bg1", block_count = 1 })
                + "\n"
                + DoneLine("2026-10-18T23:00:02.000Z", Pid, SessionId, "task-completed-bg1", Version, ok: false)
                + "\n");
        }

        await harness.AdvanceUntilReadAsync(run, minimumReads: 2);
        Assert.False(run.IsCompleted);
        Assert.False(harness.Runner.LastRequest!.Completion!.IsSignaled);

        harness.Runner.CompleteNaturally(new ProcessRunResult(0, string.Empty, string.Empty));
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(async () => await harness.AwaitRunAsync(run));
        Assert.Equal("grok_internal_state_indeterminate", failure.Data[CliJson.FailureKindKey]);
    }

    [Fact]
    public async Task CancellationWhileMonitorWaitIsSuppressedCancelsCleanly()
    {
        using var harness = new GrokRescueHarness();
        using var cts = new CancellationTokenSource();
        var run = harness.Start(Request(), cts.Token);
        await harness.StartedAsync();
        harness.Runner.EmitStdout("""{"type":"text","data":"waiting"}""");
        harness.Runner.EmitStdout("""{"type":"tool_call","toolCallId":"call_m1","toolName":"Monitor","kind":"think"}""");
        harness.Runner.EmitStdout("""{"type":"tool_call_update","toolCallId":"call_m1","status":"completed","rawOutput":{"type":"Monitor","taskId":"bg1","status":"monitoring"}}""");
        harness.Append(MeasuredLog());

        await harness.AdvanceUntilReadAsync(run, minimumReads: 2);
        Assert.False(run.IsCompleted);

        cts.Cancel();
        harness.Runner.CompleteNaturally(new ProcessRunResult(null, string.Empty, string.Empty, new ProcessTerminationInfo(ProcessTerminationStatus.Exited, true)));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await run.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public async Task StreamProgressAfterMonitorSuppressionResetsIdleCheckAndRescuesLaterHang()
    {
        using var harness = new GrokRescueHarness();
        var run = harness.Start(Request());
        await harness.StartedAsync();
        harness.Runner.EmitStdout("""{"type":"text","data":"step1 "}""");
        harness.Runner.EmitStdout("""{"type":"tool_call","toolCallId":"call_m1","toolName":"Monitor","kind":"think"}""");
        harness.Runner.EmitStdout("""{"type":"tool_call_update","toolCallId":"call_m1","status":"completed","rawOutput":{"type":"Monitor","taskId":"bg1","status":"monitoring"}}""");
        harness.Append(MeasuredLog());

        // 初回 5 分アイドルは monitor 継続中のため抑止される。
        await harness.AdvanceUntilReadAsync(run, minimumReads: 1);
        Assert.False(run.IsCompleted);

        // その後 Turn 2 の進捗が出力され、monitor が解決した後に無音ハングすると再度 5 分後に回収される。
        harness.Runner.EmitStdout("""{"type":"tool_call_update","toolCallId":"call_out1","status":"completed","rawOutput":{"type":"TaskOutput","Result":{"task_id":"bg1","status":"completed","exitCode":0}}}""");
        harness.Runner.EmitStdout("""{"type":"text","data":"step2"}""");
        harness.Append(
            Shell("2026-10-18T23:00:00.000Z", "shell.task_wake.bridge_admission", Pid, SessionId, Version, new { admitted = true, enqueued = true, monitor = true, task_id = "bg1" })
            + "\n"
            + Shell("2026-10-18T23:00:00.100Z", "shell.handle_prompt.start", Pid, SessionId, Version, new { prompt_id = "task-completed-bg1", block_count = 1 })
            + "\n"
            + DoneLine("2026-10-18T23:00:02.000Z", Pid, SessionId, "task-completed-bg1", Version, ok: true)
            + "\n");

        // Progress 直後は再チェックしないこと（20s では未完了）。
        harness.Time.Advance(GrokBuildDriver.LogRecheckInterval);
        await Task.Delay(50);
        Assert.False(run.IsCompleted);

        // Progress から 5 分後に Turn 2 を回収する。
        harness.Time.Advance(GrokBuildDriver.IdleBeforeLogCheck);
        var result = await harness.AwaitRunAsync(run);
        Assert.Equal(GrokBuildDriver.InternalPromptDoneReason, result.CompletionReason);
        Assert.Equal("task-completed-bg1", result.CompletionEvidence?.PromptId);
        Assert.Equal("step1 step2", result.OutputText);
    }

    [Fact]
    public async Task AttentionWakesWaitOnceAndFailureKeepsObservedOutput()
    {
        using var harness = new GrokRescueHarness();
        var store = Directory.CreateTempSubdirectory("caf-grok-attention-").FullName;
        var service = new AgentJobService(harness.CreateFacade(), store, harness.Time);
        var tools = new AgentTools(service, NullLoggerFactory.Instance);
        var request = Request();
        var started = service.Start("req-attention", request);
        await harness.StartedAsync();
        harness.Runner.EmitStdout("""{"type":"text","data":"plan "}""");
        harness.Runner.EmitStdout("""{"type":"tool_call","toolCallId":"call_bg","toolName":"bash","status":"in_progress"}""");
        EmitBackgroundTask(harness.Runner, "call_bg", "bg1");
        harness.Runner.EmitStdout("""{"type":"text","data":"open the device page"}""");
        harness.Append(MeasuredLog());

        var running = service.Get(started.JobId);
        Assert.Equal(AgentJobStatus.Running, running.Status);
        Assert.Null(running.Attention);
        Assert.Equal(new AgentObservedOutput("open the device page", AgentObservedOutputScope.LatestMessage), running.ObservedOutput);

        harness.Time.Advance(GrokBuildDriver.IdleBeforeAttentionCheck);
        using (var waited = JsonDocument.Parse(await tools.WaitAgentJob(started.JobId, timeout_seconds: 30)))
        {
            var root = waited.RootElement;
            Assert.Equal(AgentJobStatus.Running, root.GetProperty("status").GetString());
            Assert.Equal(AgentJobAttentionKind.TurnEndedBackgroundPending, root.GetProperty("attention").GetProperty("kind").GetString());
            Assert.Contains("bg1", root.GetProperty("attention").GetProperty("pendingDescription").GetString(), StringComparison.Ordinal);
            Assert.Equal("open the device page", root.GetProperty("observedOutput").GetProperty("text").GetString());
            Assert.Equal(AgentObservedOutputScope.LatestMessage, root.GetProperty("observedOutput").GetProperty("scope").GetString());
        }

        // get は通知状態を変えず、通知済み attention では wait を早期復帰させない。
        Assert.NotNull(service.Get(started.JobId).Attention);
        var secondWait = service.WaitAsync(started.JobId, timeoutSeconds: 30);
        await Task.Delay(100);
        Assert.False(secondWait.IsCompleted);

        harness.Runner.CompleteNaturally(new ProcessRunResult(
            1,
            string.Empty,
            "the wait for background work ran out after 600s",
            new ProcessTerminationInfo(ProcessTerminationStatus.Exited, false)));
        var failed = await secondWait.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(AgentJobStatus.Failed, failed.Status);
        Assert.Equal("non_zero_exit", failed.Failure!.Kind);
        Assert.Null(failed.Attention);
        Assert.Equal(new AgentObservedOutput("plan open the device page", AgentObservedOutputScope.All), failed.ObservedOutput);

        using (var got = JsonDocument.Parse(tools.GetAgentJob(started.JobId)))
        {
            Assert.False(got.RootElement.TryGetProperty("attention", out _));
            Assert.False(got.RootElement.TryGetProperty("result", out _));
            Assert.Equal(AgentObservedOutputScope.All, got.RootElement.GetProperty("observedOutput").GetProperty("scope").GetString());
        }

        var reloaded = new AgentJobService(harness.CreateFacade(), store, harness.Time).Start("req-attention", request);
        Assert.Equal(AgentJobStatus.Failed, reloaded.Status);
        Assert.Equal(failed.ObservedOutput, reloaded.ObservedOutput);
    }

    [Fact]
    public async Task AttentionWaitsForPromptDoneAndClearsOnProgress()
    {
        using var harness = new GrokRescueHarness();
        var observer = new RecordingRunObserver();
        var run = harness.StartObserved(Request(), observer);
        await harness.StartedAsync();
        harness.Runner.EmitStdout("""{"type":"tool_call","toolCallId":"call_bg","toolName":"bash","status":"in_progress"}""");
        EmitBackgroundTask(harness.Runner, "call_bg", "bg1");
        harness.Runner.EmitStdout("""{"type":"text","data":"waiting"}""");
        harness.Append(MeasuredLog(includeDone: false));

        harness.Time.Advance(GrokBuildDriver.IdleBeforeAttentionCheck);
        await WaitForAsync(() => harness.Log.Reads >= 1);
        await Task.Delay(50);
        Assert.Empty(observer.Changes);

        harness.Append(DoneLine() + "\n");
        harness.Time.Advance(GrokBuildDriver.LogRecheckInterval);
        await WaitForAsync(() => observer.Changes.Count == 1);
        Assert.Equal(AgentJobAttentionKind.TurnEndedBackgroundPending, observer.Changes[0]!.Kind);

        harness.Runner.EmitStdout("""{"type":"text","data":" more"}""");
        Assert.Equal(2, observer.Changes.Count);
        Assert.Null(observer.Changes[1]);
        Assert.Equal("waiting more", observer.Source!(false));
        Assert.False(run.IsCompleted);
    }

    [Fact]
    public async Task CancelKeepsObservedOutput()
    {
        using var harness = new GrokRescueHarness();
        var service = new AgentJobService(
            harness.CreateFacade(),
            Directory.CreateTempSubdirectory("caf-grok-cancel-observed-").FullName,
            harness.Time);
        var started = service.Start("req-cancel-observed", Request());
        await harness.StartedAsync();
        harness.Runner.EmitStdout("""{"type":"text","data":"first"}""");
        harness.Runner.EmitStdout("""{"type":"tool_call","toolCallId":"call_r","toolName":"read_file","status":"in_progress"}""");
        harness.Runner.EmitStdout("""{"type":"text","data":" second"}""");

        var cancelled = service.Cancel(started.JobId);
        Assert.Equal(AgentJobStatus.Cancelled, cancelled.Status);
        Assert.Equal(new AgentObservedOutput("first second", AgentObservedOutputScope.All), cancelled.ObservedOutput);
    }

    [Fact]
    public async Task CompletedJobDoesNotPublishObservedOutput()
    {
        using var harness = new GrokRescueHarness();
        var service = new AgentJobService(
            harness.CreateFacade(),
            Directory.CreateTempSubdirectory("caf-grok-completed-observed-").FullName,
            harness.Time);
        var tools = new AgentTools(service, NullLoggerFactory.Instance);
        var started = service.Start("req-completed-observed", Request());
        await harness.StartedAsync();
        harness.EmitReport();
        harness.Append(MeasuredLog());
        harness.Time.Advance(GrokBuildDriver.IdleBeforeLogCheck);
        using var waited = JsonDocument.Parse(await tools.WaitAgentJob(started.JobId, timeout_seconds: 30));
        Assert.Equal(AgentJobStatus.Completed, waited.RootElement.GetProperty("status").GetString());
        Assert.Equal("report", waited.RootElement.GetProperty("result").GetProperty("outputText").GetString());
        Assert.False(waited.RootElement.TryGetProperty("observedOutput", out _));
    }

    [Fact]
    public async Task ConfiguredBackgroundWaitTimeoutIsPassedToGrok()
    {
        using var harness = new GrokRescueHarness(settings: new StubGrokBuildSettingsSource(() => new GrokBuildSettings(900)));
        var run = harness.Start(Request());
        await harness.StartedAsync();
        var arguments = harness.Runner.LastRequest!.Arguments;
        var index = arguments.ToList().IndexOf("--background-wait-timeout");
        Assert.True(index >= 0);
        Assert.Equal("900", arguments[index + 1]);
        harness.Runner.CompleteNaturally(new ProcessRunResult(0, string.Empty, string.Empty));
        await Assert.ThrowsAnyAsync<Exception>(() => harness.AwaitRunAsync(run));

        Assert.DoesNotContain("--background-wait-timeout", GrokBuildDriver.BuildArguments(Request()));
    }

    [Fact]
    public async Task InvalidSettingsFailBeforeLaunchingGrok()
    {
        using var harness = new GrokRescueHarness(settings: new StubGrokBuildSettingsSource(
            () => throw new InvalidDataException("grokBuild.backgroundWaitTimeoutSeconds must be a positive integer.")));
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => harness.Start(Request()));
        Assert.Equal("config_invalid", CliJson.CreateFailure(ex).Kind);
        Assert.Equal(0, harness.Runner.CallCount);
    }

    [Theory]
    [InlineData("""{"grokBuild":{"backgroundWaitTimeoutSeconds":900}}""", 900)]
    [InlineData("""{"runLogViewer":{"enabled":true}}""", null)]
    [InlineData("""{"grokBuild":{}}""", null)]
    public void FileSettingsReadBackgroundWaitTimeout(string json, int? expected)
    {
        var path = Path.Combine(Directory.CreateTempSubdirectory("caf-grok-settings-").FullName, "config.json");
        File.WriteAllText(path, json);
        Assert.Equal(expected, new FileGrokBuildSettingsSource(path).Load().BackgroundWaitTimeoutSeconds);
    }

    [Theory]
    [InlineData("""{"grokBuild":{"backgroundWaitTimeoutSeconds":0}}""")]
    [InlineData("""{"grokBuild":{"backgroundWaitTimeoutSeconds":"900"}}""")]
    [InlineData("""{"grokBuild":{"backgroundWaitTimeoutSeconds":1.5}}""")]
    [InlineData("""{"grokBuild":900}""")]
    [InlineData("""{"grokBuild":""")]
    public void FileSettingsRejectInvalidValues(string json)
    {
        var path = Path.Combine(Directory.CreateTempSubdirectory("caf-grok-settings-").FullName, "config.json");
        File.WriteAllText(path, json);
        Assert.Throws<InvalidDataException>(() => new FileGrokBuildSettingsSource(path).Load());
    }

    [Fact]
    public void MissingSettingsFileUsesGrokDefault()
    {
        var path = Path.Combine(Directory.CreateTempSubdirectory("caf-grok-settings-").FullName, "config.json");
        Assert.Null(new FileGrokBuildSettingsSource(path).Load().BackgroundWaitTimeoutSeconds);
    }

    private static async Task WaitForAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException("Condition was not met.");
            }

            await Task.Delay(10);
        }
    }

    internal static string MeasuredLog(
        string version = Version,
        int pid = Pid,
        string sessionId = SessionId,
        string promptId = PromptId,
        bool ok = true,
        bool includeQueue = false,
        bool includeDone = true,
        string sessionMessage = "session created",
        string sessionTs = "2026-10-18T22:51:27.253Z",
        string startTs = "2026-10-18T22:51:27.427Z",
        string doneTs = "2026-10-19T00:59:04.377Z")
    {
        var builder = new StringBuilder();
        builder.AppendLine(Shell(sessionTs, sessionMessage, pid, sessionId, version, new { cwd = SampleCwd }));
        if (includeQueue)
        {
            builder.AppendLine(Shell("2026-10-18T22:51:27.300Z", "shell.prompt.queued", pid, sessionId, version, new { prompt_id = "task-completed-sample-a" }));
            builder.AppendLine(Shell("2026-10-18T22:51:27.310Z", "shell.prompt.queued", pid, sessionId, version, new { prompt_id = "task-completed-sample-b" }));
        }

        builder.AppendLine(Shell(startTs, "shell.handle_prompt.start", pid, sessionId, version, new { prompt_id = promptId, block_count = 1 }));
        if (includeDone)
        {
            builder.AppendLine(DoneLine(doneTs, pid, sessionId, promptId, version, ok));
        }

        return builder.ToString();
    }

    internal static string TaskWakeLog(string taskId)
    {
        return Shell("2026-10-18T23:00:00.000Z", "shell.task_wake.actor_admission", Pid, SessionId, Version, new { task_id = taskId, admitted = true })
            + "\n"
            + Shell("2026-10-18T23:00:00.001Z", "shell.prompt.queued", Pid, SessionId, Version, new { prompt_id = "task-completed-" + taskId, queue_depth = 1 })
            + "\n"
            + Shell("2026-10-18T23:00:00.002Z", "shell.task_wake.bridge_admission", Pid, SessionId, Version, new { task_id = taskId, monitor = false, enqueued = true, admitted = true })
            + "\n";
    }

    private static string UnstartedTaskWakeLog(string taskId)
    {
        return TaskWakeLog(taskId)
            + Shell(
                "2026-10-18T23:00:00.003Z",
                "shell.prompt.start_blocked",
                Pid,
                SessionId,
                Version,
                new { prompt_id = "task-completed-" + taskId, reason = "task_already_running", queue_depth = 2 })
            + "\n";
    }

    private static void EmitRunningBackgroundTask(RecordingProcessRunner runner, string toolCallId, string taskId)
    {
        runner.EmitStdout(JsonSerializer.Serialize(new
        {
            type = "tool_call_update",
            toolCallId,
            status = "completed",
            rawOutput = new
            {
                type = "BackgroundTaskStarted",
                task_id = taskId,
                status = "running",
            },
        }));
    }

    private static void EmitBashUpdate(RecordingProcessRunner runner, string toolCallId, string? status, object exitCode)
    {
        runner.EmitStdout(JsonSerializer.Serialize(new
        {
            type = "tool_call_update",
            toolCallId,
            status,
            rawOutput = new
            {
                type = "Bash",
                exit_code = exitCode,
            },
        }));
    }

    private static void EmitAlreadyExited(RecordingProcessRunner runner, string toolCallId, string taskId)
    {
        runner.EmitStdout(JsonSerializer.Serialize(new
        {
            type = "tool_call_update",
            toolCallId,
            status = "completed",
            rawOutput = new
            {
                type = "KillTask",
                Result = new
                {
                    task_id = taskId,
                    outcome = "already_exited",
                    message = "Task had already completed",
                },
            },
        }));
    }

    private static void EmitBackgroundTask(RecordingProcessRunner runner, string toolCallId, string taskId)
    {
        runner.EmitStdout(JsonSerializer.Serialize(new
        {
            type = "tool_call_update",
            toolCallId,
            status = "completed",
            rawOutput = new
            {
                type = "BackgroundTaskStarted",
                task_id = taskId,
                task_type = "bash",
            },
        }));
    }

    private static void EmitTerminalTaskOutput(RecordingProcessRunner runner, string toolCallId, string taskId, string status)
    {
        runner.EmitStdout(JsonSerializer.Serialize(new
        {
            type = "tool_call_update",
            toolCallId,
            status = "completed",
            rawOutput = new
            {
                type = "TaskOutput",
                Result = new
                {
                    task_id = taskId,
                    status,
                    exit_code = string.Equals(status, "failed", StringComparison.Ordinal) ? 1 : 0,
                },
            },
        }));
    }

    private static string DoneLine(
        string doneTs = "2026-10-19T00:59:04.377Z",
        int pid = Pid,
        string sessionId = SessionId,
        string promptId = PromptId,
        string version = Version,
        bool ok = true)
    {
        return Shell(doneTs, "shell.handle_prompt.done", pid, sessionId, version, new { prompt_id = promptId, ok });
    }

    private static string Shell(string timestamp, string message, int pid, string sessionId, string version, object? context)
    {
        var payload = new Dictionary<string, object?>
        {
            ["ts"] = timestamp,
            ["src"] = "shell",
            ["pid"] = pid,
            ["ver"] = version,
            ["lvl"] = "info",
            ["sid"] = sessionId,
            ["msg"] = message,
        };
        if (context is not null)
        {
            payload["ctx"] = context;
        }

        return JsonSerializer.Serialize(payload);
    }

    private static DateTimeOffset Parse(string text)
    {
        return DateTimeOffset.Parse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
    }
}

public class GrokPromptCorrelationTests
{
    [Fact]
    public void MeasuredFixtureBindsTheFirstPromptAndIgnoresQueueIds()
    {
        var correlation = Observe(Lines(GrokInternalCompletionTests.MeasuredLog(includeQueue: true)));
        Assert.False(correlation.IsAbandoned, correlation.AbandonReason);
        Assert.Null(correlation.Success);
        Assert.True(correlation.HasUnresolvedWake());
        var pending = correlation.DescribeUnresolvedWake();
        Assert.Contains("sample-a", pending, StringComparison.Ordinal);
        Assert.Contains("sample-b", pending, StringComparison.Ordinal);

        var retrieved = new HashSet<string>(StringComparer.Ordinal) { "sample-a", "sample-b" };
        var evidence = correlation.TryGetConfirmedCompletion(retrievedBackgroundTaskIds: retrieved);
        Assert.NotNull(evidence);
        Assert.Equal(GrokInternalCompletionTests.PromptId, evidence.PromptId);
        Assert.Equal(GrokInternalCompletionTests.SessionId, evidence.SessionId);
        Assert.Equal(GrokInternalCompletionTests.Pid, evidence.Pid);
        Assert.Equal(GrokInternalCompletionTests.Version, evidence.GrokVersion);
        Assert.DoesNotContain("task-completed", evidence.PromptId, StringComparison.Ordinal);
    }

    [Fact]
    public void PidReuseBeforeLaunchDoesNotBlockTheNewPrompt()
    {
        var oldDone = """{"ts":"2026-10-18T22:51:20.000Z","src":"shell","pid":56368,"ver":"1.0.62","lvl":"info","sid":"aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa","msg":"shell.handle_prompt.done","ctx":{"prompt_id":"old","ok":true}}""";
        var evidence = Accept([oldDone, .. Lines(GrokInternalCompletionTests.MeasuredLog())]);
        Assert.Equal(GrokInternalCompletionTests.PromptId, evidence.PromptId);
    }

    [Fact]
    public void FalseOkDoesNotFlipWhenALaterDoneSaysTrue()
    {
        var lines = Lines(GrokInternalCompletionTests.MeasuredLog(ok: false)).ToList();
        lines.Add("""{"ts":"2026-10-19T01:00:00.000Z","src":"shell","pid":56368,"ver":"1.0.62","lvl":"info","sid":"01a15136-771a-7363-924b-9e5bb063b27b","msg":"shell.handle_prompt.done","ctx":{"prompt_id":"ca33ed71-5085-487c-98d4-360d23921419","ok":true}}""");
        var correlation = Observe(lines);
        Assert.False(correlation.IsAbandoned);
        Assert.Null(correlation.Success);
    }

    [Fact]
    public void OtherSourceAndOtherPidAreIgnored()
    {
        var other = """{"ts":"2026-10-19T00:59:04.377Z","src":"app","pid":56368,"ver":"1.0.62","lvl":"info","sid":"01a15136-771a-7363-924b-9e5bb063b27b","msg":"shell.handle_prompt.done","ctx":{"prompt_id":"ca33ed71-5085-487c-98d4-360d23921419","ok":true}}""";
        var evidence = Accept([other, .. Lines(GrokInternalCompletionTests.MeasuredLog())]);
        Assert.Equal(GrokInternalCompletionTests.PromptId, evidence.PromptId);
    }

    [Theory]
    [InlineData("start-before-session")]
    [InlineData("done-before-start")]
    [InlineData("second-session")]
    [InlineData("missing-envelope")]
    public void InconsistentRecordsAbandon(string kind)
    {
        var correlation = Observe(Inconsistent(kind));
        Assert.True(correlation.IsAbandoned);
        Assert.Null(correlation.Success);
        Assert.False(string.IsNullOrWhiteSpace(correlation.AbandonReason));
    }

    [Fact]
    public void MonitorFollowUpTimedOutFalseAloneDoesNotClearWaitUntilExitCodeOrTimedOutTrue()
    {
        using var log = TestRunLogs.CreateLog();
        var accumulator = new GrokStreamAccumulator(log);
        accumulator.OnStdoutLine("""{"type":"tool_call","toolCallId":"call_m1","toolName":"Monitor","kind":"think"}""");
        accumulator.OnStdoutLine("""{"type":"tool_call_update","toolCallId":"call_m1","status":"completed","rawOutput":{"type":"Monitor","taskId":"bg1","status":"monitoring"}}""");

        // timed_out:false だけでは完了証拠にならず、monitor wait は維持される。
        accumulator.OnStdoutLine("""{"type":"tool_call_update","toolCallId":"call_m1","status":"completed","rawOutput":{"type":"Monitor","taskId":"bg1","timed_out":false}}""");
        var pendingSnapshot = accumulator.GetWatchSnapshot();
        Assert.True(pendingSnapshot.HasPendingBackgroundWork);
        Assert.DoesNotContain("call_m1", pendingSnapshot.ResolvedMonitorToolCalls);

        var monitorLog = Lines(GrokInternalCompletionTests.MeasuredLog(includeDone: false))
            .Append("""{"ts":"2026-10-18T22:51:28.000Z","src":"shell","pid":56368,"ver":"1.0.62","lvl":"info","sid":"01a15136-771a-7363-924b-9e5bb063b27b","msg":"shell.tool.exec_done","ctx":{"tool_name":"monitor","tool_call_id":"call_m1","success":true}}""")
            .Append("""{"ts":"2026-10-19T00:59:04.377Z","src":"shell","pid":56368,"ver":"1.0.62","lvl":"info","sid":"01a15136-771a-7363-924b-9e5bb063b27b","msg":"shell.handle_prompt.done","ctx":{"prompt_id":"ca33ed71-5085-487c-98d4-360d23921419","ok":true}}""");
        var correlation = Observe(monitorLog);
        Assert.True(correlation.HasUnresolvedMonitorWait(pendingSnapshot.ResolvedMonitorToolCalls));
        Assert.Null(correlation.TryGetConfirmedCompletion(pendingSnapshot.ResolvedMonitorToolCalls));

        // 数値 exit_code（または timed_out:true / terminal Result.status）が来たら解消する。
        accumulator.OnStdoutLine("""{"type":"tool_call_update","toolCallId":"call_m1","status":"completed","rawOutput":{"type":"Monitor","taskId":"bg1","timed_out":false,"exit_code":0}}""");
        var resolvedSnapshot = accumulator.GetWatchSnapshot();
        Assert.False(resolvedSnapshot.HasPendingBackgroundWork);
        Assert.Contains("call_m1", resolvedSnapshot.ResolvedMonitorToolCalls);
        Assert.False(correlation.HasUnresolvedMonitorWait(resolvedSnapshot.ResolvedMonitorToolCalls));
        Assert.NotNull(correlation.TryGetConfirmedCompletion(resolvedSnapshot.ResolvedMonitorToolCalls));
    }

    [Fact]
    public void TaskWakeSuppressedDoesNotDoubleResolveTwoPendingMonitors()
    {
        var lines = new List<string>(Lines(GrokInternalCompletionTests.MeasuredLog()))
        {
            """{"ts":"2026-10-18T22:51:28.000Z","src":"shell","pid":56368,"ver":"1.0.62","lvl":"info","sid":"01a15136-771a-7363-924b-9e5bb063b27b","msg":"shell.tool.exec_done","ctx":{"tool_name":"monitor","tool_call_id":"m1","success":true}}""",
            """{"ts":"2026-10-18T22:51:28.100Z","src":"shell","pid":56368,"ver":"1.0.62","lvl":"info","sid":"01a15136-771a-7363-924b-9e5bb063b27b","msg":"shell.tool.exec_done","ctx":{"tool_name":"monitor","tool_call_id":"m2","success":true}}""",
            """{"ts":"2026-10-18T23:00:00.000Z","src":"shell","pid":56368,"ver":"1.0.62","lvl":"info","sid":"01a15136-771a-7363-924b-9e5bb063b27b","msg":"shell.task_wake.suppressed","ctx":{"task_id":"bg1"}}""",
            """{"ts":"2026-10-18T23:00:00.100Z","src":"shell","pid":56368,"ver":"1.0.62","lvl":"info","sid":"01a15136-771a-7363-924b-9e5bb063b27b","msg":"shell.task_wake.bridge_admission","ctx":{"admitted":true,"enqueued":true,"monitor":true,"task_id":"bg1"}}""",
            """{"ts":"2026-10-18T23:00:00.200Z","src":"shell","pid":56368,"ver":"1.0.62","lvl":"info","sid":"01a15136-771a-7363-924b-9e5bb063b27b","msg":"shell.handle_prompt.start","ctx":{"prompt_id":"task-completed-bg1","block_count":1}}""",
            """{"ts":"2026-10-18T23:00:01.000Z","src":"shell","pid":56368,"ver":"1.0.62","lvl":"info","sid":"01a15136-771a-7363-924b-9e5bb063b27b","msg":"shell.handle_prompt.done","ctx":{"prompt_id":"task-completed-bg1","ok":true}}""",
        };

        var correlation = Observe(lines);
        Assert.False(correlation.IsAbandoned, correlation.AbandonReason);
        Assert.True(correlation.HasUnresolvedMonitorWait());
        Assert.Null(correlation.Success);

        // 2 つ目の task_wake + Turn 3 完了で全 monitor が解消される。
        correlation.Observe(
            """{"ts":"2026-10-18T23:00:02.000Z","src":"shell","pid":56368,"ver":"1.0.62","lvl":"info","sid":"01a15136-771a-7363-924b-9e5bb063b27b","msg":"shell.task_wake.bridge_admission","ctx":{"admitted":true,"enqueued":true,"monitor":true,"task_id":"bg2"}}""",
            GrokInternalCompletionTests.Pid,
            GrokInternalCompletionTests.Launch,
            null);
        correlation.Observe(
            """{"ts":"2026-10-18T23:00:02.100Z","src":"shell","pid":56368,"ver":"1.0.62","lvl":"info","sid":"01a15136-771a-7363-924b-9e5bb063b27b","msg":"shell.handle_prompt.start","ctx":{"prompt_id":"task-completed-bg2","block_count":1}}""",
            GrokInternalCompletionTests.Pid,
            GrokInternalCompletionTests.Launch,
            null);
        correlation.Observe(
            """{"ts":"2026-10-18T23:00:03.000Z","src":"shell","pid":56368,"ver":"1.0.62","lvl":"info","sid":"01a15136-771a-7363-924b-9e5bb063b27b","msg":"shell.handle_prompt.done","ctx":{"prompt_id":"task-completed-bg2","ok":true}}""",
            GrokInternalCompletionTests.Pid,
            GrokInternalCompletionTests.Launch,
            null);

        Assert.False(correlation.HasUnresolvedMonitorWait());
        Assert.Equal("task-completed-bg2", correlation.Success?.PromptId);
    }

    [Fact]
    public void WakeAdmissionWithoutTaskIdDoesNotResolvePendingMonitor()
    {
        var lines = new List<string>(Lines(GrokInternalCompletionTests.MeasuredLog(includeDone: false)))
        {
            """{"ts":"2026-10-18T22:51:28.000Z","src":"shell","pid":56368,"ver":"1.0.62","lvl":"info","sid":"01a15136-771a-7363-924b-9e5bb063b27b","msg":"shell.tool.exec_done","ctx":{"tool_name":"monitor","tool_call_id":"m1","success":true}}""",
            """{"ts":"2026-10-18T22:51:29.000Z","src":"shell","pid":56368,"ver":"1.0.62","lvl":"info","sid":"01a15136-771a-7363-924b-9e5bb063b27b","msg":"shell.handle_prompt.done","ctx":{"prompt_id":"ca33ed71-5085-487c-98d4-360d23921419","ok":true}}""",
            """{"ts":"2026-10-18T23:00:00.000Z","src":"shell","pid":56368,"ver":"1.0.62","lvl":"info","sid":"01a15136-771a-7363-924b-9e5bb063b27b","msg":"shell.task_wake.bridge_admission","ctx":{"admitted":true,"enqueued":true,"monitor":true}}""",
        };

        var correlation = Observe(lines);
        Assert.False(correlation.IsAbandoned, correlation.AbandonReason);
        Assert.True(correlation.HasUnresolvedMonitorWait());
        Assert.Null(correlation.Success);
    }

    [Fact]
    public void RetrievedWakeIsNotPendingAndUnretrievedWakeNamesOnlyThatTask()
    {
        const string retrieved = "37943b18-5bf8-4cd0-94d2-87352f0d15cf";
        const string unretrieved = "cb563616-2b24-468d-b0a7-3d3ce45db81c";
        var lines = new List<string>(Lines(GrokInternalCompletionTests.MeasuredLog(includeDone: false)));
        lines.AddRange(Lines(GrokInternalCompletionTests.TaskWakeLog(retrieved)));
        lines.AddRange(Lines(GrokInternalCompletionTests.TaskWakeLog(unretrieved)));
        lines.Add(DoneLineForCorrelation());

        var correlation = Observe(lines.Where(line => !string.IsNullOrWhiteSpace(line)));
        Assert.False(correlation.IsAbandoned, correlation.AbandonReason);
        Assert.True(correlation.IsWakePending);
        Assert.Null(correlation.Success);

        var retrievedIds = new HashSet<string>(StringComparer.Ordinal) { retrieved };
        Assert.True(correlation.HasUnresolvedWake(retrievedIds));
        var description = correlation.DescribeUnresolvedWake(retrievedIds);
        Assert.Contains(unretrieved, description, StringComparison.Ordinal);
        Assert.DoesNotContain(retrieved, description, StringComparison.Ordinal);
        Assert.Null(correlation.TryGetConfirmedCompletion(retrievedBackgroundTaskIds: retrievedIds));

        retrievedIds.Add(unretrieved);
        Assert.False(correlation.HasUnresolvedWake(retrievedIds));
        Assert.Equal(GrokInternalCompletionTests.PromptId, correlation.TryGetConfirmedCompletion(retrievedBackgroundTaskIds: retrievedIds)?.PromptId);
    }

    [Fact]
    public void BlockWaitedConsumesOnlyThatQueuedWake()
    {
        const string consumed = "37943b18-5bf8-4cd0-94d2-87352f0d15cf";
        const string pending = "cb563616-2b24-468d-b0a7-3d3ce45db81c";
        var lines = new List<string>(Lines(GrokInternalCompletionTests.MeasuredLog(includeDone: false)));
        lines.AddRange(Lines(GrokInternalCompletionTests.TaskWakeLog(consumed)));
        lines.AddRange(Lines(GrokInternalCompletionTests.TaskWakeLog(pending)));
        lines.Add(
            """{"ts":"2026-10-18T23:00:01.000Z","src":"shell","pid":56368,"ver":"1.0.62","lvl":"info","sid":"01a15136-771a-7363-924b-9e5bb063b27b","msg":"shell.task_wake.suppressed","ctx":{"task_id":"37943b18-5bf8-4cd0-94d2-87352f0d15cf","block_waited":true,"explicitly_killed":false}}""");
        lines.Add(DoneLineForCorrelation());

        var correlation = Observe(lines.Where(line => !string.IsNullOrWhiteSpace(line)));
        Assert.False(correlation.IsAbandoned, correlation.AbandonReason);
        Assert.True(correlation.HasUnresolvedWake());
        var description = correlation.DescribeUnresolvedWake();
        Assert.Contains(pending, description, StringComparison.Ordinal);
        Assert.DoesNotContain(consumed, description, StringComparison.Ordinal);
        Assert.Contains(consumed, correlation.ResultConsumedTaskIds);
    }

    [Fact]
    public void StartingOneTaskWakeLeavesTheOtherUnretrievedWake()
    {
        const string started = "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa";
        const string pending = "bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb";
        var lines = Lines(GrokInternalCompletionTests.MeasuredLog()).ToList();
        lines.AddRange(Lines(GrokInternalCompletionTests.TaskWakeLog(started)));
        lines.AddRange(Lines(GrokInternalCompletionTests.TaskWakeLog(pending)));
        lines.Add("""{"ts":"2026-10-19T01:00:00.100Z","src":"shell","pid":56368,"ver":"1.0.62","lvl":"info","sid":"01a15136-771a-7363-924b-9e5bb063b27b","msg":"shell.handle_prompt.start","ctx":{"prompt_id":"task-completed-aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa","block_count":1}}""");
        lines.Add("""{"ts":"2026-10-19T01:00:01.000Z","src":"shell","pid":56368,"ver":"1.0.62","lvl":"info","sid":"01a15136-771a-7363-924b-9e5bb063b27b","msg":"shell.handle_prompt.done","ctx":{"prompt_id":"task-completed-aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa","ok":true}}""");

        var correlation = Observe(lines.Where(line => !string.IsNullOrWhiteSpace(line)));
        Assert.False(correlation.IsAbandoned, correlation.AbandonReason);
        Assert.True(correlation.HasUnresolvedWake());
        var description = correlation.DescribeUnresolvedWake();
        Assert.Contains(pending, description, StringComparison.Ordinal);
        Assert.DoesNotContain(started, description, StringComparison.Ordinal);
        Assert.Null(correlation.TryGetConfirmedCompletion());
    }

    [Fact]
    public void QueuedUserPromptIsConsumedWhenThatPromptStarts()
    {
        var lines = new List<string>
        {
            """{"ts":"2026-10-18T22:51:27.253Z","src":"shell","pid":56368,"ver":"1.0.62","lvl":"info","sid":"01a15136-771a-7363-924b-9e5bb063b27b","msg":"session created","ctx":{"cwd":"D:\\work\\sample"}}""",
            """{"ts":"2026-10-18T22:51:27.300Z","src":"shell","pid":56368,"ver":"1.0.62","lvl":"info","sid":"01a15136-771a-7363-924b-9e5bb063b27b","msg":"shell.prompt.queued","ctx":{"prompt_id":"ca33ed71-5085-487c-98d4-360d23921419","queue_depth":0}}""",
            """{"ts":"2026-10-18T22:51:27.427Z","src":"shell","pid":56368,"ver":"1.0.62","lvl":"info","sid":"01a15136-771a-7363-924b-9e5bb063b27b","msg":"shell.handle_prompt.start","ctx":{"prompt_id":"ca33ed71-5085-487c-98d4-360d23921419","block_count":1}}""",
            """{"ts":"2026-10-19T00:59:04.377Z","src":"shell","pid":56368,"ver":"1.0.62","lvl":"info","sid":"01a15136-771a-7363-924b-9e5bb063b27b","msg":"shell.handle_prompt.done","ctx":{"prompt_id":"ca33ed71-5085-487c-98d4-360d23921419","ok":true}}""",
        };

        var correlation = Observe(lines);
        Assert.False(correlation.IsAbandoned, correlation.AbandonReason);
        Assert.False(correlation.IsWakePending);
        Assert.False(correlation.HasUnresolvedWake());
        Assert.Equal(GrokInternalCompletionTests.PromptId, correlation.Success?.PromptId);
    }

    [Fact]
    public void StartingOneUnscopedPromptLeavesTheOtherQueued()
    {
        var lines = Lines(GrokInternalCompletionTests.MeasuredLog()).ToList();
        lines.Add("""{"ts":"2026-10-19T01:00:00.000Z","src":"shell","pid":56368,"ver":"1.0.62","lvl":"info","sid":"01a15136-771a-7363-924b-9e5bb063b27b","msg":"shell.prompt.queued","ctx":{"prompt_id":"followup-prompt-1"}}""");
        lines.Add("""{"ts":"2026-10-19T01:00:00.010Z","src":"shell","pid":56368,"ver":"1.0.62","lvl":"info","sid":"01a15136-771a-7363-924b-9e5bb063b27b","msg":"shell.prompt.queued","ctx":{"prompt_id":"followup-prompt-2"}}""");
        lines.Add("""{"ts":"2026-10-19T01:00:00.100Z","src":"shell","pid":56368,"ver":"1.0.62","lvl":"info","sid":"01a15136-771a-7363-924b-9e5bb063b27b","msg":"shell.handle_prompt.start","ctx":{"prompt_id":"followup-prompt-1","block_count":1}}""");
        lines.Add("""{"ts":"2026-10-19T01:00:01.000Z","src":"shell","pid":56368,"ver":"1.0.62","lvl":"info","sid":"01a15136-771a-7363-924b-9e5bb063b27b","msg":"shell.handle_prompt.done","ctx":{"prompt_id":"followup-prompt-1","ok":true}}""");

        var correlation = Observe(lines.Where(line => !string.IsNullOrWhiteSpace(line)));
        Assert.False(correlation.IsAbandoned, correlation.AbandonReason);
        Assert.True(correlation.HasUnresolvedWake());
        Assert.Equal("queued or background wake prompt remained pending", correlation.DescribeUnresolvedWake());
        Assert.Null(correlation.Success);
    }

    [Fact]
    public void AnonymousWakeAdmissionSurvivesAnUnrelatedPromptStart()
    {
        var lines = Lines(GrokInternalCompletionTests.MeasuredLog()).ToList();
        lines.Add("""{"ts":"2026-10-19T01:00:00.000Z","src":"shell","pid":56368,"ver":"1.0.62","lvl":"info","sid":"01a15136-771a-7363-924b-9e5bb063b27b","msg":"shell.task_wake.bridge_admission","ctx":{"admitted":true,"enqueued":true,"monitor":false}}""");
        lines.Add("""{"ts":"2026-10-19T01:00:00.100Z","src":"shell","pid":56368,"ver":"1.0.62","lvl":"info","sid":"01a15136-771a-7363-924b-9e5bb063b27b","msg":"shell.handle_prompt.start","ctx":{"prompt_id":"followup-prompt-1","block_count":1}}""");
        lines.Add("""{"ts":"2026-10-19T01:00:01.000Z","src":"shell","pid":56368,"ver":"1.0.62","lvl":"info","sid":"01a15136-771a-7363-924b-9e5bb063b27b","msg":"shell.handle_prompt.done","ctx":{"prompt_id":"followup-prompt-1","ok":true}}""");

        var correlation = Observe(lines.Where(line => !string.IsNullOrWhiteSpace(line)));
        Assert.False(correlation.IsAbandoned, correlation.AbandonReason);
        Assert.True(correlation.HasUnresolvedWake());
        Assert.Null(correlation.Success);
        Assert.Equal("queued or background wake prompt remained pending", correlation.DescribeUnresolvedWake());
    }

    [Fact]
    public void UnscopedQueuedPromptStaysPendingAfterTheTaskWakeIsRetrieved()
    {
        const string taskId = "37943b18-5bf8-4cd0-94d2-87352f0d15cf";
        var lines = new List<string>(Lines(GrokInternalCompletionTests.MeasuredLog(includeDone: false)));
        lines.AddRange(Lines(GrokInternalCompletionTests.TaskWakeLog(taskId)));
        lines.Add(
            """{"ts":"2026-10-18T23:00:00.500Z","src":"shell","pid":56368,"ver":"1.0.62","lvl":"info","sid":"01a15136-771a-7363-924b-9e5bb063b27b","msg":"shell.prompt.queued","ctx":{"prompt_id":"followup-prompt-1"}}""");
        lines.Add(DoneLineForCorrelation());

        var correlation = Observe(lines.Where(line => !string.IsNullOrWhiteSpace(line)));
        var retrieved = new HashSet<string>(StringComparer.Ordinal) { taskId };
        Assert.True(correlation.HasUnresolvedWake(retrieved));
        Assert.DoesNotContain(taskId, correlation.DescribeUnresolvedWake(retrieved), StringComparison.Ordinal);
        Assert.Null(correlation.TryGetConfirmedCompletion(retrievedBackgroundTaskIds: retrieved));
    }

    [Fact]
    public void DuplicateFailedDoneDoesNotFlipConfirmedCompletion()
    {
        var lines = Lines(GrokInternalCompletionTests.MeasuredLog(ok: true)).ToList();
        lines.Add("""{"ts":"2026-10-19T01:00:00.000Z","src":"shell","pid":56368,"ver":"1.0.62","lvl":"info","sid":"01a15136-771a-7363-924b-9e5bb063b27b","msg":"shell.handle_prompt.done","ctx":{"prompt_id":"ca33ed71-5085-487c-98d4-360d23921419","ok":false}}""");
        var correlation = Observe(lines);
        Assert.False(correlation.IsAbandoned, correlation.AbandonReason);
        Assert.Equal(GrokInternalCompletionTests.PromptId, correlation.Success?.PromptId);
    }

    private static string DoneLineForCorrelation()
    {
        return """{"ts":"2026-10-19T00:59:04.377Z","src":"shell","pid":56368,"ver":"1.0.62","lvl":"info","sid":"01a15136-771a-7363-924b-9e5bb063b27b","msg":"shell.handle_prompt.done","ctx":{"prompt_id":"ca33ed71-5085-487c-98d4-360d23921419","ok":true}}""";
    }

    private static GrokCompletionEvidence Accept(IEnumerable<string> lines)
    {
        var correlation = Observe(lines);
        Assert.False(correlation.IsAbandoned, correlation.AbandonReason);
        Assert.NotNull(correlation.Success);
        return correlation.Success!;
    }

    private static GrokPromptCorrelation Observe(IEnumerable<string> lines, string? resume = null)
    {
        var correlation = new GrokPromptCorrelation();
        foreach (var line in lines)
        {
            correlation.Observe(line, GrokInternalCompletionTests.Pid, GrokInternalCompletionTests.Launch, resume);
        }

        return correlation;
    }

    private static IEnumerable<string> Lines(string text)
    {
        return text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    }

    private static IEnumerable<string> Inconsistent(string kind)
    {
        var start = """{"ts":"2026-10-18T22:51:27.427Z","src":"shell","pid":56368,"ver":"1.0.62","lvl":"info","sid":"01a15136-771a-7363-924b-9e5bb063b27b","msg":"shell.handle_prompt.start","ctx":{"prompt_id":"ca33ed71-5085-487c-98d4-360d23921419"}}""";
        var session = """{"ts":"2026-10-18T22:51:27.253Z","src":"shell","pid":56368,"ver":"1.0.62","lvl":"info","sid":"01a15136-771a-7363-924b-9e5bb063b27b","msg":"session created"}""";
        var done = """{"ts":"2026-10-19T00:59:04.377Z","src":"shell","pid":56368,"ver":"1.0.62","lvl":"info","sid":"01a15136-771a-7363-924b-9e5bb063b27b","msg":"shell.handle_prompt.done","ctx":{"prompt_id":"ca33ed71-5085-487c-98d4-360d23921419","ok":true}}""";
        return kind switch
        {
            "start-before-session" => [start, session],
            "done-before-start" => [session, done],
            "second-session" => [session, """{"ts":"2026-10-18T22:51:27.500Z","src":"shell","pid":56368,"ver":"1.0.62","lvl":"info","sid":"aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa","msg":"session created"}"""],
            "missing-envelope" => ["""{"msg":"session created"}"""],
            _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unknown inconsistent fixture."),
        };
    }
}

public class GrokUnifiedLogReaderTests
{
    [Fact]
    public void ReadsOnlyBytesAfterTheCursorAndKeepsAPartialLine()
    {
        var path = TempFile();
        File.WriteAllText(path, "old\n");
        var reader = new FileGrokUnifiedLogReader(path);
        var cursor = reader.CaptureCursor();
        File.AppendAllText(path, "partial");
        var pending = reader.Read(cursor);
        Assert.Empty(pending.Lines);
        File.AppendAllText(path, "-tail\nnext");
        var first = reader.Read(pending.Cursor);
        Assert.Equal(["partial-tail"], first.Lines);
        Assert.False(first.Cursor.Abandoned);
        File.AppendAllText(path, "\n");
        var second = reader.Read(first.Cursor);
        Assert.Equal(["next"], second.Lines);
        Assert.Empty(second.Cursor.Pending);
    }

    [Fact]
    public void BlankLinesAreSkippedAndCrlfIsOneLine()
    {
        var path = TempFile();
        File.WriteAllBytes(path, Encoding.UTF8.GetBytes("\n\r\nhello\r\n"));
        var reader = new FileGrokUnifiedLogReader(path);
        var read = reader.Read(reader.CaptureCursorAtStart());
        Assert.Equal(["hello"], read.Lines);
    }

    [Fact]
    public void MissingReplacedAndUndecodableLogsStopCorrelation()
    {
        var path = TempFile();
        File.WriteAllText(path, "kept\n");
        var reader = new FileGrokUnifiedLogReader(path);
        var cursor = reader.CaptureCursor();
        File.Delete(path);
        var missing = reader.Read(cursor);
        Assert.True(missing.Cursor.Abandoned);
        Assert.Equal("missing", missing.Cursor.Problem);
        Assert.Empty(missing.Lines);

        File.WriteAllText(path, new string('x', 32));
        var replacedCursor = reader.CaptureCursor();
        File.WriteAllText(path, "y");
        var replaced = reader.Read(replacedCursor);
        Assert.Equal("replaced", replaced.Cursor.Problem);

        File.WriteAllText(path, "alpha\n");
        var sameLengthCursor = new FileGrokUnifiedLogReader(path).CaptureCursor();
        Assert.NotNull(sameLengthCursor.Continuity);
        File.WriteAllText(path, "bravo\n");
        var sameLength = new FileGrokUnifiedLogReader(path).Read(sameLengthCursor);
        Assert.Equal("replaced", sameLength.Cursor.Problem);
        Assert.Empty(sameLength.Lines);

        File.WriteAllText(path, "start\n");
        var regrowthCursor = new FileGrokUnifiedLogReader(path).CaptureCursor();
        File.WriteAllText(path, "other-session-start\ndone-for-old-prompt\n");
        var regrown = new FileGrokUnifiedLogReader(path).Read(regrowthCursor);
        Assert.Equal("replaced", regrown.Cursor.Problem);
        Assert.Empty(regrown.Lines);

        File.WriteAllBytes(path, [0xFF, (byte)'\n']);
        var undecodable = new FileGrokUnifiedLogReader(path).Read(GrokLogCursor.At(0));
        Assert.Equal("unreadable", undecodable.Cursor.Problem);
    }

    [Fact]
    public void LockedAndOverlongInputsStopWithoutReturningAPartialLine()
    {
        var path = TempFile();
        using (var locked = new FileStream(path, FileMode.Create, FileAccess.ReadWrite, FileShare.None))
        {
            var cursor = new FileGrokUnifiedLogReader(path).CaptureCursor();
            Assert.True(cursor.Abandoned);
            Assert.Equal("unreadable", cursor.Problem);
        }

        var overlong = new byte[FileGrokUnifiedLogReader.MaxPendingBytes + 1];
        Array.Fill(overlong, (byte)'a');
        File.WriteAllBytes(path, overlong);
        var read = new FileGrokUnifiedLogReader(path).Read(GrokLogCursor.At(0));
        Assert.Equal("line-too-long", read.Cursor.Problem);
        Assert.Empty(read.Lines);
    }

    private static string TempFile()
    {
        var directory = Directory.CreateTempSubdirectory("caf-grok-reader-").FullName;
        return Path.Combine(directory, "unified.jsonl");
    }
}

public class GrokForcedStopTests
{
    [Fact]
    public async Task CompletedExitAndReadsAreExited()
    {
        var outcome = await ForcedProcessStop.ExecuteAsync(
            () => { },
            Task.CompletedTask,
            Task.CompletedTask,
            Task.CompletedTask,
            new FakeTimeProvider(GrokInternalCompletionTests.Launch));
        Assert.Equal(ProcessTerminationStatus.Exited, outcome.Status);
        Assert.True(outcome.ExitObserved);
        Assert.True(outcome.OutputRecoveryCompleted);
    }

    [Fact]
    public async Task KillExceptionKeepsExitObservation()
    {
        var outcome = await ForcedProcessStop.ExecuteAsync(
            () => throw new InvalidOperationException("kill failed"),
            Task.CompletedTask,
            Task.CompletedTask,
            Task.CompletedTask,
            new FakeTimeProvider(GrokInternalCompletionTests.Launch));
        Assert.Equal(ProcessTerminationStatus.Failed, outcome.Status);
        Assert.True(outcome.ExitObserved);
        Assert.True(outcome.OutputRecoveryCompleted);
    }

    [Fact]
    public async Task BudgetLeavesExitAndPipesUnconfirmed()
    {
        var time = new FakeTimeProvider(GrokInternalCompletionTests.Launch);
        var pending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var task = ForcedProcessStop.ExecuteAsync(() => { }, pending.Task, pending.Task, pending.Task, time);
        time.Advance(TimeSpan.FromSeconds(9));
        await Task.Delay(30);
        Assert.False(task.IsCompleted);
        time.Advance(TimeSpan.FromSeconds(1));
        var outcome = await task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(ProcessTerminationStatus.Unconfirmed, outcome.Status);
        Assert.False(outcome.ExitObserved);
        Assert.False(outcome.OutputRecoveryCompleted);
    }

    [Fact]
    public async Task HungPipesAfterExitDoNotExtendTheBudget()
    {
        var time = new FakeTimeProvider(GrokInternalCompletionTests.Launch);
        var hung = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var task = ForcedProcessStop.ExecuteAsync(() => { }, Task.CompletedTask, hung.Task, hung.Task, time);
        time.Advance(ProcessRunner.ForcedTerminationBudget);
        var outcome = await task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(ProcessTerminationStatus.Exited, outcome.Status);
        Assert.True(outcome.ExitObserved);
        Assert.False(outcome.OutputRecoveryCompleted);
    }

    [Fact]
    public void SnapshotDuringAppendDoesNotTearOrThrow()
    {
        var buffer = new ProcessOutputBuffer();
        var errors = 0;
        var writers = Enumerable.Range(0, 8).Select(worker => Task.Run(() =>
        {
            for (var index = 0; index < 200; index++)
            {
                try
                {
                    buffer.Append($"line-{worker}-{index}");
                }
                catch (Exception ex)
                {
                    CliJson.TraceException(ex);
                    Interlocked.Increment(ref errors);
                }
            }
        })).ToArray();
        var reader = Task.Run(() =>
        {
            for (var index = 0; index < 400; index++)
            {
                try
                {
                    foreach (var line in buffer.Snapshot().Split('\n', StringSplitOptions.RemoveEmptyEntries))
                    {
                        if (!line.StartsWith("line-", StringComparison.Ordinal) || line.Split('-').Length != 3)
                        {
                            Interlocked.Increment(ref errors);
                        }
                    }
                }
                catch (Exception ex)
                {
                    CliJson.TraceException(ex);
                    Interlocked.Increment(ref errors);
                }
            }
        });
        Task.WaitAll([.. writers, reader]);
        Assert.Equal(0, errors);
        Assert.Equal(1600, buffer.Snapshot().Split('\n', StringSplitOptions.RemoveEmptyEntries).Length);
    }

    [Fact]
    public async Task FaultedExitWaitIsUnconfirmed()
    {
        var outcome = await ForcedProcessStop.ExecuteAsync(
            () => { },
            Task.FromException(new InvalidOperationException("exit failed")),
            Task.CompletedTask,
            Task.CompletedTask,
            new FakeTimeProvider(GrokInternalCompletionTests.Launch));
        Assert.Equal(ProcessTerminationStatus.Unconfirmed, outcome.Status);
        Assert.False(outcome.ExitObserved);
    }
}

public class GrokProcessStopTests
{
    [Fact]
    public async Task ClosedStreamsStillHonorTheCompletionSignal()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var directory = Directory.CreateTempSubdirectory("caf-grok-closed-").FullName;
        var script = Path.Combine(directory, "close-out.ps1");
        var marker = Path.Combine(directory, "closed.txt");
        await File.WriteAllTextAsync(script, """
            $bytes = [Text.Encoding]::ASCII.GetBytes("tick`n")
            $stdout = [Console]::OpenStandardOutput()
            $stdout.Write($bytes, 0, $bytes.Length)
            $stdout.Flush()
            Add-Type -TypeDefinition @"
            using System;
            using System.Runtime.InteropServices;
            public static class CafPipeClose {
              [DllImport("kernel32.dll")] public static extern IntPtr GetStdHandle(int n);
              [DllImport("kernel32.dll")] public static extern bool CloseHandle(IntPtr h);
            }
            "@
            [void][CafPipeClose]::CloseHandle([CafPipeClose]::GetStdHandle(-11))
            [void][CafPipeClose]::CloseHandle([CafPipeClose]::GetStdHandle(-12))
            Set-Content -LiteralPath $args[0] -Value closed -Encoding ascii
            Start-Sleep -Seconds 120
            """, new UTF8Encoding(false));
        var signal = new ProcessCompletionSignal();
        var pid = 0;
        var runner = new ProcessRunner(NullProcessJobGuard.Instance);
        try
        {
            var run = runner.RunAsync(
                new ProcessRunRequest(
                    script,
                    [marker],
                    directory,
                    OnProcessStarted: process => pid = process.Id,
                    Completion: signal),
                CancellationToken.None);
            var deadline = DateTime.UtcNow.AddSeconds(15);
            while (!File.Exists(marker) && !run.IsCompleted && DateTime.UtcNow < deadline)
            {
                await Task.Delay(20);
            }

            Assert.True(File.Exists(marker));
            // 読取完了が終了待ちへ移るまで待つ。通知が早いと、ストリーム残存の経路しか踏めない。
            await Task.Delay(500);
            Assert.False(run.IsCompleted);
            signal.Notify();
            var result = await run.WaitAsync(TimeSpan.FromSeconds(15));
            Assert.NotNull(result.Termination);
            Assert.Contains("tick", result.StandardOutput, StringComparison.Ordinal);
        }
        finally
        {
            KillPid(pid);
        }
    }

    [Fact]
    public async Task SignalKillsTheRemainingProcessTree()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var directory = Directory.CreateTempSubdirectory("caf-grok-kill-").FullName;
        var script = Path.Combine(directory, "sleep.ps1");
        await File.WriteAllTextAsync(script, """
            Write-Output 'tick'
            Start-Sleep -Seconds 60
            """, new UTF8Encoding(false));
        var signal = new ProcessCompletionSignal();
        var runner = new ProcessRunner(NullProcessJobGuard.Instance);
        var result = await runner.RunAsync(
            new ProcessRunRequest(
                script,
                [],
                directory,
                StdoutLineCallback: line =>
                {
                    if (line.Contains("tick", StringComparison.Ordinal))
                    {
                        signal.Notify();
                    }
                },
                Completion: signal),
            CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(15));
        Assert.Equal(ProcessTerminationStatus.Exited, result.Termination!.Status);
        Assert.NotNull(result.ExitCode);
        Assert.Contains("tick", result.StandardOutput, StringComparison.Ordinal);
        Assert.True(result.Termination.OutputRecoveryCompleted);
    }

    [Fact]
    public async Task KillExceptionReturnsFailedWithoutAnExitCode()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var directory = Directory.CreateTempSubdirectory("caf-grok-kill-fail-").FullName;
        var script = Path.Combine(directory, "sleep.ps1");
        await File.WriteAllTextAsync(script, """
            Write-Output 'tick'
            Start-Sleep -Seconds 120
            """, new UTF8Encoding(false));
        var signal = new ProcessCompletionSignal();
        var time = new FakeTimeProvider(GrokInternalCompletionTests.Launch);
        var pid = 0;
        var runner = new ProcessRunner(
            NullProcessJobGuard.Instance,
            SystemProcessEncodingProvider.Instance,
            time,
            _ => throw new InvalidOperationException("kill failed"));
        try
        {
            var run = runner.RunAsync(
                new ProcessRunRequest(
                    script,
                    [],
                    directory,
                    StdoutLineCallback: line =>
                    {
                        if (line.Contains("tick", StringComparison.Ordinal))
                        {
                            signal.Notify();
                        }
                    },
                    OnProcessStarted: process => pid = process.Id,
                    Completion: signal),
                CancellationToken.None);
            var deadline = DateTime.UtcNow.AddSeconds(8);
            while (!run.IsCompleted && DateTime.UtcNow < deadline)
            {
                time.Advance(ProcessRunner.ForcedTerminationBudget);
                await Task.Delay(20);
            }

            var result = await run.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.Equal(ProcessTerminationStatus.Failed, result.Termination!.Status);
            Assert.Null(result.ExitCode);
            Assert.False(result.Termination.OutputRecoveryCompleted);
        }
        finally
        {
            KillPid(pid);
        }
    }

    [Fact]
    public async Task SignalAfterNaturalExitDoesNotForceStop()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var directory = Directory.CreateTempSubdirectory("caf-grok-natural-").FullName;
        var script = Path.Combine(directory, "exit.ps1");
        await File.WriteAllTextAsync(script, """
            Write-Output 'done'
            exit 0
            """, new UTF8Encoding(false));
        IProcessLifetime? lifetime = null;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var signal = new ProcessCompletionSignal();
        var run = new ProcessRunner(NullProcessJobGuard.Instance).RunAsync(
            new ProcessRunRequest(
                script,
                [],
                directory,
                OnProcessStarted: process =>
                {
                    lifetime = process;
                    started.TrySetResult();
                },
                Completion: signal),
            CancellationToken.None);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (lifetime is not null && !lifetime.HasExited && DateTime.UtcNow < deadline)
        {
            await Task.Delay(20);
        }

        Assert.True(lifetime!.HasExited);
        signal.Notify();
        var result = await run.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Null(result.Termination);
        Assert.Equal(0, result.ExitCode);
    }

    [Fact]
    public async Task RescueBeforeExitStillCapsOpenPipes()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var directory = Directory.CreateTempSubdirectory("caf-grok-rescue-first-").FullName;
        var script = Path.Combine(directory, "hold.ps1");
        await File.WriteAllTextAsync(script, """
            Write-Output 'tick'
            $pwsh = (Get-Process -Id $PID).Path
            Start-Process -FilePath $pwsh -ArgumentList '-NoProfile','-NonInteractive','-Command','Start-Sleep -Seconds 30' -NoNewWindow
            Start-Sleep -Seconds 30
            exit 1
            """, new UTF8Encoding(false));
        var signal = new ProcessCompletionSignal();
        var pid = 0;
        var runner = new ProcessRunner(NullProcessJobGuard.Instance);
        try
        {
            var result = await runner.RunAsync(
                new ProcessRunRequest(
                    script,
                    [],
                    directory,
                    OnProcessStarted: process =>
                    {
                        pid = process.Id;
                        signal.Notify();
                    },
                    Completion: signal),
                CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(15));
            Assert.NotNull(result.Termination);
        }
        finally
        {
            KillPid(pid);
        }
    }

    [Fact]
    public async Task ExitBeforeRescueKeepsTheNaturalNonZeroResult()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var directory = Directory.CreateTempSubdirectory("caf-grok-exit-first-").FullName;
        var script = Path.Combine(directory, "hold.ps1");
        await File.WriteAllTextAsync(script, """
            Write-Output 'tick'
            Start-Sleep -Seconds 1
            $pwsh = (Get-Process -Id $PID).Path
            Start-Process -FilePath $pwsh -ArgumentList '-NoProfile','-NonInteractive','-Command','Start-Sleep -Seconds 4' -NoNewWindow
            exit 1
            """, new UTF8Encoding(false));
        IProcessLifetime? lifetime = null;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var signal = new ProcessCompletionSignal();
        var pid = 0;
        var runner = new ProcessRunner(NullProcessJobGuard.Instance);
        try
        {
            var run = runner.RunAsync(
                new ProcessRunRequest(
                    script,
                    [],
                    directory,
                    OnProcessStarted: process =>
                    {
                        lifetime = process;
                        pid = process.Id;
                        started.TrySetResult();
                    },
                    Completion: signal),
                CancellationToken.None);
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var deadline = DateTime.UtcNow.AddSeconds(8);
            while (lifetime is not null && !lifetime.HasExited && DateTime.UtcNow < deadline)
            {
                await Task.Delay(20);
            }

            Assert.True(lifetime!.HasExited);
            // ExitTime の分解能より後に通知し、終了が先だったことを残す。
            await Task.Delay(TimeSpan.FromSeconds(2));
            signal.Notify();
            var result = await run.WaitAsync(TimeSpan.FromSeconds(15));
            Assert.Null(result.Termination);
            Assert.Equal(1, result.ExitCode);
        }
        finally
        {
            KillPid(pid);
        }
    }

    private static void KillPid(int pid)
    {
        if (pid <= 0)
        {
            return;
        }

        try
        {
            using var process = Process.GetProcessById(pid);
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                process.WaitForExit(5000);
            }
        }
        catch (ArgumentException)
        {
        }
        catch (Exception ex)
        {
            CliJson.TraceException(ex);
        }
    }
}

internal sealed class GrokRescueHarness : IDisposable
{
    private readonly string _ownedRoot;

    public GrokRescueHarness(string? existingLogPath = null, IGrokBuildSettingsSource? settings = null)
    {
        if (existingLogPath is null)
        {
            _ownedRoot = Directory.CreateTempSubdirectory("caf-grok-rescue-").FullName;
            LogPath = Path.Combine(_ownedRoot, "unified.jsonl");
            File.WriteAllText(LogPath, string.Empty);
        }
        else
        {
            LogPath = existingLogPath;
            _ownedRoot = string.Empty;
        }

        Root = string.IsNullOrEmpty(_ownedRoot) ? Path.GetDirectoryName(LogPath)! : _ownedRoot;
        Time = new FakeTimeProvider(GrokInternalCompletionTests.Launch);
        Runner = new RecordingProcessRunner
        {
            HoldForCompletion = true,
            CompletionResult = new ProcessRunResult(
                null,
                string.Empty,
                string.Empty,
                new ProcessTerminationInfo(ProcessTerminationStatus.Unconfirmed, false)),
        };
        Runner.ProcessLifetime.Id = GrokInternalCompletionTests.Pid;
        Runner.StartedAtClock = () => Time.GetUtcNow();
        Log = new CountingGrokLogReader(LogPath);
        Driver = new GrokBuildDriver(
            Runner,
            Time,
            Log,
            allocateSessionId: static () => GrokInternalCompletionTests.SessionId,
            settings: settings);
    }

    public string Root { get; }

    public string LogPath { get; }

    public FakeTimeProvider Time { get; }

    public RecordingProcessRunner Runner { get; }

    public CountingGrokLogReader Log { get; }

    public GrokBuildDriver Driver { get; }

    public AgentFacade CreateFacade()
    {
        return new AgentFacade(
            TestCopilot.CreateDriver(Runner),
            Driver,
            new CursorCliDriver(Runner),
            new CodexCliDriver(Runner),
            TestRunLogs.CreateFactory(Time));
    }

    public Task<AgentRunResult> Start(AgentRunRequest request, CancellationToken cancellationToken = default)
    {
        return Driver.RunAsync(request, TestRunLogs.CreateLog(Time), null, cancellationToken);
    }

    public Task<AgentRunResult> StartObserved(AgentRunRequest request, IAgentRunObserver observer)
    {
        return Driver.RunAsync(request, TestRunLogs.CreateLog(Time), null, CancellationToken.None, observer);
    }

    public async Task StartedAsync()
    {
        await Runner.StartedTask.WaitAsync(TimeSpan.FromSeconds(5));
    }

    public void EmitReport()
    {
        Runner.EmitStdout("""{"type":"text","data":"re"}""");
        Runner.EmitStdout("""{"type":"text","data":"port"}""");
    }

    public void Append(string text)
    {
        File.AppendAllText(LogPath, text);
    }

    public async Task<AgentRunResult> RescueAsync(AgentRunRequest request, string log)
    {
        var run = Start(request);
        await StartedAsync();
        EmitReport();
        Append(log);
        Time.Advance(GrokBuildDriver.IdleBeforeLogCheck);
        var finished = await Task.WhenAny(run, Task.Delay(TimeSpan.FromSeconds(2)));
        if (finished != run)
        {
            Time.Advance(GrokBuildDriver.LogRecheckInterval);
        }

        return await AwaitRunAsync(run);
    }

    public async Task AdvanceUntilReadAsync(Task run, int minimumReads)
    {
        var deadline = DateTime.UtcNow.AddSeconds(3);
        while (Log.Reads < minimumReads && !run.IsCompleted && DateTime.UtcNow < deadline)
        {
            Time.Advance(GrokBuildDriver.IdleBeforeLogCheck);
            await Task.Delay(20);
        }

        if (Log.Reads < minimumReads)
        {
            throw new TimeoutException("The completion watch did not read the internal log. reads=" + Log.Reads);
        }
    }

    public async Task<AgentRunResult> AwaitRunAsync(Task<AgentRunResult> run)
    {
        try
        {
            return await run.WaitAsync(TimeSpan.FromSeconds(5));
        }
        catch (TimeoutException ex)
        {
            throw new TimeoutException("Grok run did not finish. reads=" + Log.Reads, ex);
        }
    }

    public void Dispose()
    {
        if (string.IsNullOrEmpty(_ownedRoot))
        {
            return;
        }

        try
        {
            Directory.Delete(_ownedRoot, recursive: true);
        }
        catch (Exception ex)
        {
            CliJson.TraceException(ex);
        }
    }
}

internal sealed class RecordingRunObserver : IAgentRunObserver
{
    private readonly object _gate = new();
    private readonly List<AgentJobAttention?> _changes = new();

    public Func<bool, string?>? Source { get; private set; }

    public IReadOnlyList<AgentJobAttention?> Changes
    {
        get
        {
            lock (_gate)
            {
                return _changes.ToArray();
            }
        }
    }

    public void AttachObservedOutputSource(Func<bool, string?> readText)
    {
        Source = readText;
    }

    public void OnAttentionChanged(AgentJobAttention? attention)
    {
        lock (_gate)
        {
            _changes.Add(attention);
        }
    }
}

internal sealed class StubGrokBuildSettingsSource : IGrokBuildSettingsSource
{
    private readonly Func<GrokBuildSettings> _load;

    public StubGrokBuildSettingsSource(Func<GrokBuildSettings> load)
    {
        _load = load;
    }

    public GrokBuildSettings Load()
    {
        return _load();
    }
}

internal sealed class CountingGrokLogReader : IGrokUnifiedLogReader
{
    private readonly FileGrokUnifiedLogReader _inner;
    private int _reads;

    public CountingGrokLogReader(string path)
    {
        _inner = new FileGrokUnifiedLogReader(path);
    }

    public int Reads => Volatile.Read(ref _reads);

    public GrokLogCursor CaptureCursor()
    {
        return _inner.CaptureCursor();
    }

    public GrokLogRead Read(GrokLogCursor cursor)
    {
        var read = _inner.Read(cursor);
        Interlocked.Increment(ref _reads);
        return read;
    }
}

internal sealed class ThrowingGrokLogReader : IGrokUnifiedLogReader
{
    private int _reads;

    public int Reads => Volatile.Read(ref _reads);

    public GrokLogCursor CaptureCursor()
    {
        return GrokLogCursor.At(0);
    }

    public GrokLogRead Read(GrokLogCursor cursor)
    {
        Interlocked.Increment(ref _reads);
        throw new IOException("simulated unreadable Grok log");
    }
}

internal static class GrokLogCursorStart
{
    public static GrokLogCursor CaptureCursorAtStart(this FileGrokUnifiedLogReader reader)
    {
        _ = reader;
        return GrokLogCursor.At(0);
    }
}
