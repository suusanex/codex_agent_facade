using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

/// <summary>
/// Grok Build の unified.jsonl を差分で読む。公開された相関 API もファイル同一性の API も無いため、
/// 読取位置、消費済み先頭の SHA-256、未完行の保持だけをこの境界に置く。
/// 照合そのものは <see cref="GrokPromptCorrelation"/> が行う。
/// </summary>
internal interface IGrokUnifiedLogReader
{
    GrokLogCursor CaptureCursor();

    GrokLogRead Read(GrokLogCursor cursor);
}

internal sealed record GrokLogCursor(long Offset, byte[] Pending, bool Abandoned, string? Problem, string? Continuity = null)
{
    public static GrokLogCursor At(long offset)
    {
        return new GrokLogCursor(offset, Array.Empty<byte>(), false, null);
    }
}

internal sealed record GrokLogRead(IReadOnlyList<string> Lines, GrokLogCursor Cursor);

/// <summary>
/// %USERPROFILE%\.grok\logs\unified.jsonl を FileShare.ReadWrite で読む。
/// ハンドルは呼び出しのたびに閉じる。Grok が書き込み中でも共有読みする。
/// </summary>
internal sealed class FileGrokUnifiedLogReader : IGrokUnifiedLogReader
{
    internal const int MaxPendingBytes = 4 * 1024 * 1024;

    private static readonly Encoding Utf8Strict = new UTF8Encoding(
        encoderShouldEmitUTF8Identifier: false,
        throwOnInvalidBytes: true);

    private readonly string _path;

    public FileGrokUnifiedLogReader(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        _path = path;
    }

