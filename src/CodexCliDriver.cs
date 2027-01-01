using System.Text;
using System.Text.Json;

/// <summary>
/// Codex CLI の non-interactive exec 経路へ変換する Driver。
/// </summary>
public sealed class CodexCliDriver
{
    private readonly IProcessRunner _processRunner;

    public CodexCliDriver(IProcessRunner processRunner)
    {
        ArgumentNullException.ThrowIfNull(processRunner);
        _processRunner = processRunner;
    }

    public async Task<AgentRunResult> RunAsync(
        AgentRunRequest request,
        IAgentRunLog runLog,
        Action<string>? onStdoutLine,
        CancellationToken cancellationToken)
    {
        var arguments = BuildArguments(request);
        if (!string.IsNullOrWhiteSpace(request.SessionId))
        {
            runLog.BindSession(request.SessionId, SessionBinding.Resume);
        }

        runLog.WriteStarted(new AgentRunStartedInfo(
            Agent: AgentFacade.CodexAgent,
            WorkingDirectory: request.WorkingDirectory,
            SessionId: request.SessionId,
            AutoApprove: request.AutoApprove,
            Skills: request.Skills,
            Prompt: request.Prompt,
            FileName: "codex",
            Arguments: arguments,
            Model: request.Model,
            ReasoningEffort: request.ReasoningEffort,
            Fast: request.Fast));

        var accumulator = new CodexJsonlAccumulator(runLog, request.Fast == true);
        ProcessRunResult processResult;
        try
        {
            processResult = await _processRunner.RunAsync(
                new ProcessRunRequest(
                    FileName: "codex",
                    Arguments: arguments,
                    WorkingDirectory: request.WorkingDirectory,
                    StandardInputText: request.Prompt,
                    StdoutLineCallback: line =>
                    {
                        accumulator.OnStdoutLine(line);
                        onStdoutLine?.Invoke(line);
                    },
                    StderrLineCallback: line => runLog.WriteProcessLine("stderr", line),
                    OnProcessStarted: runLog.AttachProcess,
                    OnLaunchResolved: runLog.WriteLaunch),
                cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (ProcessStartException ex)
        {
            CliJson.TraceException(ex);
            CliJson.MarkFailure(ex, "process_start_failed", workState: AgentWorkState.NotStarted);
            throw;
        }
        catch (Exception ex)
        {
            CliJson.TraceException(ex);
            CliJson.MarkFailureIfMissing(ex, "internal_error");
            throw;
        }

        if (processResult.ExitCode != 0)
        {
            var failureKind = accumulator.IsUsageLimit(processResult.StandardError)
                ? AgentFailureKind.UsageLimit
                : "non_zero_exit";
            var workState = accumulator.ResolveWorkState();
            var terminalDetail = accumulator.TerminalFailure is null
                ? string.Empty
                : $" reason: {accumulator.TerminalFailure}";
            var failure = new InvalidOperationException(
                SecretRedactor.RedactText($"Codex CLI exited with code {processResult.ExitCode}.{terminalDetail} stdout: {processResult.StandardOutput} stderr: {processResult.StandardError}"));
            CliJson.MarkFailure(
                failure,
                failureKind,
                $"Codex CLI exited with code {processResult.ExitCode}.{terminalDetail} stderr: {processResult.StandardError}",
                processResult.ExitCode,
                workState);
            CliJson.TraceException(failure);
            throw failure;
        }

        ParsedCliOutput parsed;
        try
        {
            parsed = accumulator.Complete();
        }
        catch (Exception ex)
        {
            CliJson.TraceException(ex);
            CliJson.MarkFailureIfMissing(
                ex,
                accumulator.FailureKind ?? "output_parse_failed",
                ex.Message,
                workState: accumulator.FailureWorkState);
            throw;
        }

        var sessionId = SessionBinding.Resolve(runLog, parsed.SessionId);
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            var missing = new InvalidOperationException("Codex CLI did not report a session id.");
            CliJson.MarkFailure(missing, "output_parse_failed");
            CliJson.TraceException(missing);
            throw missing;
        }

        if (!string.IsNullOrWhiteSpace(request.SessionId)
            && !string.Equals(request.SessionId, sessionId, StringComparison.Ordinal))
        {
            var failure = new InvalidOperationException("Codex CLI resumed with a different session id than requested.");
            CliJson.MarkFailure(failure, "session_mismatch");
            CliJson.TraceException(failure);
            throw failure;
        }

        return new AgentRunResult(
            Agent: AgentFacade.CodexAgent,
            SessionId: sessionId,
            ExitCode: processResult.ExitCode,
            OutputText: parsed.OutputText,
            OutputKind: parsed.OutputKind,
            RawOutput: processResult.StandardOutput,
            RunId: runLog.RunId,
            EventsLogPath: runLog.EventsPath,
            TextLogPath: runLog.TextLogPath);
    }

    internal static List<string> BuildArguments(AgentRunRequest request)
    {
        var arguments = new List<string> { "exec" };
        if (!string.IsNullOrWhiteSpace(request.SessionId))
        {
            arguments.Add("resume");
        }

        arguments.Add("--json");
        arguments.Add("--skip-git-repo-check");
        arguments.Add("-c");
        arguments.Add("approval_policy=\"never\"");
        arguments.Add("-c");
        arguments.Add("sandbox_mode=\"" + (request.AutoApprove ? "workspace-write" : "read-only") + "\"");
        if (request.Model is not null && !string.IsNullOrWhiteSpace(request.Model))
        {
            arguments.Add("--model");
            arguments.Add(request.Model);
        }

        if (request.ReasoningEffort is not null)
        {
            arguments.Add("-c");
            arguments.Add("model_reasoning_effort=\"" + request.ReasoningEffort + "\"");
        }

        if (request.Fast is not null)
        {
            arguments.Add("-c");
            arguments.Add("service_tier=\"" + (request.Fast.Value ? "priority" : "default") + "\"");
        }

        if (!string.IsNullOrWhiteSpace(request.SessionId))
        {
            arguments.Add(request.SessionId);
        }

        arguments.Add("-");
        return arguments;
    }
}

internal sealed class CodexJsonlAccumulator
{
    private static readonly HashSet<string> UsageLimitCodes = new(StringComparer.OrdinalIgnoreCase)
    {
        "usage_limit_exceeded",
        "usageLimitExceeded",
        "usage_limit_reached",
        "usageLimitReached",
        "organization_usage_limit_exceeded",
        "workspace_owner_usage_limit_reached",
        "workspace_member_usage_limit_reached",
        "workspace_owner_credits_depleted",
        "workspace_member_credits_depleted",
        "api_key_spend_limit_exceeded",
        "project_spend_limit_exceeded",
        "organization_spend_limit_exceeded",
        "gateway_spend_limit_exceeded",
        "spend_limit_reached",
        "insufficient_quota",
        "quota_exceeded",
        "budget_limited",
        "session_budget_exceeded",
    };

