/// <summary>
/// Codex へ公開する MCP instructions / tool schema の文言。
/// Facade は薄い transport のまま、caller が worker prompt を構成して委譲できる契約を固定する。
/// </summary>
public static class McpPublicContract
{
    public const string ServerInstructions =
        "Thin execution transport from Codex to GitHub Copilot, Grok Build, Cursor CLI, Codex CLI, or Antigravity CLI. "
        + "The caller is responsible for deciding whether and how to delegate work and for constructing a self-contained prompt for the selected external agent. "
        + "The Facade itself does not plan, split, or semantically rewrite the worker prompt supplied to start_agent. "
        + "Do not interpret this as requiring the caller to forward the original user prompt. "
        + "The caller may derive a narrower worker-specific prompt from its own instructions and context. "
        + "Caller-supplied structured options such as skills may be translated by the selected driver into that agent's native invocation form. "
        + "Optional model is an agent-native base model id supplied by the caller. Its identity is never renamed or replaced by the Facade. "
        + "When it is omitted, empty, or whitespace, the Facade does not pass a model argument and does not select, rename, or fall back to another model. "
        + "Model names inside the worker prompt are not launch settings. "
        + "Optional reasoning_effort and fast are independent execution options, never inferred from the prompt. "
        + "When omitted, they leave the CLI's current behavior unchanged. "
        + "Cursor requires an explicit model for either option; independent fast is unsupported by GitHub Copilot and Grok Build and is rejected. "
        + "Call start_agent with request_id, agent, prompt, and working_directory. "
        + "Each start_agent call is a complete RPC; previous arguments are not retained. "
        + "Generate a new request_id for each distinct agent job. "
        + "A new user turn in the same Codex thread, or continuation of the same external session, still requires a new request_id. "
        + "Reuse the same request_id only when retrying the exact same start_agent request after its result may have been lost. "
        + "After start_agent, normally call wait_agent_job with only the returned jobId until completed, failed, or cancelled. "
        + "Omit timeout_seconds for the normal completion path to use the 300-second default; specify it only when diagnosis, testing, or another explicit constraint requires an override. "
        + "Do not use short-interval get_agent_job polling to wait out a long-running worker. "
        + "Use get_agent_job only for explicit status checks, recovery, or diagnosis. "
        + "wait_agent_job does not start, restart, or cancel the worker. "
        + "A completed job means the Facade accepted a worker result. For GitHub Copilot, Cursor, and Codex that follows CLI termination. For Grok Build it can also follow a correlated internal prompt completion when the CLI does not exit; exitCode is present only when a real process code was observed and is omitted otherwise. "
        + "Distinguish failed jobs, lost responses, and wait timeouts. A recovery retry reuses the same request_id and must not start a second job. "
        + "Successful results expose outputKind as final_response, assistant_transcript, or plan; raw streams are available only in run logs. "
        + "Optional run_mode plan asks Grok Build or Antigravity for a native plan and stops before implementation. Other agents reject it before launch. Omitting run_mode keeps the existing run. "
        + "Reuse session_id from a completed result to continue the same external agent session. "
        + "If a local CLI job (github-copilot, grok-build, cursor, codex, or antigravity) failed or was cancelled after binding an external session id, the snapshot preserves recovery={\"status\":\"bound\",\"sessionId\":\"...\",\"bindingSource\":\"...\"}. "
        + "An omitted recovery means no session id was confirmed, while recovery={\"status\":\"unavailable\",\"reason\":\"...\"} means run-log inspection failed without fabricating a session id. "
        + "The failed or cancelled status and failure cause still hold; only continue with a new request_id and session_id=recovery.sessionId when the user explicitly asks to continue. "
        + "A failed or cancelled snapshot may include observedOutput={\"text\":\"...\",\"scope\":\"all\"}, the response text received before the failure. A running snapshot may include observedOutput with scope latest_message. observedOutput is not a result and does not mean the work succeeded. "
        + "For grok-build, a running snapshot may include attention={\"kind\":\"turn_ended_background_pending\",\"pendingDescription\":\"...\"} when Grok ended its turn while background work is still pending, so it may be waiting for a user action described in its text. wait_agent_job returns once per newly raised attention while the job keeps running. Tell the user what observedOutput asks for, then call wait_agent_job again. "
        + "antigravity runs the local agy CLI from both this host and the one-shot CLI. "
        + "jules is available from this MCP job host only and is rejected by the one-shot CLI before launch. "
        + "antigravity run_mode plan maps to agy --mode plan and returns outputKind plan without planPath. "
        + "antigravity and jules reject fast and a non-empty skills list. "
        + "jules also rejects run_mode, an explicit model, reasoning_effort, and auto_approve=false. "
        + "wait_agent_job also returns when a Jules job is waiting_for_input. Answer with a new request_id and the same session_id. "
        + "cancel_agent_job does not stop a Jules session.";