    public static FileGrokUnifiedLogReader CreateDefault()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return new FileGrokUnifiedLogReader(Path.Combine(home, ".grok", "logs", "unified.jsonl"));
    }

    public GrokLogCursor CaptureCursor()
    {
        try
        {
            if (!File.Exists(_path))
            {
                return GrokLogCursor.At(0);
            }

            using var stream = Open();
            if (stream.Length == 0)
            {
                return GrokLogCursor.At(0);
            }

            // 長さだけでは同サイズの置換を見分けられない。消費済み先頭の SHA-256 を連続性にする。
            return new GrokLogCursor(stream.Length, Array.Empty<byte>(), false, null, HashConsumed(stream, stream.Length));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 相関できない場合は救済しない。通常の終了待ちは継続する。
            CliJson.TraceException(ex);
            return new GrokLogCursor(0, Array.Empty<byte>(), true, "unreadable");
        }
    }

    public GrokLogRead Read(GrokLogCursor cursor)
    {
        ArgumentNullException.ThrowIfNull(cursor);
        if (cursor.Abandoned)
        {
            return new GrokLogRead(Array.Empty<string>(), cursor);
        }

        try
        {
            if (!File.Exists(_path))
            {
                if (cursor.Offset == 0 && cursor.Pending.Length == 0)
                {
                    return new GrokLogRead(Array.Empty<string>(), cursor);
                }

                return Stop(cursor, "missing");
            }

            using var stream = Open();
            if (stream.Length < cursor.Offset)
            {
                return Stop(cursor, "replaced");
            }

            // 短縮だけでなく、同サイズ以上への置換や truncate 後の再成長もここで捨てる。
            if (cursor.Offset > 0
                && !string.Equals(HashConsumed(stream, cursor.Offset), cursor.Continuity, StringComparison.Ordinal))
            {
                return Stop(cursor, "replaced");
            }

            stream.Position = cursor.Offset;
            var remaining = stream.Length - cursor.Offset;
            if (remaining > int.MaxValue)
            {
                return Stop(cursor, "unreadable");
            }

            var fresh = new byte[(int)remaining];
            var read = 0;
            while (read < fresh.Length)
            {
                var count = stream.Read(fresh, read, fresh.Length - read);
                if (count == 0)
                {
                    break;
                }

                read += count;
            }

            if (read != fresh.Length)
            {
                return Stop(cursor, "unreadable");
            }

            var combinedLength = cursor.Pending.Length + fresh.Length;
            var combined = new byte[combinedLength];
            Buffer.BlockCopy(cursor.Pending, 0, combined, 0, cursor.Pending.Length);
            if (fresh.Length > 0)
            {
                Buffer.BlockCopy(fresh, 0, combined, cursor.Pending.Length, fresh.Length);
            }

            var lines = new List<string>();
            var start = 0;
            for (var index = 0; index < combined.Length; index++)
            {
                if (combined[index] != (byte)'\n')
                {
                    continue;
                }

                var length = index - start;
                if (length > 0 && combined[start + length - 1] == (byte)'\r')
                {
                    length--;
                }

                if (length > 0)
                {
                    lines.Add(Utf8Strict.GetString(combined, start, length));
                }

                start = index + 1;
            }

            var pendingLength = combined.Length - start;
            if (pendingLength > MaxPendingBytes)
            {
                return Stop(cursor, "line-too-long");
            }

            var pending = pendingLength == 0 ? Array.Empty<byte>() : combined[start..];
            var nextOffset = cursor.Offset + fresh.Length;
            if (cursor.Offset > 0
                && !string.Equals(HashConsumed(stream, cursor.Offset), cursor.Continuity, StringComparison.Ordinal))
            {
                return Stop(cursor, "replaced");
            }

            var continuity = nextOffset == 0 ? null : HashConsumed(stream, cursor.Offset, fresh);
            var next = new GrokLogCursor(nextOffset, pending, false, null, continuity);
            return new GrokLogRead(lines, next);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DecoderFallbackException)
        {
            CliJson.TraceException(ex);
            return Stop(cursor, "unreadable");
        }
    }

    private static string HashConsumed(Stream stream, long prefixLength, byte[]? suffix = null)
    {
        stream.Position = 0;
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[81920];
        var remaining = prefixLength;
        while (remaining > 0)
        {
            var count = stream.Read(buffer, 0, (int)Math.Min(buffer.Length, remaining));
            if (count == 0)
            {
                throw new EndOfStreamException("The Grok log ended before the consumed prefix.");
            }

            hash.AppendData(buffer, 0, count);
            remaining -= count;
        }

        if (suffix is { Length: > 0 })
        {
            hash.AppendData(suffix);
        }

        return Convert.ToHexString(hash.GetHashAndReset());
    }

    private FileStream Open()
    {
        return new FileStream(
            _path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete);
    }

    private static GrokLogRead Stop(GrokLogCursor cursor, string problem)
    {
        return new GrokLogRead(
            Array.Empty<string>(),
            new GrokLogCursor(cursor.Offset, cursor.Pending, true, problem));
    }
}

/// <summary>
/// 今回の起動以降の shell ログから、プロンプト実行・バックグラウンド monitor 待機・再起床の状態を確定する。
/// Grok は起動 PID・session・prompt・task 結果を結び付ける公開 API を出していない。
/// 実測形式（src、pid、ts、sid、msg、ctx）の一致だけを見る。
/// 作業ディレクトリはジャンクションで表記が分かれるため照合しない。
/// <c>task-completed-&lt;task_id&gt;</c> の wake が queue に残っても、同じ task の結果を
/// stdout の terminal 結果、または <c>block_waited</c> / explicit kill で取得済みなら未処理にしない。
/// 結果未取得の wake は task id を診断へ残す。prompt 開始は、その prompt が表す wake だけを外し、
/// 未開始の task wake や別 prompt の queue は残す。この対応を返す BCL・公開 API は無いため、観測済みの2系統をここで照合する。
/// </summary>
internal sealed class GrokPromptCorrelation
{
    private const string WakePromptPrefix = "task-completed-";