    private static readonly string[] UsageLimitPhrases =
    [
        "hit your usage limit",
        "usage limit reached",
        "usage_limit_exceeded",
        "usage_limit_reached",
        "included usage is exhausted",
        "credits depleted",
        "insufficient_quota",
        "spend limit reached",
        "spend_limit_reached",
        "organization_usage_limit_exceeded",
    ];

    private static readonly HashSet<string> WorkItemTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "command_execution",
        "file_change",
        "mcp_tool_call",
        "tool_call",
        "function_call_output",
        "web_search",
        "collab_tool_call",
        "sub_agent_activity",
        "hook_prompt",
        "agent_message",
        "todo_list",
    };

    private readonly IAgentRunLog _runLog;
    private readonly List<string> _assistantMessages = [];
    private readonly List<string> _terminalErrorCodes = [];
    private readonly List<string> _terminalErrorMessages = [];
    private readonly bool _fastRequested;
    private string? _sessionId;
    private bool _sawTurnCompleted;
    private bool _sawJsonError;
    private bool _sawStructuredRejection;
    private bool _sawWorkActivity;
    private string? _terminalFailure;
    private string? _unsupportedPriorityWarning;
    public string? FailureKind { get; private set; }
    public string? FailureWorkState { get; private set; }
    public string? TerminalFailure => _terminalFailure;
    private Exception? _lastJsonError;

