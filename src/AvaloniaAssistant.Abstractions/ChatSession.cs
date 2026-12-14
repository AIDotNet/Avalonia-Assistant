using System.Text.Json.Serialization;

namespace AvaloniaAssistant.Abstractions;

public enum ChatEntryKind
{
    User,
    Assistant,
    Notice,
}

public sealed class ChatSession
{
    public string Id { get; set; } = Guid.NewGuid().ToString("n");

    public string Title { get; set; } = "新任务";

    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.Now;

    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.Now;

    public string? WorkspacePath { get; set; }

    public string Mode { get; set; } = "office";

    /// <summary>
    /// 置顶。常用任务不该被新任务一路挤到看不见的地方。
    /// 只影响侧栏排序，不改 <see cref="UpdatedAt"/>。
    /// </summary>
    public bool Pinned { get; set; }

    /// <summary>
    /// 上次读到哪儿：0 是顶部，1 是底部，负数表示没记录过。
    /// 存比例而不是像素：换窗口宽度、换字号都会改变总高度，像素值一换就偏。
    /// 旧存档没有这个字段，读出来是 -1，仍然按原来的「打开就到底部」处理。
    /// </summary>
    public double ReadingRatio { get; set; } = -1;

    public List<ChatEntry> Entries { get; set; } = [];

    /// <summary>
    /// 这条任务累计改动过的文件，按首次出现顺序。界面右侧的产物面板直接读它。
    /// 从 <see cref="Entries"/> 里各轮的产物合并去重：同一个文件改两次只留一条，取最后的 diff。
    /// </summary>
    [JsonIgnore]
    public IReadOnlyList<FileChangeRecord> Artifacts
    {
        get
        {
            var merged = new List<FileChangeRecord>();
            var index = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

            foreach (var entry in Entries)
            {
                foreach (var change in entry.Artifacts ?? [])
                {
                    if (index.TryGetValue(change.FullPath, out var existing))
                    {
                        // 同一文件改了几次，只留最新那条：用户关心的是它现在变成什么样
                        merged[existing] = change;
                        continue;
                    }

                    index[change.FullPath] = merged.Count;
                    merged.Add(change);
                }
            }

            return merged;
        }
    }
}

public sealed class ChatEntry
{
    public string Id { get; set; } = Guid.NewGuid().ToString("n");

    public ChatEntryKind Kind { get; set; }

    public string Text { get; set; } = string.Empty;

    public string? Reasoning { get; set; }

    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.Now;

    public List<ToolCallRecord> ToolCalls { get; set; } = [];

    /// <summary>这一轮用户 @ 引用进来的文件。内容留快照，重试或第二天接着聊都是同一份上下文。</summary>
    public List<ChatAttachment> Attachments { get; set; } = [];

    /// <summary>这一轮用户粘贴进来的图片。</summary>
    public List<ChatImage> Images { get; set; } = [];

    /// <summary>
    /// 收成卡片的长文本。气泡里不铺全文，点开才预览；发给模型时再展开。
    /// 旧存档没有这个字段，读出来按空列表处理。
    /// </summary>
    public List<PastedText> Pastes { get; set; } = [];

    public string? Error { get; set; }

    /// <summary>这一轮是用户自己按停的，不是出错。存档里要分开，重新打开不能画成红色故障。</summary>
    public bool Stopped { get; set; }

    public string? Model { get; set; }

    public long InputTokens { get; set; }

    public long OutputTokens { get; set; }

    /// <summary>
    /// 这一轮改动了哪些文件。工具调用是过程，这个才是结果——
    /// 用户要确认的是「改了哪几个文件、变成什么样」，不是模型调了几次工具。
    /// </summary>
    public List<FileChangeRecord> Artifacts { get; set; } = [];

    /// <summary>
    /// 这一轮的执行计划。模型用 <c>update_plan</c> 工具维护，可能更新多次：
    /// 先列出来，做到哪步就标到哪步。多步任务里，用户最想先知道「它打算怎么干」。
    /// </summary>
    public List<PlanStep> Plan { get; set; } = [];
}

public enum PlanStepStatus
{
    Pending,
    InProgress,
    Done,
}

/// <summary>计划里的一步。只存文本和状态，不存耗时——用户要的是进度，不是甘特图。</summary>
public sealed class PlanStep
{
    public string Text { get; set; } = string.Empty;

    public PlanStepStatus Status { get; set; }
}

public enum FileChangeKind
{
    Created,
    Modified,
    Deleted,
}