    public const string StartAgentDescription =
        "Start a coding agent job (github-copilot, grok-build, cursor, codex, antigravity, or jules) and return a jobId immediately. "
        + "The caller constructs a self-contained worker prompt and a request_id for this distinct job. "
        + "Pass request_id, agent, prompt, and working_directory on every call. "
        + "Reuse that request_id only if this start_agent result is lost. "
        + "Then normally call wait_agent_job with only the returned jobId until the job is terminal. "
        + "Omit timeout_seconds to use the 300-second default unless diagnosis, testing, or another explicit constraint requires an override. "
        + "Completed means the Facade accepted a worker result, not that every CLI process exited by itself. Grok Build can complete from its internal prompt log while the process is still running; exitCode is omitted until a real process code is observed. The caller must review the response, diff, tests, and evidence before accepting the work. "
        + "A lost response is recovered with the same request_id; do not start a new job for recovery. "
        + "Successful results expose outputKind as final_response, assistant_transcript, or plan; raw streams are not returned by MCP. "
        + "Optional run_mode plan asks Grok Build or Antigravity for a native plan and stops before implementation. Other agents reject it before launch. A Grok Build plan result includes sessionId and planPath. The workspace file at planPath is the caller-facing published plan artifact. Each successful revision of the same session overwrites it. The next revision reads the Grok session plan, not direct edits of that workspace file. An Antigravity plan result sets outputKind to plan and returns the CLI final response as outputText. It does not include planPath. "
        + "The Facade does not plan, split, or semantically rewrite the supplied worker task. "
        + "Structured options such as skills may be translated by the selected driver. "
        + "When reasoning_effort and fast are omitted, the selected CLI receives the model id as supplied. When either is set, Cursor selects one id from the current cursor-agent model catalog for that base, effort, and fast, and fails before launch when none matches. "
        + "When model is omitted, the Facade does not pass a model argument and does not choose another model. "
        + "Model names inside the worker prompt are not launch settings. "
        + "Optional reasoning_effort is passed as a separate CLI setting; empty or unsafe values are rejected. "
        + "Optional fast is a tri-state boolean: omitted preserves existing behavior, true requests fast, and false requests the provider's explicit non-fast/default tier. "
        + "Cursor requires an explicit model to use reasoning_effort or fast. GitHub Copilot and Grok Build reject either explicit fast value because their CLIs provide no independent fast switch. "
        + "All settings must be specified again when continuing a session or retrying a start_agent request. "
        + "antigravity runs the local agy CLI. jules uses the Jules API from the MCP job host only. "
        + "Both reject fast and a non-empty skills list. antigravity accepts run_mode plan. jules rejects run_mode, an explicit model, reasoning_effort, and auto_approve=false. "
        + "A jules snapshot may include sessionId, sessionUrl, inputPrompt, remotePhase, and artifacts. "
        + "waiting_for_input is a settled Jules state and ends the wait. Jules cancellation is unsupported and does not change the remote session.";

    public const string GetAgentJobDescription =
        "Get the current status or terminal result of a previously started agent job. "
        + "Does not start, restart, or cancel work. "
        + "Use this for explicit status checks, recovery, or diagnosis. "
        + "A failed snapshot includes a stable failure object when available; it is distinct from a wait timeout or a lost response. "
        + "failure.kind may be usage_limit when Codex CLI or GitHub Copilot CLI explicitly reports usage/quota/spend exhaustion (generic 429 or rate limits are excluded), and failure.workState is not_started or started only when structured evidence confirms it (omitted when indeterminate). "
        + "For failed or cancelled local CLI jobs, an omitted recovery means no session id was confirmed, recovery.status='bound' exposes a confirmed recovery.sessionId for user-requested continuation with a new request_id, and recovery.status='unavailable' reports run-log inspection failures via recovery.reason without inventing an id. "
        + "observedOutput is response text observed before failure or cancellation (scope all) or while running (scope latest_message); it is not a result. A running grok-build snapshot may include attention. "
        + "Do not poll this tool at a short interval to wait for a long-running worker; use wait_agent_job instead.";

    public const string WaitAgentJobDescription =
        "Wait until a previously started agent job is completed, failed, cancelled, or waiting_for_input, or until timeout_seconds elapses. Normally omit timeout_seconds and use wait_agent_job(job_id); the Facade then applies a 300-second upper bound. "
        + "Specify timeout_seconds only for diagnosis, testing, or another explicit constraint; an explicit value is not replaced by the default. "
        + "Does not start, restart, or cancel the worker. "
        + "If the job is already terminal, return immediately. "
        + "A running grok-build job also returns once when a new attention is raised; that running snapshot includes attention and observedOutput. Later waits ignore an attention that was already returned. "
        + "On timeout, return the current running snapshot and leave the worker running. "
        + "Cancelling this wait does not cancel the worker; use cancel_agent_job to stop it. "
        + "Do not repeat short waits as the normal completion path.";