    public CodexJsonlAccumulator(IAgentRunLog runLog, bool fastRequested)
    {
        _runLog = runLog;
        _fastRequested = fastRequested;
    }

    public void OnStdoutLine(string line)
    {
        if (string.IsNullOrWhiteSpace(line))
        {
            return;
        }

        JsonElement root;
        try
        {
            root = JsonSerializer.Deserialize<JsonElement>(line);
        }
        catch (JsonException ex)
        {
            CliJson.TraceException(ex);
            _lastJsonError = ex;
            _sawJsonError = true;
            _runLog.WriteProcessLine("stdout", line);
            return;
        }

        if (root.ValueKind != JsonValueKind.Object)
        {
            _sawJsonError = true;
            _runLog.WriteProcessLine("stdout", line);
            _terminalFailure = "Codex CLI output contained a non-object JSON event.";
            return;
        }

        var type = GetString(root, "type") ?? "unknown";
        NoteSession(GetString(root, "thread_id") ?? GetString(root, "threadId"));
        if (string.Equals(type, "item.started", StringComparison.OrdinalIgnoreCase)
            || string.Equals(type, "item.updated", StringComparison.OrdinalIgnoreCase)
            || string.Equals(type, "item.completed", StringComparison.OrdinalIgnoreCase))
        {
            var item = GetProperty(root, "item");
            if (item is { ValueKind: JsonValueKind.Object })
            {
                var itemType = GetString(item.Value, "type");
                if (itemType is not null && WorkItemTypes.Contains(itemType))
                {
                    _sawWorkActivity = true;
                }

                if (string.Equals(type, "item.completed", StringComparison.OrdinalIgnoreCase))
                {
                    if (string.Equals(itemType, "agent_message", StringComparison.OrdinalIgnoreCase))
                    {
                        var text = ReadMessageText(item.Value);
                        if (!string.IsNullOrEmpty(text))
                        {
                            _assistantMessages.Add(text);
                        }
                    }
                    else if (_fastRequested
                        && string.Equals(itemType, "error", StringComparison.OrdinalIgnoreCase)
                        && IsUnsupportedPriorityWarning(GetString(item.Value, "message")))
                    {
                        _unsupportedPriorityWarning = GetString(item.Value, "message");
                    }
                }
            }
        }
        else if (string.Equals(type, "turn.completed", StringComparison.OrdinalIgnoreCase))
        {
            _sawTurnCompleted = true;
        }
        else if (string.Equals(type, "turn.failed", StringComparison.OrdinalIgnoreCase)
            || string.Equals(type, "error", StringComparison.OrdinalIgnoreCase))
        {
            _sawStructuredRejection = true;
            RecordTerminalError(root, type);
        }

        _runLog.WriteAgentEvent(type, root, string.Equals(type, "item.completed", StringComparison.OrdinalIgnoreCase)
            ? _assistantMessages.LastOrDefault()
            : null);
    }

    public bool IsUsageLimit(string? stderr = null)
    {
        foreach (var code in _terminalErrorCodes)
        {
            if (UsageLimitCodes.Contains(code))
            {
                return true;
            }
        }

        foreach (var message in _terminalErrorMessages)
        {
            if (ContainsUsageLimitPhrase(message))
            {
                return true;
            }
        }

        return ContainsUsageLimitPhrase(stderr);
    }

    /// <summary>
    /// 構造化イベント上で拒否と作業ゼロの両方が確認できた場合のみ未着手とする。
    /// stdout 空で stderr にのみエラーがあるケースや JSON 破損時は不明（null）を返す。
    /// </summary>
    public string? ResolveWorkState()
    {
        if (_sawWorkActivity)
        {
            return AgentWorkState.Started;
        }

        if (!_sawJsonError && _sawStructuredRejection)
        {
            return AgentWorkState.NotStarted;
        }

        return null;
    }