/// <summary>
/// 一次任务里被改动的文件。diff 是行级的统一格式，只留够看清改了什么的那部分。
/// </summary>
public sealed class FileChangeRecord
{
    public string Id { get; set; } = Guid.NewGuid().ToString("n");

    /// <summary>展示用路径。落在工作区内时是相对路径，越界时退回完整路径。</summary>
    public string Path { get; set; } = string.Empty;

    /// <summary>绝对路径，用来打开文件和在资源管理器中定位。</summary>
    public string FullPath { get; set; } = string.Empty;

    public FileChangeKind Kind { get; set; }

    /// <summary>行级 diff。文件太大、二进制或读不出来时为空，界面只显示增删行数。</summary>
    public string? Diff { get; set; }

    public int AddedLines { get; set; }

    public int RemovedLines { get; set; }

    /// <summary>写完之后的大小。删掉的文件记 0。</summary>
    public long Size { get; set; }

    public DateTimeOffset ChangedAt { get; set; } = DateTimeOffset.Now;

    /// <summary>产生这次改动的工具名，点开能看到是 write_file 还是 edit 干的。</summary>
    public string Tool { get; set; } = string.Empty;

    [JsonIgnore]
    public string KindText => Kind switch
    {
        FileChangeKind.Created => "新建",
        FileChangeKind.Deleted => "删除",
        _ => "修改",
    };

    /// <summary>行数那块小字：只写确实发生过的，0 不占位。</summary>
    [JsonIgnore]
    public string ChangeText
    {
        get
        {
            var parts = new List<string>(2);
            if (AddedLines > 0)
            {
                parts.Add($"+{AddedLines}");
            }

            if (RemovedLines > 0)
            {
                parts.Add($"-{RemovedLines}");
            }

            return parts.Count == 0 ? KindText : string.Join(" ", parts);
        }
    }

    [JsonIgnore]
    public bool HasDiff => !string.IsNullOrWhiteSpace(Diff);

    [JsonIgnore]
    public string FileName => System.IO.Path.GetFileName(Path);

    /// <summary>文件名之外的那一段，悬停时给完整路径。</summary>
    [JsonIgnore]
    public string Folder => System.IO.Path.GetDirectoryName(Path) ?? string.Empty;

    [JsonIgnore]
    public string SizeText => Size switch
    {
        >= 1024 * 1024 => $"{Size / 1024.0 / 1024.0:0.#} MB",
        >= 1024 => $"{Size / 1024.0:0.#} KB",
        > 0 => $"{Size} B",
        _ => string.Empty,
    };
}

/// <summary>
/// 一轮提问里引用的一份文件。只带模型真正需要的东西：
/// 展示用路径、正文快照、以及读取时有没有被截断。
/// </summary>
public sealed class ChatAttachment
{
    public string Id { get; set; } = string.Empty;

    public string Name { get; set; } = string.Empty;

    /// <summary>展示与引用用的相对路径。</summary>
    public string? Path { get; set; }

    /// <summary>
    /// 绝对路径。界面上「在资源管理器中显示」要用它；
    /// 旧存档没有这个字段，读出来为空时退回 <see cref="Path"/>。
    /// </summary>
    public string? FullPath { get; set; }

    /// <summary>文件从哪来，目前只有 <c>workspace</c>。</summary>
    public string Source { get; set; } = "workspace";

    public string Kind { get; set; } = "FILE";

    public long Size { get; set; }

    /// <summary>正文快照，限长在读取时已经裁过；二进制文件为 null。</summary>
    public string? Text { get; set; }

    /// <summary>读取失败的原因。有值时正文为空，模型会看到「这个文件没读到」而不是一片空白。</summary>
    public string? Error { get; set; }

    public int LineCount { get; set; }

    /// <summary>是否只读了一部分（行数或字数到达上限）。</summary>
    public bool Truncated { get; set; }

    public bool HasText => !string.IsNullOrEmpty(Text);

    public string DisplayPath => string.IsNullOrWhiteSpace(Path) ? Name : Path!;

    /// <summary>文件大小，给气泡里那枚引用标签用。</summary>
    [JsonIgnore]
    public string DisplaySize => Size switch
    {
        >= 1024 * 1024 => $"{Size / 1024.0 / 1024.0:0.#} MB",
        >= 1024 => $"{Size / 1024.0:0.#} KB",
        > 0 => $"{Size} B",
        _ => string.Empty,
    };

