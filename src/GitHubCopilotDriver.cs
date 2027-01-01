using System.Text;
using System.Text.Json;

/// <summary>
/// config.json の githubCopilot 節。実行ファイルは絶対パスだけを受け付ける。
/// </summary>
public sealed record GitHubCopilotSettings(string Executable);

public interface IGitHubCopilotSettingsSource
{
    /// <summary>
    /// 設定を読む。未設定、相対パス、実行ファイル不在、読取失敗は例外にする。
    /// </summary>
    GitHubCopilotSettings Load();
}

/// <summary>
/// ユーザー領域の config.json から githubCopilot.executable を起動ごとに読む。
/// PATH 探索へは戻さない。
/// </summary>
public sealed class FileGitHubCopilotSettingsSource : IGitHubCopilotSettingsSource
{
    private readonly string _path;

    public FileGitHubCopilotSettingsSource(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        _path = path;
    }

    public GitHubCopilotSettings Load()
    {
        string text;
        try
        {
            using var stream = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var reader = new StreamReader(stream);
            text = reader.ReadToEnd();
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            throw new InvalidDataException($"Facade config was not found. path={_path}", ex);
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(text);
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException($"Facade config is not valid JSON. path={_path}", ex);
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                throw new InvalidDataException($"Facade config root must be an object. path={_path}");
            }

            if (!root.TryGetProperty("githubCopilot", out var section))
            {
                throw new InvalidDataException($"githubCopilot is required. path={_path}");
            }

            if (section.ValueKind != JsonValueKind.Object)
            {
                throw new InvalidDataException($"githubCopilot must be an object. path={_path}");
            }

            if (!section.TryGetProperty("executable", out var executableElement))
            {
                throw new InvalidDataException($"githubCopilot.executable is required. path={_path}");
            }

            if (executableElement.ValueKind != JsonValueKind.String)
            {
                throw new InvalidDataException($"githubCopilot.executable must be a string. path={_path}");
            }

            var executable = executableElement.GetString();
            return new GitHubCopilotSettings(RequireExecutable(executable, _path));
        }
    }

    internal static string RequireExecutable(string? executable, string? configPath)
    {
        if (string.IsNullOrWhiteSpace(executable) || !Path.IsPathFullyQualified(executable))
        {
            throw new InvalidDataException(
                "githubCopilot.executable must be a fully qualified path."
                + (configPath is null ? string.Empty : $" path={configPath}"));
        }

        if (!File.Exists(executable))
        {
            throw new InvalidDataException(
                $"githubCopilot.executable was not found. executable={executable}"
                + (configPath is null ? string.Empty : $" path={configPath}"));
        }

        return executable;
    }
}

/// <summary>
/// GitHub Copilot CLI の non-interactive 経路へ変換する Driver。
/// </summary>
public sealed class GitHubCopilotDriver
{
    internal static readonly string[] SupportedReasoningEfforts = ["none", "minimal", "low", "medium", "high", "xhigh", "max"];
    private readonly IProcessRunner _processRunner;
    private readonly IGitHubCopilotSettingsSource _settings;
    private readonly Func<string> _allocateSessionId;

    public GitHubCopilotDriver(IProcessRunner processRunner, Func<string>? allocateSessionId = null)
        : this(processRunner, new FileGitHubCopilotSettingsSource(FacadeUserConfig.GetDefaultPath()), allocateSessionId)
    {
    }

    /// <summary>
    /// 設定ソース付きの Driver を作る。公開コンストラクタの第2引数は session 割当のままにし、
    /// null リテラルが設定ソースと曖昧にならないようにする。
    /// </summary>
    public static GitHubCopilotDriver Create(
        IProcessRunner processRunner,
        IGitHubCopilotSettingsSource settings,
        Func<string>? allocateSessionId = null)
    {
        return new GitHubCopilotDriver(processRunner, settings, allocateSessionId);
    }