    private readonly HashSet<string> _pendingMonitorCallIds = new(StringComparer.Ordinal);
    private readonly Queue<string> _pendingMonitorCallOrder = new();
    private readonly HashSet<string> _wokenTaskIds = new(StringComparer.Ordinal);
    private readonly HashSet<string> _pendingWakeTaskIds = new(StringComparer.Ordinal);
    private readonly HashSet<string> _pendingUnscopedPromptIds = new(StringComparer.Ordinal);
    private readonly HashSet<string> _resultConsumedTaskIds = new(StringComparer.Ordinal);
    private bool _abandoned;
    private string? _abandonReason;
    private string? _indeterminateReason;
    private bool _sessionBound;
    private string? _sessionId;
    private string? _version;
    private string? _activePromptId;
    private string? _lastFinishedPromptId;
    private DateTimeOffset _activePromptStartedAt;
    private bool _promptFailed;
    private bool _hasAnonymousWake;
    private bool _sawMonitorOrWakeAdmission;
    private int _observedEventCount;
    private int _anonymousPendingMonitorCount;
    private GrokCompletionEvidence? _success;
    private GrokCompletionEvidence? _latestDoneEvidence;

    public bool IsAbandoned => _abandoned;

    public string? AbandonReason => _abandonReason;

    public bool HasIndeterminateState => _indeterminateReason is not null;

    public string? IndeterminateReason => _indeterminateReason;

    public bool HasObservedEvents => _observedEventCount > 0;

    public bool IsPromptInFlight => _activePromptId is not null;

    /// <summary>
    /// 対象 session のターンが 1 回以上 done まで進んだ。
    /// </summary>
    public bool HasFinishedPrompt => _lastFinishedPromptId is not null;

    /// <summary>
    /// まだ開始されていない wake、task に結び付かない queue、または task id の無い admission が残っている。
    /// 結果取得済みかは含まない。完了判定は <see cref="HasUnresolvedWake"/> を使う。
    /// </summary>
    public bool IsWakePending => _pendingWakeTaskIds.Count > 0 || HasPendingUnscopedWake();

    public IReadOnlySet<string> PendingWakeTaskIds => _pendingWakeTaskIds;

    /// <summary>
    /// 内部ログが blocking wait または explicit kill により結果消費済みと示した task。
    /// stdout の terminal 結果とは別の取得済み証拠である。
    /// </summary>
    public IReadOnlySet<string> ResultConsumedTaskIds => _resultConsumedTaskIds;

    public bool PromptFailed => _promptFailed;

    public bool SawMonitorOrWakeAdmission => _sawMonitorOrWakeAdmission;

    public IReadOnlySet<string> WokenTaskIds => _wokenTaskIds;

    public GrokCompletionEvidence? Success => TryGetConfirmedCompletion();

    /// <summary>
    /// 進行中ターン・未取得の wake・未解消 monitor・異常状態がすべて無い場合のみ、直近完了ターンの完了証拠を返す。
    /// stdout 側で終了・Kill を確認できた monitor toolCallId は除外して整合させる。
    /// <paramref name="retrievedBackgroundTaskIds"/> は streaming-json で terminal 結果を確認できた task。
    /// ここに含まれる wake、または内部ログで結果消費済みの wake は未処理にしない。
    /// </summary>
    public GrokCompletionEvidence? TryGetConfirmedCompletion(
        IReadOnlySet<string>? resolvedMonitorToolCallIds = null,
        IReadOnlySet<string>? retrievedBackgroundTaskIds = null)
    {
        if (_abandoned
            || _indeterminateReason is not null
            || _promptFailed
            || _activePromptId is not null
            || HasUnresolvedWake(retrievedBackgroundTaskIds)
            || HasUnresolvedMonitorWait(resolvedMonitorToolCallIds))
        {
            return null;
        }

        return _success ?? _latestDoneEvidence;
    }