    public const string WaitTimeoutSecondsDescription =
        "Optional maximum seconds to wait for a terminal job state. Normally omit this argument; the Facade uses 300 seconds. "
        + "Specify it only for diagnosis, testing, or another explicit constraint. When provided, it must be an integer from 1 to 86400 and is not replaced by the default. "
        + "Timeout returns the current snapshot without cancelling the worker.";

    public const string RequestIdDescription =
        "Caller-generated idempotency key for this distinct agent job. "
        + "Generate a new value for each distinct start_agent job. "
        + "Do not reuse it merely because the Codex thread or external agent session is the same. "
        + "Reuse the exact same value only to recover a lost start_agent result without starting a second agent.";

    public const string WorkingDirectoryDescription =
        "Working directory or worktree for the agent process. "
        + "Required on every start_agent call, including continuations. Previous values are not retained.";

    public const string PromptDescription =
        "Self-contained worker prompt constructed by the caller. "
        + "The Facade does not reinterpret this task payload. It need not be the original user prompt. "
        + "Exact delivery of this string is not guaranteed; the selected driver may add agent-native skill directives when skills are supplied. "
        + "Model names written in this text are not launch settings; pass model separately to select one.";

    public const string SkillsDescription =
        "Optional Codex-format skill names. GitHub Copilot and Grok Build translate them to agent-native prompt directives. "
        + "Cursor and Codex currently do not translate this field; explicit skill invocation must be included in the worker prompt. "
        + "Antigravity and Jules reject a non-empty skills list before launch.";

    public const string AutoApproveDescription =
        "When true (default), allow the selected CLI to make its normal workspace changes without interactive approval. "
        + "When false, omit auto-approval flags for GitHub Copilot, Grok Build, and Cursor; those CLIs may still refuse an operation or wait for permission according to their settings. "
        + "Codex uses a read-only sandbox with approval_policy=never when false, so approval questions are not shown. "
        + "Jules rejects false. Antigravity passes its skip-permissions flag only when this is true and omits that flag when false.";

    public const string ModelDescription =
        "Optional agent-native model id. When omitted, empty, or whitespace, the Facade does not pass a model argument and does not choose, rename, or fall back to another model. "
        + "When set without reasoning_effort and fast, the value is forwarded unchanged. When either option is set, Cursor replaces it with the one current catalog id for that base, effort, and fast, or fails before launch. It does not synthesize bracket parameters or switch to another model family. "
        + "Model names that appear only inside the worker prompt are not launch settings. "
        + "Line breaks are rejected before launch; other control characters are rejected for a non-blank model value. Blank values retain the existing omitted-model behavior. "
        + "Pass the same value again on an exact retry. Continuing a session does not inherit a previous model. "
        + "Antigravity forwards a non-blank value unchanged and omits the argument when model is omitted. Jules rejects an explicit model.";

    public const string ReasoningEffortDescription =
        "Optional provider-native reasoning effort token, separate from the worker prompt. Omit it to preserve the CLI default. "
        + "GitHub Copilot accepts none, minimal, low, medium, high, xhigh, or max; Grok Build accepts its CLI canonical or model-specific effort tokens; Cursor accepts only values supported by the selected model. "
        + "Cursor requires model. Copilot values are none, minimal, low, medium, high, xhigh, or max; Grok Build may accept model-specific tokens. Unsupported values or model combinations must fail rather than silently change effort. "
        + "Specify it again when continuing a session or retrying the exact request. "
        + "Antigravity forwards the token as its effort setting. Jules rejects reasoning_effort.";

    public const string FastDescription =
        "Optional explicit fast tier. Omit to preserve the CLI's existing behavior; true requests fast; false explicitly requests the provider's default/non-fast tier. "
        + "Cursor and Codex support this independent option. GitHub Copilot and Grok Build reject either explicit value because their CLIs expose no independent fast switch. "
        + "Cursor requires model. A fast model id may still be selected through model alone. Do not infer fast from model text or substitute another model. Specify the same value on an exact retry. "
        + "Antigravity and Jules reject either explicit value.";

    public const string RunModeDescription =
        "Optional execution mode. Omit it for the existing normal run. "
        + "The only accepted value is plan. Grok Build and Antigravity run their native plan mode and stop before implementation. "
        + "Other agents reject plan before launch. Do not infer plan from the worker prompt. plan is independent of auto_approve. "
        + "A Grok Build plan result sets outputKind to plan and includes sessionId and planPath. The workspace file at planPath is the caller-facing published plan artifact. Each successful revision of the same session overwrites it. The next revision reads the Grok session plan, not direct edits of that workspace file. "
        + "An Antigravity plan result sets outputKind to plan and returns the CLI final response as outputText. It does not include planPath. "
        + "Specify the same value on an exact retry. Omitting run_mode keeps the existing request fingerprint.";
}