    private GitHubCopilotDriver(
        IProcessRunner processRunner,
        IGitHubCopilotSettingsSource settings,
        Func<string>? allocateSessionId = null)
    {
        ArgumentNullException.ThrowIfNull(processRunner);
        ArgumentNullException.ThrowIfNull(settings);
        _processRunner = processRunner;
        _settings = settings;
        _allocateSessionId = allocateSessionId ?? (() => Guid.NewGuid().ToString("D"));
    }

    public async Task<AgentRunResult> RunAsync(
        AgentRunRequest request,
        IAgentRunLog runLog,
        Action<string>? onStdoutLine,
        CancellationToken cancellationToken)
    {
        var executable = LoadExecutable();
        var resume = !string.IsNullOrWhiteSpace(request.SessionId);
        var sessionId = resume ? request.SessionId! : AllocateSessionId();
        var arguments = BuildArguments(request, resume ? null : sessionId);
        runLog.BindSession(sessionId, resume ? SessionBinding.Resume : SessionBinding.Preallocated);
        var prompt = ApplyCopilotSkills(request.Prompt, request.Skills);
        runLog.WriteStarted(new AgentRunStartedInfo(
            Agent: AgentFacade.GitHubCopilotAgent,
            WorkingDirectory: request.WorkingDirectory,
            SessionId: request.SessionId,
            AutoApprove: request.AutoApprove,
            Skills: request.Skills,
            Prompt: prompt,
            FileName: executable,
            Arguments: arguments,
            Model: request.Model,
            ReasoningEffort: request.ReasoningEffort,
            Fast: request.Fast));

        var accumulator = new GitHubCopilotStreamAccumulator(runLog);
        ProcessRunResult processResult;
        try
        {
            processResult = await _processRunner.RunAsync(
                new ProcessRunRequest(
                    FileName: executable,
                    Arguments: arguments,
                    WorkingDirectory: request.WorkingDirectory,
                    StandardInputText: prompt,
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
            var errorDetail = accumulator.PrimaryErrorMessage is null
                ? string.Empty
                : $" reason: {accumulator.PrimaryErrorMessage}";
            var message = SecretRedactor.RedactText(
                $"GitHub Copilot CLI exited with code {processResult.ExitCode}.{errorDetail} stdout: {processResult.StandardOutput} stderr: {processResult.StandardError}");
            var failure = new InvalidOperationException(message);
            CliJson.MarkFailure(
                failure,
                failureKind,
                $"GitHub Copilot CLI exited with code {processResult.ExitCode}.{errorDetail} stderr: {processResult.StandardError}",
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
                workState: accumulator.FailureWorkState);
            throw;
        }
        return new AgentRunResult(
            Agent: AgentFacade.GitHubCopilotAgent,
            SessionId: SessionBinding.Resolve(runLog, parsed.SessionId),
            ExitCode: processResult.ExitCode,
            OutputText: parsed.OutputText,
            OutputKind: parsed.OutputKind,
            RawOutput: processResult.StandardOutput,
            RunId: runLog.RunId,
            EventsLogPath: runLog.EventsPath,
            TextLogPath: runLog.TextLogPath);
    }

    internal static List<string> BuildArguments(AgentRunRequest request, string? allocatedSessionId = null)
    {
        var arguments = new List<string>
        {
            "--output-format",
            "json",
        };

        if (request.AutoApprove)
        {
            arguments.Add("--allow-all");
        }

        AppendModelArgument(arguments, request.Model);
        if (request.ReasoningEffort is not null)
        {
            arguments.Add("--reasoning-effort");
            arguments.Add(request.ReasoningEffort);
        }

        if (!string.IsNullOrWhiteSpace(request.SessionId))
        {
            arguments.Add("--resume");
            arguments.Add(request.SessionId);
        }
        else if (!string.IsNullOrWhiteSpace(allocatedSessionId))
        {
            // v1.0.51 以降の新規 session 指定。--resume とは同時に渡さない。
            arguments.Add("--session-id");
            arguments.Add(allocatedSessionId);
        }

        return arguments;
    }

    private string LoadExecutable()
    {
        try
        {
            return FileGitHubCopilotSettingsSource.RequireExecutable(_settings.Load().Executable, configPath: null);
        }
        catch (Exception ex)
        {
            var failure = new InvalidOperationException("Failed to load GitHub Copilot settings from the facade config.", ex);
            CliJson.MarkFailure(
                failure,
                "config_invalid",
                "Facade config for github-copilot is invalid: " + ex.Message,
                workState: AgentWorkState.NotStarted);
            CliJson.TraceException(failure);
            throw failure;
        }
    }

    private string AllocateSessionId()
    {
        string sessionId;
        try
        {
            sessionId = _allocateSessionId();
        }
        catch (Exception ex)
        {
            CliJson.TraceException(ex);
            throw;
        }

        if (string.IsNullOrWhiteSpace(sessionId))
        {
            var failure = new InvalidOperationException("Allocated GitHub Copilot session id was empty.");
            CliJson.TraceException(failure);
            throw failure;
        }

        return sessionId;
    }

    private static void AppendModelArgument(List<string> arguments, string? model)
    {
        if (string.IsNullOrWhiteSpace(model))
        {
            return;
        }

        arguments.Add("--model");
        arguments.Add(model);
    }

    /// <summary>
    /// Copilot CLI は先頭行の `/name` を CLI slash command として解釈する。
    /// 公式の skill 指定は prompt 本文中の "Use the /name skill." 形式。
    /// </summary>
    internal static string ApplyCopilotSkills(string prompt, IReadOnlyList<string>? skills)
    {
        if (skills is null || skills.Count == 0)
        {
            return prompt;
        }

        var builder = new StringBuilder();
        foreach (var skill in skills)
        {
            builder.Append("Use the ");
            builder.Append(ToSlashName(skill));
            builder.Append(" skill.");
            builder.Append('\n');
        }

        builder.Append(prompt);
        return builder.ToString();
    }

    internal static string ToSlashName(string skill)
    {
        var name = skill.Trim();
        if (name.StartsWith('$') || name.StartsWith('/'))
        {
            name = name[1..].Trim();
        }

        if (string.IsNullOrWhiteSpace(name))
        {
            throw new ArgumentException("Skill name is empty.");
        }

        return "/" + name;
    }
}
/// <summary>
/// Copilot JSONL を 1 パスで蓄積する。Grok の wire schema には合わせない。
/// </summary>
internal sealed class GitHubCopilotStreamAccumulator
{
    private static readonly HashSet<string> UsageLimitCodes = new(StringComparer.OrdinalIgnoreCase)
    {
        "quota_exceeded",
        "usage_limit_exceeded",
        "insufficient_quota",
        "premium_requests_exceeded",
        "budget_exceeded",
        "billing_limit_exceeded",
        "spend_limit_exceeded",
    };

    private static readonly string[] UsageLimitPhrases =
    [
        "quota exceeded",
        "exceeded your quota",
        "exceeded your copilot",
        "exceeded your premium request",
        "premium request limit",
        "premium requests allowance",
        "out of premium requests",
        "hit your usage limit",
        "usage limit reached",
        "usage limit exceeded",
        "allowance exceeded",
        "insufficient_quota",
        "billing limit",
        "spend limit",
    ];

    private static readonly string[] PaymentRequiredLimitKeywords =
    [
        "quota",
        "limit",
        "allowance",
        "credit",
        "billing",
    ];

    private readonly IAgentRunLog _runLog;
    private readonly List<string> _texts = [];
    private readonly List<string> _completedTurns = [];
    private readonly List<string> _currentTurn = [];
    private readonly List<string> _errorCodes = [];
    private readonly List<string> _errorMessages = [];
    private readonly List<int> _errorStatusCodes = [];
    private string? _sessionId;
    private int _jsonLineCount;
    private bool _sawNonWhitespace;
    private bool _sawJsonError;
    private bool _sawStructuredRejection;
    private bool _sawWorkActivity;
    private JsonException? _lastJsonError;
    private bool _insideAssistantTurn;
    private bool _sawCompleteAssistantTurn;
    private bool _sawTerminalResult;
    private bool _sawUnscopedAssistantText;
    private bool _sawIncompleteAssistantTurn;

    public string? PrimaryErrorMessage => _errorMessages.FirstOrDefault();
    public string? FailureKind { get; private set; }
    public string? FailureWorkState { get; private set; }

    public GitHubCopilotStreamAccumulator(IAgentRunLog runLog)
    {
        _runLog = runLog;
    }

    public void OnStdoutLine(string line)
    {
        if (string.IsNullOrWhiteSpace(line))
        {
            return;
        }

        _sawNonWhitespace = true;
        JsonElement root;
        try
        {
            root = JsonSerializer.Deserialize<JsonElement>(line);
        }
        catch (JsonException ex)
        {
            _lastJsonError = ex;
            _sawJsonError = true;
            CliJson.TraceException(ex);
            NoteSession(CliJson.FindCopilotResumeHint(line));
            _runLog.WriteProcessLine("stdout", line);
            return;
        }

        if (root.ValueKind != JsonValueKind.Object)
        {
            _sawJsonError = true;
            NoteSession(CliJson.FindCopilotResumeHint(line));
            _runLog.WriteProcessLine("stdout", line);
            return;
        }

        _jsonLineCount++;
        NoteSession(CliJson.FindExplicitSessionId(root) ?? CliJson.FindCopilotResumeHint(line));
        var type = CliJson.FindFirstString(root, "type") ?? "unknown";
        if (IsWorkEvent(type, root))
        {
            _sawWorkActivity = true;
        }

        if (string.Equals(type, "session.error", StringComparison.OrdinalIgnoreCase)
            || string.Equals(type, "model.call_failure", StringComparison.OrdinalIgnoreCase))
        {
            _sawStructuredRejection = true;
            RecordStructuredError(root);
        }

        if (GitHubCopilotOutputParser.IsAssistantTurnStart(type))
        {
            if (_insideAssistantTurn || _currentTurn.Count > 0)
            {
                _sawIncompleteAssistantTurn = true;
                _currentTurn.Clear();
            }

            _insideAssistantTurn = true;
        }
        var assistantText = GitHubCopilotOutputParser.ReadAssistantText(root);
        _runLog.WriteAgentEvent(type, root, GitHubCopilotHumanSummary.Format(type, root, assistantText));
        if (!string.IsNullOrWhiteSpace(assistantText))
        {
            _sawWorkActivity = true;
            _texts.Add(assistantText);
            if (_insideAssistantTurn)
            {
                _currentTurn.Add(assistantText);
            }
            else
            {
                _sawUnscopedAssistantText = true;
            }
        }

        if (GitHubCopilotOutputParser.IsAssistantTurnEnd(type))
        {
            if (!_insideAssistantTurn)
            {
                _sawIncompleteAssistantTurn = true;
            }
            else
            {
                CommitTurn();
            }

            _insideAssistantTurn = false;
        }

        if (GitHubCopilotOutputParser.IsTerminalResult(type))
        {
            _sawTerminalResult = true;
            if (HasCodeChanges(root))
            {
                _sawWorkActivity = true;
            }
        }
    }

    public bool IsUsageLimit(string? stderr = null)
    {
        foreach (var code in _errorCodes)
        {
            if (UsageLimitCodes.Contains(code))
            {
                return true;
            }
        }

        foreach (var message in _errorMessages)
        {
            if (ContainsUsageLimitPhrase(message))
            {
                return true;
            }
        }

        if (_errorStatusCodes.Contains(402))
        {
            foreach (var message in _errorMessages)
            {
                if (ContainsPaymentLimitKeyword(message))
                {
                    return true;
                }
            }

            if (ContainsPaymentLimitKeyword(stderr))
            {
                return true;
            }
        }

        return ContainsUsageLimitPhrase(stderr);
    }

    /// <summary>
    /// 構造化エラーイベントを受信し、JSON 破損も作業活動もない場合のみ未着手とする。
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

    private void RecordStructuredError(JsonElement root)
    {
        var source = CliJson.TryGetPropertyIgnoreCase(root, "data", out var data) && data.ValueKind == JsonValueKind.Object
            ? data
            : root;
        AddIfText(_errorCodes, CliJson.FindFirstString(source, "errorType", "code", "reason"));
        AddIfText(_errorCodes, CliJson.FindFirstString(root, "errorType", "code"));
        AddIfText(_errorMessages, CliJson.FindFirstString(source, "message", "error"));
        AddIfText(_errorMessages, CliJson.FindFirstString(root, "message", "error"));
        if (CliJson.TryGetPropertyIgnoreCase(source, "statusCode", out var statusElement)
            && statusElement.ValueKind == JsonValueKind.Number
            && statusElement.TryGetInt32(out var statusCode))
        {
            _errorStatusCodes.Add(statusCode);
        }
        else if (CliJson.TryGetPropertyIgnoreCase(root, "statusCode", out var rootStatus)
            && rootStatus.ValueKind == JsonValueKind.Number
            && rootStatus.TryGetInt32(out var rootStatusCode))
        {
            _errorStatusCodes.Add(rootStatusCode);
        }
    }

    private static bool IsWorkEvent(string type, JsonElement root)
    {
        if (type.StartsWith("tool.", StringComparison.OrdinalIgnoreCase)
            || type.StartsWith("assistant.tool_call", StringComparison.OrdinalIgnoreCase)
            || string.Equals(type, "model.tool_execution", StringComparison.OrdinalIgnoreCase)
            || string.Equals(type, "tool_call", StringComparison.OrdinalIgnoreCase)
            || string.Equals(type, "tool_result", StringComparison.OrdinalIgnoreCase)
            || string.Equals(type, "tool", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (string.Equals(type, "assistant.message", StringComparison.OrdinalIgnoreCase)
            || string.Equals(type, "model.message", StringComparison.OrdinalIgnoreCase))
        {
            var payload = CliJson.TryGetPropertyIgnoreCase(root, "data", out var data) && data.ValueKind == JsonValueKind.Object
                ? data
                : root;
            if (CliJson.TryGetPropertyIgnoreCase(payload, "toolRequests", out var toolRequests)
                && toolRequests.ValueKind == JsonValueKind.Array
                && toolRequests.GetArrayLength() > 0)
            {
                return true;
            }
        }

        return false;
    }

    private static bool HasCodeChanges(JsonElement root)
    {
        if (!CliJson.TryGetPropertyIgnoreCase(root, "usage", out var usage) || usage.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        if (!CliJson.TryGetPropertyIgnoreCase(usage, "codeChanges", out var changes) || changes.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        if (CliJson.TryGetPropertyIgnoreCase(changes, "linesAdded", out var added)
            && added.ValueKind == JsonValueKind.Number
            && added.TryGetInt64(out var addedCount)
            && addedCount > 0)
        {
            return true;
        }

        if (CliJson.TryGetPropertyIgnoreCase(changes, "linesRemoved", out var removed)
            && removed.ValueKind == JsonValueKind.Number
            && removed.TryGetInt64(out var removedCount)
            && removedCount > 0)
        {
            return true;
        }

        return CliJson.TryGetPropertyIgnoreCase(changes, "filesModified", out var files)
            && files.ValueKind == JsonValueKind.Array
            && files.GetArrayLength() > 0;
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

    private static bool ContainsPaymentLimitKeyword(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        foreach (var keyword in PaymentRequiredLimitKeywords)
        {
            if (text.Contains(keyword, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    public ParsedCliOutput Complete()
    {
        if (!_sawNonWhitespace)
        {
            throw new InvalidOperationException("GitHub Copilot CLI returned empty stdout.");
        }

        if (_jsonLineCount == 0)
        {
            throw new InvalidOperationException(
                "GitHub Copilot CLI stdout did not contain JSONL objects.",
                _lastJsonError);
        }

        if (_sawStructuredRejection && IsUsageLimit())
        {
            FailureKind = AgentFailureKind.UsageLimit;
            FailureWorkState = ResolveWorkState();
            throw new InvalidOperationException(
                "GitHub Copilot CLI reported a usage limit error: " + (PrimaryErrorMessage ?? "usage limit exceeded"));
        }

        if (_texts.Count == 0)
        {
            if (_sawStructuredRejection)
            {
                FailureKind = IsUsageLimit() ? AgentFailureKind.UsageLimit : "output_parse_failed";
                FailureWorkState = ResolveWorkState();
                throw new InvalidOperationException(
                    "GitHub Copilot CLI reported an error without assistant text: " + (PrimaryErrorMessage ?? "unknown error"));
            }

            throw new InvalidOperationException("GitHub Copilot CLI JSONL did not contain assistant text.");
        }

        var hasVerifiedFinalResponse = _sawTerminalResult
            && _sawCompleteAssistantTurn
            && !_insideAssistantTurn
            && !_sawIncompleteAssistantTurn
            && !_sawUnscopedAssistantText
            && _completedTurns.Count > 0;
        var output = hasVerifiedFinalResponse
            ? _completedTurns[^1]
            : string.Join("\n", _texts);
        var outputKind = hasVerifiedFinalResponse
            ? "final_response"
            : "assistant_transcript";
        return new ParsedCliOutput(_sessionId ?? string.Empty, output, outputKind);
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

    private void CommitTurn()
    {
        if (_currentTurn.Count == 0)
        {
            return;
        }

        _completedTurns.Add(string.Join("", _currentTurn));
        _currentTurn.Clear();
        _sawCompleteAssistantTurn = true;
    }
}
internal static class GitHubCopilotHumanSummary
{
    public static string Format(string type, JsonElement root, string? assistantText)
    {
        if (!string.IsNullOrWhiteSpace(assistantText))
        {
            return "assistant: " + assistantText;
        }

        if (string.Equals(type, "result", StringComparison.OrdinalIgnoreCase))
        {
            return "result sessionId=" + (CliJson.FindExplicitSessionId(root) ?? string.Empty);
        }

        if (string.Equals(type, "session", StringComparison.OrdinalIgnoreCase))
        {
            return "session sessionId=" + (CliJson.FindExplicitSessionId(root) ?? string.Empty);
        }

        if (AgentLogSummary.LooksLikeTool(type, root))
        {
            var started = !type.Contains("update", StringComparison.OrdinalIgnoreCase)
                && !type.Contains("result", StringComparison.OrdinalIgnoreCase);
            return AgentLogSummary.DescribeTool(root, started);
        }

        if (AgentLogSummary.LooksLikeMode(type))
        {
            return AgentLogSummary.DescribeModeOrLifecycle(type, root);
        }

        return AgentLogSummary.DescribeGeneric(type, root);
    }
}

internal static class GitHubCopilotOutputParser
{
    internal static bool IsAssistantTurnStart(string type)
    {
        return string.Equals(type, "assistant.turn_start", StringComparison.OrdinalIgnoreCase);
    }

    internal static bool IsAssistantTurnEnd(string type)
    {
        return string.Equals(type, "assistant.turn_end", StringComparison.OrdinalIgnoreCase);
    }

    internal static bool IsTerminalResult(string type)
    {
        return string.Equals(type, "result", StringComparison.OrdinalIgnoreCase);
    }

    internal static string? ReadAssistantText(JsonElement root)
    {
        if (CliJson.TryGetPropertyIgnoreCase(root, "type", out var typeElement))
        {
            var type = typeElement.GetString();
            if (type is not null
                && !string.Equals(type, "assistant", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(type, "assistant.message", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(type, "assistant_message", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(type, "message", StringComparison.OrdinalIgnoreCase)
                && !string.Equals(type, "final", StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }
        }

        if (CliJson.TryGetPropertyIgnoreCase(root, "data", out var data))
        {
            var fromData = CliJson.FindFirstString(data, "content", "text", "message", "output", "result");
            if (!string.IsNullOrWhiteSpace(fromData))
            {
                return fromData;
            }
        }

        return CliJson.FindFirstString(root, "text", "content", "message", "output", "result");
    }
}