    /// <summary>
    /// 結果未取得の wake、または task に結び付かない queue が残っているかを返す。
    /// </summary>
    public bool HasUnresolvedWake(IReadOnlySet<string>? retrievedBackgroundTaskIds = null)
    {
        if (HasPendingUnscopedWake())
        {
            return true;
        }

        foreach (var taskId in _pendingWakeTaskIds)
        {
            if (!IsWakeTaskResolved(taskId, retrievedBackgroundTaskIds))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// 未取得の wake を task id 付きで説明する。未取得の id が無い queue は task を特定できない旨の文面にする。
    /// </summary>
    public string DescribeUnresolvedWake(IReadOnlySet<string>? retrievedBackgroundTaskIds = null)
    {
        var unresolved = new List<string>();
        foreach (var taskId in _pendingWakeTaskIds)
        {
            if (!IsWakeTaskResolved(taskId, retrievedBackgroundTaskIds))
            {
                unresolved.Add(taskId);
            }
        }

        unresolved.Sort(StringComparer.Ordinal);
        if (unresolved.Count == 0)
        {
            return "queued or background wake prompt remained pending";
        }

        var message = "queued wake prompt remained pending for unretrieved tasks: " + string.Join(", ", unresolved);
        if (HasPendingUnscopedWake())
        {
            message += "; an unrelated queued prompt remained pending";
        }

        return message;
    }

    /// <summary>
    /// 内部ログ上で未解消の monitor 実行が残っているかを返す。
    /// stdout 側で終了・Kill を確認できた toolCallId は除外して二重待機を防ぐ。
    /// </summary>
    public bool HasUnresolvedMonitorWait(IReadOnlySet<string>? resolvedMonitorToolCallIds = null)
    {
        if (_anonymousPendingMonitorCount > 0)
        {
            return true;
        }

        if (_pendingMonitorCallIds.Count == 0)
        {
            return false;
        }

        if (resolvedMonitorToolCallIds is null || resolvedMonitorToolCallIds.Count == 0)
        {
            return true;
        }

        foreach (var callId in _pendingMonitorCallIds)
        {
            if (!resolvedMonitorToolCallIds.Contains(callId))
            {
                return true;
            }
        }

        return false;
    }

    public void Observe(string line, int processId, DateTimeOffset launchedAt, string? resumeSessionId)
    {
        if (_abandoned)
        {
            return;
        }

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(line);
        }
        catch (JsonException ex)
        {
            CliJson.TraceException(ex);
            Abandon("Grok internal log line was not valid JSON.");
            return;
        }

        using (document)
        {
            Observe(document.RootElement, processId, launchedAt, resumeSessionId);
        }
    }

    private void Observe(JsonElement root, int processId, DateTimeOffset launchedAt, string? resumeSessionId)
    {
        if (root.ValueKind != JsonValueKind.Object)
        {
            Abandon("Grok internal log line was not a JSON object.");
            return;
        }

        if (!TryReadEnvelope(root, out var timestamp, out var source, out var pid, out var message))
        {
            Abandon("Grok internal log line did not have the expected envelope.");
            return;
        }

        // launchedAt はプロセス起動直前の時刻。それより前は過去の記録として無視する。
        if (!string.Equals(source, "shell", StringComparison.Ordinal) || pid != processId || timestamp < launchedAt)
        {
            return;
        }

        _observedEventCount++;

        if (string.Equals(message, "session created", StringComparison.Ordinal)
            || string.Equals(message, "session loaded", StringComparison.Ordinal))
        {
            ObserveSession(root, timestamp, message, resumeSessionId);
            return;
        }

        if (string.Equals(message, "shell.tool.exec_done", StringComparison.Ordinal))
        {
            ObserveToolExecDone(root);
            return;
        }

        if (string.Equals(message, "shell.task_wake.bridge_admission", StringComparison.Ordinal))
        {
            ObserveTaskWakeBridgeAdmission(root);
            return;
        }

        if (string.Equals(message, "shell.task_wake.actor_admission", StringComparison.Ordinal))
        {
            ObserveTaskWakeActorAdmission(root);
            return;
        }

        if (string.Equals(message, "shell.task_wake.suppressed", StringComparison.Ordinal))
        {
            ObserveTaskWakeSuppressed(root);
            return;
        }

        if (string.Equals(message, "shell.prompt.queued", StringComparison.Ordinal))
        {
            ObservePromptQueued(root);
            return;
        }

        if (string.Equals(message, "shell.handle_prompt.start", StringComparison.Ordinal))
        {
            ObserveStart(root, timestamp);
            return;
        }

        if (string.Equals(message, "shell.handle_prompt.done", StringComparison.Ordinal))
        {
            ObserveDone(root, timestamp, processId);
        }
    }

    private void ObserveSession(JsonElement root, DateTimeOffset timestamp, string message, string? resumeSessionId)
    {
        if (!TryReadSession(root, out var sessionId, out var version))
        {
            Abandon("Grok internal log " + message + " did not include a session id and version.");
            return;
        }

        if (!string.IsNullOrWhiteSpace(resumeSessionId)
            && !string.Equals(sessionId, resumeSessionId, StringComparison.Ordinal))
        {
            Abandon("Grok internal log session did not match the requested session.");
            return;
        }

        if (_sessionBound && !string.Equals(_sessionId, sessionId, StringComparison.Ordinal))
        {
            Abandon("Grok internal log had more than one session for the process.");
            return;
        }

        if (_version is not null && !string.Equals(_version, version, StringComparison.Ordinal))
        {
            Abandon("Grok internal log version changed while correlating the prompt.");
            return;
        }

        _sessionBound = true;
        _sessionId = sessionId;
        _version ??= version;
        _ = timestamp;
    }

    private void ObserveToolExecDone(JsonElement root)
    {
        if (!ValidateBoundSessionIfPresent(root))
        {
            return;
        }

        if (!TryGetProperty(root, "ctx", out var context) || context.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        var toolName = ReadOptionalString(context, "tool_name");
        if (!string.Equals(toolName, "monitor", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        var succeeded = TryReadBoolean(context, "success", out var flag)
            ? flag
            : string.Equals(ReadOptionalString(context, "outcome"), "success", StringComparison.OrdinalIgnoreCase);
        if (!succeeded)
        {
            return;
        }

        _sawMonitorOrWakeAdmission = true;
        var toolCallId = ReadOptionalString(context, "tool_call_id");
        if (!string.IsNullOrWhiteSpace(toolCallId))
        {
            if (_pendingMonitorCallIds.Add(toolCallId))
            {
                _pendingMonitorCallOrder.Enqueue(toolCallId);
            }
        }
        else
        {
            _anonymousPendingMonitorCount++;
        }
    }

    private void ObserveTaskWakeBridgeAdmission(JsonElement root)
    {
        if (!ValidateBoundSessionIfPresent(root))
        {
            return;
        }

        if (!TryGetProperty(root, "ctx", out var context) || context.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        var admitted = TryReadBoolean(context, "admitted", out var a) && a;
        var enqueued = TryReadBoolean(context, "enqueued", out var e) && e;
        var isMonitor = TryReadBoolean(context, "monitor", out var m) && m;
        var taskId = ReadOptionalString(context, "task_id");

        if (isMonitor && (admitted || enqueued) && TryMarkWokenTask(taskId))
        {
            ResolveOnePendingMonitor();
        }

        if (admitted || enqueued)
        {
            MarkWake(taskId, sawAdmission: true);
        }
    }

    private void ObserveTaskWakeActorAdmission(JsonElement root)
    {
        if (!ValidateBoundSessionIfPresent(root))
        {
            return;
        }

        if (!TryGetProperty(root, "ctx", out var context) || context.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        if (TryReadBoolean(context, "admitted", out var admitted) && admitted)
        {
            MarkWake(ReadOptionalString(context, "task_id"), sawAdmission: true);
        }
    }

    private void ObserveTaskWakeSuppressed(JsonElement root)
    {
        if (!ValidateBoundSessionIfPresent(root))
        {
            return;
        }

        if (!TryGetProperty(root, "ctx", out var context) || context.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        var taskId = ReadOptionalString(context, "task_id");
        var killed = TryReadBoolean(context, "explicitly_killed", out var killedFlag) && killedFlag;
        var blockWaited = TryReadBoolean(context, "block_waited", out var waitedFlag) && waitedFlag;
        if (killed && TryMarkWokenTask(taskId))
        {
            ResolveOnePendingMonitor();
        }

        // block_waited / explicit kill は、wake を積まず結果を消費したという内部ログの明示である。
        if ((killed || blockWaited) && !string.IsNullOrWhiteSpace(taskId))
        {
            _pendingWakeTaskIds.Remove(taskId);
            _resultConsumedTaskIds.Add(taskId);
        }
    }

    private void ObservePromptQueued(JsonElement root)
    {
        if (!_sessionBound || !ValidateBoundSessionIfPresent(root))
        {
            return;
        }

        if (!TryGetProperty(root, "ctx", out var context) || context.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        var queuedPromptId = ReadOptionalString(context, "prompt_id");
        if (string.IsNullOrWhiteSpace(queuedPromptId))
        {
            return;
        }

        if (string.Equals(queuedPromptId, _activePromptId, StringComparison.Ordinal))
        {
            return;
        }

        if (TryReadWakeTaskId(queuedPromptId, out var taskId))
        {
            MarkWake(taskId, sawAdmission: false);
            return;
        }

        // 利用者 prompt も queue される。task に結び付かない id は、その prompt の開始でだけ外す。
        _pendingUnscopedPromptIds.Add(queuedPromptId);
        _success = null;
    }

    private void ObserveStart(JsonElement root, DateTimeOffset timestamp)
    {
        if (!_sessionBound || _sessionId is null)
        {
            Abandon("Grok internal log recorded a prompt start before the session.");
            return;
        }

        if (!TryReadPrompt(root, out var sessionId, out var promptId, out var version))
        {
            Abandon("Grok internal log prompt start did not include the expected identifiers.");
            return;
        }

        if (!string.Equals(sessionId, _sessionId, StringComparison.Ordinal))
        {
            Abandon("Grok internal log prompt start session did not match.");
            return;
        }

        if (_version is not null && !string.Equals(_version, version, StringComparison.Ordinal))
        {
            Abandon("Grok internal log version changed while correlating the prompt.");
            return;
        }

        if (_activePromptId is not null)
        {
            if (string.Equals(_activePromptId, promptId, StringComparison.Ordinal))
            {
                return;
            }

            Abandon("Grok internal log started another prompt before the target prompt completed.");
            return;
        }

        // 前ターンが閉じ終わった後の再起床・継続ターン。直前ターンの完了証拠は一旦無効化して最新ターンを追う。
        // 開始した prompt 自身の wake だけを外す。未開始の task wake、別 prompt の queue、task id の無い admission は残す。
        _success = null;
        _latestDoneEvidence = null;
        _lastFinishedPromptId = null;
        _activePromptId = promptId;
        _activePromptStartedAt = timestamp;
        _version ??= version;

        if (TryReadWakeTaskId(promptId, out var taskId))
        {
            _pendingWakeTaskIds.Remove(taskId);
            _sawMonitorOrWakeAdmission = true;
            if (TryMarkWokenTask(taskId))
            {
                ResolveOnePendingMonitor();
            }
        }
        else
        {
            _pendingUnscopedPromptIds.Remove(promptId);
        }
    }

    private void ObserveDone(JsonElement root, DateTimeOffset timestamp, int processId)
    {
        if (_sessionId is null || (_activePromptId is null && _lastFinishedPromptId is null))
        {
            Abandon("Grok internal log recorded a prompt completion before the prompt start.");
            return;
        }

        if (!TryReadDone(root, out var sessionId, out var promptId, out var version, out var ok))
        {
            MarkIndeterminate("Grok internal log prompt completion did not include the expected identifiers or boolean ok.");
            Abandon("Grok internal log prompt completion did not include a boolean ok.");
            return;
        }

        if (_activePromptId is null)
        {
            if (string.Equals(sessionId, _sessionId, StringComparison.Ordinal)
                && string.Equals(promptId, _lastFinishedPromptId, StringComparison.Ordinal))
            {
                if (_version is not null && !string.Equals(_version, version, StringComparison.Ordinal))
                {
                    Abandon("Grok internal log version changed while correlating the prompt.");
                    return;
                }

                // 直前に確定した同一 prompt_id への重複 done（ok=false 後の ok=true、ok=true 後の ok=false 双方）は最初の確定結果を維持し反転させない。
                return;
            }

            Abandon("Grok internal log completion identifiers did not match the target prompt.");
            return;
        }

        if (!string.Equals(sessionId, _sessionId, StringComparison.Ordinal)
            || !string.Equals(promptId, _activePromptId, StringComparison.Ordinal))
        {
            Abandon("Grok internal log completion identifiers did not match the target prompt.");
            return;
        }

        if (timestamp < _activePromptStartedAt)
        {
            Abandon("Grok internal log prompt completion preceded its start.");
            return;
        }

        if (_version is not null && !string.Equals(_version, version, StringComparison.Ordinal))
        {
            Abandon("Grok internal log version changed while correlating the prompt.");
            return;
        }

        _lastFinishedPromptId = _activePromptId;
        _activePromptId = null;

        if (!ok)
        {
            _promptFailed = true;
            _success = null;
            _latestDoneEvidence = null;
            return;
        }

        if (_promptFailed)
        {
            return;
        }

        _version ??= version;
        var evidence = new GrokCompletionEvidence(processId, sessionId, promptId, timestamp, version);
        _latestDoneEvidence = evidence;

        // monitor 待機または未消化の wake が残る prompt.done はターン区切りであり、この時点では全体完了にしない。
        // 結果取得済みの wake は TryGetConfirmedCompletion 側で未処理から外す。ここではログ上の queue の有無だけを見る。
        if (_anonymousPendingMonitorCount > 0 || _pendingMonitorCallIds.Count > 0 || IsWakePending)
        {
            _success = null;
            return;
        }

        _success = evidence;
    }

    private bool ValidateBoundSessionIfPresent(JsonElement root)
    {
        if (!_sessionBound || _sessionId is null)
        {
            return true;
        }

        var sid = ReadOptionalString(root, "sid");
        if (!string.IsNullOrWhiteSpace(sid) && !string.Equals(sid, _sessionId, StringComparison.Ordinal))
        {
            Abandon("Grok internal log event session did not match the bound session.");
            return false;
        }

        return true;
    }

    private bool TryMarkWokenTask(string? taskId)
    {
        if (string.IsNullOrWhiteSpace(taskId))
        {
            return false;
        }

        return _wokenTaskIds.Add(taskId);
    }

    private void MarkWake(string? taskId, bool sawAdmission)
    {
        if (sawAdmission)
        {
            _sawMonitorOrWakeAdmission = true;
        }

        if (!string.IsNullOrWhiteSpace(taskId))
        {
            _pendingWakeTaskIds.Add(taskId);
        }
        else
        {
            // prompt id も task id も無い admission は、後続 prompt の開始では消せない。
            _hasAnonymousWake = true;
        }

        // 取得済みかどうかは stdout と合わせて完了判定時に決める。直前ターンの done 証拠は消さない。
        _success = null;
    }

    private bool HasPendingUnscopedWake()
    {
        return _hasAnonymousWake || _pendingUnscopedPromptIds.Count > 0;
    }

    private bool IsWakeTaskResolved(string taskId, IReadOnlySet<string>? retrievedBackgroundTaskIds)
    {
        if (_resultConsumedTaskIds.Contains(taskId))
        {
            return true;
        }

        return retrievedBackgroundTaskIds is not null && retrievedBackgroundTaskIds.Contains(taskId);
    }

    private static bool TryReadWakeTaskId(string promptId, out string taskId)
    {
        if (promptId.StartsWith(WakePromptPrefix, StringComparison.Ordinal)
            && promptId.Length > WakePromptPrefix.Length)
        {
            taskId = promptId[WakePromptPrefix.Length..];
            if (!string.IsNullOrWhiteSpace(taskId))
            {
                return true;
            }
        }

        taskId = string.Empty;
        return false;
    }

    private void ResolveOnePendingMonitor()
    {
        if (_anonymousPendingMonitorCount > 0)
        {
            _anonymousPendingMonitorCount--;
            return;
        }

        while (_pendingMonitorCallOrder.Count > 0)
        {
            var next = _pendingMonitorCallOrder.Dequeue();
            if (_pendingMonitorCallIds.Remove(next))
            {
                return;
            }
        }
    }

    private void MarkIndeterminate(string reason)
    {
        _indeterminateReason ??= reason;
        _success = null;
        _latestDoneEvidence = null;
    }

    private static string? ReadOptionalString(JsonElement element, string propertyName)
    {
        return TryGetProperty(element, propertyName, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
    }

    private static bool TryReadBoolean(JsonElement element, string propertyName, out bool result)
    {
        result = false;
        if (!TryGetProperty(element, propertyName, out var value)
            || value.ValueKind is not JsonValueKind.True and not JsonValueKind.False)
        {
            return false;
        }

        result = value.GetBoolean();
        return true;
    }

    private static bool TryReadEnvelope(
        JsonElement root,
        out DateTimeOffset timestamp,
        out string source,
        out long pid,
        out string message)
    {
        timestamp = default;
        source = string.Empty;
        pid = 0;
        message = string.Empty;
        if (!TryGetProperty(root, "ts", out var tsElement)
            || tsElement.ValueKind != JsonValueKind.String
            || !DateTimeOffset.TryParse(
                tsElement.GetString(),
                System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.RoundtripKind,
                out timestamp))
        {
            return false;
        }

        if (!TryGetProperty(root, "src", out var sourceElement) || sourceElement.ValueKind != JsonValueKind.String)
        {
            return false;
        }

        source = sourceElement.GetString() ?? string.Empty;
        if (!TryGetProperty(root, "pid", out var pidElement)
            || pidElement.ValueKind != JsonValueKind.Number
            || !pidElement.TryGetInt64(out pid))
        {
            return false;
        }

        if (!TryGetProperty(root, "msg", out var messageElement) || messageElement.ValueKind != JsonValueKind.String)
        {
            return false;
        }

        message = messageElement.GetString() ?? string.Empty;
        return source.Length > 0 && message.Length > 0;
    }

    private static bool TryReadSession(JsonElement root, out string sessionId, out string version)
    {
        return TryReadIdentity(root, requirePrompt: false, out sessionId, out _, out version);
    }

    private static bool TryReadPrompt(JsonElement root, out string sessionId, out string promptId, out string version)
    {
        return TryReadIdentity(root, requirePrompt: true, out sessionId, out promptId, out version);
    }

    private static bool TryReadDone(
        JsonElement root,
        out string sessionId,
        out string promptId,
        out string version,
        out bool ok)
    {
        ok = false;
        if (!TryReadIdentity(root, requirePrompt: true, out sessionId, out promptId, out version))
        {
            return false;
        }

        if (!TryGetProperty(root, "ctx", out var context) || context.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        if (!TryGetProperty(context, "ok", out var okElement) || okElement.ValueKind is not JsonValueKind.True and not JsonValueKind.False)
        {
            return false;
        }

        ok = okElement.GetBoolean();
        return true;
    }

    private static bool TryReadIdentity(
        JsonElement root,
        bool requirePrompt,
        out string sessionId,
        out string promptId,
        out string version)
    {
        sessionId = string.Empty;
        promptId = string.Empty;
        version = string.Empty;
        if (!TryGetProperty(root, "sid", out var sessionElement)
            || sessionElement.ValueKind != JsonValueKind.String)
        {
            return false;
        }

        sessionId = sessionElement.GetString() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(sessionId) || sessionId.Any(char.IsControl))
        {
            return false;
        }

        if (!TryGetProperty(root, "ver", out var versionElement) || versionElement.ValueKind != JsonValueKind.String)
        {
            return false;
        }

        version = versionElement.GetString() ?? string.Empty;
        if (string.IsNullOrWhiteSpace(version) || version.Any(char.IsControl))
        {
            return false;
        }

        if (!requirePrompt)
        {
            return true;
        }

        if (!TryGetProperty(root, "ctx", out var context) || context.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        if (!TryGetProperty(context, "prompt_id", out var promptElement) || promptElement.ValueKind != JsonValueKind.String)
        {
            return false;
        }

        promptId = promptElement.GetString() ?? string.Empty;
        return !string.IsNullOrWhiteSpace(promptId) && !promptId.Any(char.IsControl);
    }

    private static bool TryGetProperty(JsonElement element, string name, out JsonElement value)
    {
        return CliJson.TryGetPropertyIgnoreCase(element, name, out value);
    }

    private void Abandon(string reason)
    {
        if (_abandoned)
        {
            return;
        }

        _abandoned = true;
        _abandonReason = reason;
        _success = null;
        _latestDoneEvidence = null;
    }
}