    public ParsedCliOutput Complete()
    {
        if (_lastJsonError is not null)
        {
            throw new InvalidOperationException("Codex CLI output contained invalid JSONL.", _lastJsonError);
        }

        if (_terminalFailure is not null)
        {
            FailureKind = IsUsageLimit() ? AgentFailureKind.UsageLimit : "output_parse_failed";
            FailureWorkState = ResolveWorkState();
            throw new InvalidOperationException("Codex CLI reported a failed turn: " + _terminalFailure);
        }

        if (_unsupportedPriorityWarning is not null)
        {
            FailureKind = "option_not_applied";
            throw new InvalidOperationException(
                "Codex CLI did not apply the requested Fast setting: " + _unsupportedPriorityWarning);
        }

        if (!_sawTurnCompleted)
        {
            throw new InvalidOperationException("Codex CLI did not report a completed turn.");
        }

        // 空のエコーはここで失敗させない。継続時は driver が bind 済み ID を結果にする。
        return new ParsedCliOutput(_sessionId ?? string.Empty, string.Join("\n", _assistantMessages));
    }

    private void RecordTerminalError(JsonElement root, string type)
    {
        var error = GetProperty(root, "error");
        AddIfText(_terminalErrorCodes, GetString(root, "codex_error_info"));
        AddIfText(_terminalErrorCodes, GetString(root, "code"));
        if (error is { ValueKind: JsonValueKind.Object })
        {
            AddIfText(_terminalErrorCodes, GetString(error.Value, "codex_error_info"));
            AddIfText(_terminalErrorCodes, GetString(error.Value, "code"));
            var nestedMessage = GetString(error.Value, "message");
            AddIfText(_terminalErrorMessages, nestedMessage);
            _terminalFailure = nestedMessage ?? GetString(root, "message") ?? GetString(error.Value, "codex_error_info") ?? type;
        }
        else
        {
            var topMessage = GetString(root, "message") ?? GetString(root, "error");
            AddIfText(_terminalErrorMessages, topMessage);
            _terminalFailure = topMessage ?? GetString(root, "codex_error_info") ?? type;
        }

        AddIfText(_terminalErrorMessages, GetString(root, "message"));
    }

    private static void AddIfText(List<string> target, string? value)
    {
        if (!string.IsNullOrWhiteSpace(value))
        {
            target.Add(value);
        }
    }

    private static bool ContainsUsageLimitPhrase(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        foreach (var phrase in UsageLimitPhrases)
        {
            if (text.Contains(phrase, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private void NoteSession(string? sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            return;
        }

        _runLog.BindSession(sessionId, SessionBinding.EarlyStream);
        _sessionId = sessionId;
    }

    private static bool IsUnsupportedPriorityWarning(string? message)
    {
        return message is not null
            && message.StartsWith(
                "Configured service tier `priority` is not advertised as supported for model `",
                StringComparison.Ordinal)
            && message.EndsWith("` and will be omitted from requests.", StringComparison.Ordinal);
    }

    private static string? ReadMessageText(JsonElement item)
    {
        var direct = GetString(item, "text");
        if (direct is not null)
        {
            return direct;
        }

        var content = GetProperty(item, "content");
        if (content is not { ValueKind: JsonValueKind.Array })
        {
            return null;
        }

        var builder = new StringBuilder();
        foreach (var part in content.Value.EnumerateArray())
        {
            if (string.Equals(GetString(part, "type"), "output_text", StringComparison.OrdinalIgnoreCase)
                || string.Equals(GetString(part, "type"), "text", StringComparison.OrdinalIgnoreCase))
            {
                builder.Append(GetString(part, "text"));
            }
        }

        return builder.Length == 0 ? null : builder.ToString();
    }

    private static JsonElement? GetProperty(JsonElement element, string name)
    {
        return element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value)
            ? value
            : null;
    }

    private static string? GetString(JsonElement element, string name)
    {
        return GetProperty(element, name) is { ValueKind: JsonValueKind.String } value
            ? value.GetString()
            : null;
    }
}
