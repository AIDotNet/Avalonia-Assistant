namespace AvaloniaAssistant.Abstractions;

public enum AgentStopReason
{
    Completed,
    Aborted,
    Length,
    Error,
}

/// <summary>
/// 运行时向界面推送的流式事件。UI 只认识这一组类型，不认识 pi.net。
/// </summary>
public abstract record AgentStreamEvent
{
    private AgentStreamEvent()
    {
    }

    public sealed record RunStarted(string SessionId, string Model) : AgentStreamEvent;

    public sealed record TextDelta(string Delta) : AgentStreamEvent;

    public sealed record ThinkingDelta(string Delta) : AgentStreamEvent;

    public sealed record ToolStarted(string CallId, string Name, string Label, string Arguments) : AgentStreamEvent;

    public sealed record ToolFinished(
        string CallId,
        string Name,
        string? Result,
        bool IsError,
        long? DurationMs) : AgentStreamEvent;

    /// <summary>
    /// 工具改动了文件。采集必须在 Agent 层做：事件走的是无界通道，
    /// UI 收到「工具开始」时，一个几毫秒就能写完的工具早就结束了，那时再拍快照拍到的是改后的内容。
    /// </summary>
    public sealed record FileChanged(FileChangeRecord Change) : AgentStreamEvent;

    public sealed record RunCompleted(
        AgentStopReason StopReason,
        string? Error,
        long InputTokens,
        long OutputTokens,
        string? Model) : AgentStreamEvent;

    public sealed record RunFailed(string Message) : AgentStreamEvent;
}

/// <summary>
/// 模型菜单里的一项。<see cref="ContextWindow"/> 来自本地模型目录，
/// <see cref="ContextWindowEstimated"/> 为 true 表示目录里没查到、用的是保守值。
/// </summary>
public sealed record ModelOption(
    string Id,
    string Name,
    string ProviderName,
    string Description,
    long ContextWindow = 0,
    bool ContextWindowEstimated = true);

/// <summary>
/// 「测试连接」的结果。成功时带一次往返耗时，失败时带一句人话和可折叠的原文。
/// </summary>
public sealed record ConnectionTestResult(bool Ok, string Title, string Detail, long ElapsedMs)
{
    public string Summary => Ok
        ? $"{Title} · {ElapsedMs} ms"
        : $"{Title}：{Detail}";

    public static ConnectionTestResult Success(string model, long elapsedMs)
        => new(true, $"连上了，{model} 有响应", string.Empty, elapsedMs);

    public static ConnectionTestResult Failure(string title, string detail, long elapsedMs)
        => new(false, title, detail, elapsedMs);
}


public sealed record ToolParameterInfo(
    string Name,
    string Type,
    string Description,
    bool Required);

public sealed record AgentToolInfo(
    string Name,
    string Label,
    string Description,
    string Category,
    bool RequiresApproval,
    IReadOnlyList<ToolParameterInfo> Parameters)
{
    /// <summary>会改变本机状态（写文件、执行命令、改系统设置）。只读模式下统一拦截。</summary>
    public bool IsMutating { get; init; }
}

public sealed record HistoryTurn(string Role, string Text)
{
    public static HistoryTurn User(string text) => new("user", text);

    public static HistoryTurn Assistant(string text) => new("assistant", text);
}

/// <summary>
/// 用户按下发送时交给对话线的东西：输入框里的原文，加上这一轮 @ 引用进来的文件、
/// 粘贴的图片，以及收成卡片的长文本。
/// 原文照原样显示在气泡里；长文本只显示卡片，正文只喂给模型。
/// </summary>
public sealed record PromptRequest(
    string Text,
    IReadOnlyList<ChatAttachment> Attachments,
    IReadOnlyList<ChatImage>? Images = null,
    IReadOnlyList<PastedText>? Pastes = null)
{
    public static PromptRequest Plain(string text) => new(text, []);

    public bool HasImages => Images is { Count: > 0 };

    public bool HasPastes => Pastes is { Count: > 0 };
}

/// <summary>
/// 一次 agent 运行的输入。运行时无状态：历史由调用方携带。
/// <c>ModelProfileId</c> 非空时（定时任务）本轮用指定模型配置，不改动全局设置。
/// </summary>
public sealed record AgentRunRequest(    string SessionId,
    string Prompt,
    IReadOnlyList<HistoryTurn> History,
    string Mode,
    PermissionMode Permission,
    string? WorkspacePath,
    IToolApprovalGate? ApprovalGate,
    IReadOnlyList<ChatImage>? Images = null,
    string? ModelProfileId = null);

public sealed record ToolApprovalRequest(
    string SessionId,
    string ToolName,
    string Label,
    string Arguments,
    string Reason,
    PermissionMode Permission);