    /// <summary>
    /// 引用标签下面那行小字：多大、读了多少行、有没有被截断或读失败。
    /// 以前只显示文件名，用户以为模型看完了整份日志。
    /// </summary>
    [JsonIgnore]
    public string Caption
    {
        get
        {
            var parts = new List<string>(4);
            if (DisplaySize.Length > 0)
            {
                parts.Add(DisplaySize);
            }

            if (LineCount > 0)
            {
                parts.Add($"{LineCount} 行");
            }

            if (!string.IsNullOrWhiteSpace(Error))
            {
                parts.Add("读取失败");
            }
            else if (!HasText)
            {
                parts.Add("无正文");
            }
            else if (Truncated)
            {
                parts.Add("已截断");
            }

            return string.Join(" · ", parts);
        }
    }

    /// <summary>悬停提示：完整路径 + 失败原因 / 截断说明。</summary>
    [JsonIgnore]
    public string Detail
    {
        get
        {
            var path = FullPath ?? DisplayPath;
            if (!string.IsNullOrWhiteSpace(Error))
            {
                return $"{path}{Environment.NewLine}{Error}";
            }

            return Truncated
                ? $"{path}{Environment.NewLine}只读了前 {LineCount} 行，后面的内容没有交给模型。"
                : path;
        }
    }
}

/// <summary>
/// 粘贴进对话的一张图片。二进制落在数据目录的 <c>images/</c> 下，会话只记路径和尺寸——
/// 把 base64 塞进 session.json 会让存档几十倍地涨。
/// </summary>
public sealed class ChatImage
{
    public string Id { get; set; } = string.Empty;

    /// <summary>PNG 文件的绝对路径。</summary>
    public string Path { get; set; } = string.Empty;

    public string MimeType { get; set; } = "image/png";

    public int Width { get; set; }

    public int Height { get; set; }

    /// <summary>粘贴进来时的原始像素宽。落盘前缩过的图，<see cref="Width"/> 是压缩后的尺寸。</summary>
    public int OriginalWidth { get; set; }

    /// <summary>粘贴进来时的原始像素高。</summary>
    public int OriginalHeight { get; set; }

    /// <summary>落盘前缩过。长边超过视觉模型的常用输入上限时才会发生。</summary>
    public bool Compressed { get; set; }

    public long Size { get; set; }

    [JsonIgnore]
    public string DisplaySize => Size >= 1024 * 1024
        ? $"{Size / 1024.0 / 1024.0:0.#} MB"
        : $"{Size / 1024.0:0.#} KB";

    [JsonIgnore]
    public string Caption => $"{Width}×{Height} · {DisplaySize}";

    /// <summary>
    /// 悬停提示：带上原图尺寸和估算 token。视觉模型按分辨率折算 token，
    /// 一张 4K 截图能吃掉上千 token——不说的话，用户以为只是"顺手贴一张"。
    /// </summary>
    [JsonIgnore]
    public string DetailCaption
    {
        get
        {
            var tokens = Math.Max(1, (int)Math.Ceiling((long)Width * Height / 750d));
            var size = Compressed
                ? $"{Width}×{Height}（原图 {OriginalWidth}×{OriginalHeight}，已压缩）"
                : $"{Width}×{Height}";
            return $"{size} · {DisplaySize} · 约 {tokens} token";
        }
    }
}

public sealed class ToolCallRecord
{    public string Id { get; set; } = string.Empty;

    public string Name { get; set; } = string.Empty;

    public string Label { get; set; } = string.Empty;

    public string Arguments { get; set; } = string.Empty;

    public string? Result { get; set; }

    public bool IsError { get; set; }

    /// <summary>这一轮被用户按停时，这个工具还没跑完。和失败分开记：停止不是故障。</summary>
    public bool Aborted { get; set; }

    public long? DurationMs { get; set; }
}

public static class SessionText
{
    public static string BuildTitle(string prompt)
    {
        var line = prompt.ReplaceLineEndings(" ").Trim();
        if (line.Length == 0)
        {
            return "新任务";
        }

        return line.Length <= 22 ? line : line[..22] + "…";
    }

    public static string RelativeTime(DateTimeOffset value)
    {
        var span = DateTimeOffset.Now - value;
        if (span.TotalMinutes < 1)
        {
            return "刚刚";
        }

        if (span.TotalMinutes < 60)
        {
            return $"{(int)span.TotalMinutes} 分钟前";
        }

        if (span.TotalHours < 24 && value.Date == DateTimeOffset.Now.Date)
        {
            return value.ToString("HH:mm");
        }

        if (span.TotalDays < 2)
        {
            return "昨天 " + value.ToString("HH:mm");
        }

        return span.TotalDays < 7
            ? $"{(int)span.TotalDays} 天前"
            : value.ToString("MM月dd日");
    }
}
