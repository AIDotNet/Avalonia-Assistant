using System.Text;

namespace AvaloniaAssistant.Abstractions;

/// <summary>
/// 把一个会话导出成 Markdown。纯函数，不碰磁盘、不依赖 Avalonia，方便单测。
/// 只带能看懂的部分：提问、回复、工具做过什么、哪里失败了；
/// 不导推理过程（那是模型的草稿，不是结论）。
/// </summary>
public static class SessionExport
{
    public static string ToMarkdown(ChatSession session)
    {
        var builder = new StringBuilder();
        var turns = session.Entries.Count(entry => entry.Kind == ChatEntryKind.User);

        builder.AppendLine($"# {session.Title}");
        builder.AppendLine();
        builder.AppendLine($"> {session.CreatedAt.LocalDateTime:yyyy-MM-dd HH:mm} · {turns} 轮 · 导出 {DateTimeOffset.Now.LocalDateTime:yyyy-MM-dd HH:mm}");
        if (!string.IsNullOrWhiteSpace(session.WorkspacePath))
        {
            builder.AppendLine($"> 工作区：`{session.WorkspacePath}`");
        }

        builder.AppendLine();

        foreach (var entry in session.Entries)
        {
            switch (entry.Kind)
            {
                case ChatEntryKind.User:
                    builder.AppendLine("## 你");
                    builder.AppendLine();
                    if (!string.IsNullOrWhiteSpace(entry.Text))
                    {
                        builder.AppendLine(entry.Text);
                        builder.AppendLine();
                    }

                    if (entry.Pastes is { Count: > 0 })
                    {
                        foreach (var paste in entry.Pastes)
                        {
                            builder.AppendLine("粘贴的文本：");
                            builder.AppendLine();
                            builder.AppendLine(paste.Text);
                            builder.AppendLine();
                        }
                    }

                    if (entry.Attachments.Count > 0)
                    {
                        builder.AppendLine("引用：" + string.Join("、", entry.Attachments.Select(item => item.Name)));
                        builder.AppendLine();
                    }

                    break;

                case ChatEntryKind.Assistant:
                    var model = string.IsNullOrWhiteSpace(entry.Model) ? string.Empty : $"（{entry.Model}）";
                    builder.AppendLine($"## 助手{model}");
                    builder.AppendLine();
                    builder.AppendLine(string.IsNullOrWhiteSpace(entry.Text) ? "（没有正文）" : entry.Text);
                    builder.AppendLine();

                    if (entry.Plan is { Count: > 0 })
                    {
                        builder.AppendLine("计划：");
                        builder.AppendLine(PlanText.Format(entry.Plan));
                        builder.AppendLine();
                    }

                    if (entry.ToolCalls.Count > 0)
                    {
                        builder.AppendLine("工具调用：");
                        foreach (var tool in entry.ToolCalls)
                        {
                            var status = tool.IsError ? "失败" : tool.Aborted ? "已中断" : "完成";
                            var duration = tool.DurationMs is { } ms ? $" · {ms} ms" : string.Empty;
                            builder.AppendLine($"- {tool.Label}：{ToolTarget(tool.Arguments)}（{status}{duration}）");
                        }

                        builder.AppendLine();
                    }

                    // 产物是这次任务的交付物。导出就是为了留档，漏了它等于导出个过程记录。
                    if (entry.Artifacts is { Count: > 0 })
                    {
                        builder.AppendLine("产物：");
                        foreach (var artifact in entry.Artifacts)
                        {
                            var stat = new List<string>(2);
                            if (artifact.AddedLines > 0)
                            {
                                stat.Add($"+{artifact.AddedLines}");
                            }

                            if (artifact.RemovedLines > 0)
                            {
                                stat.Add($"-{artifact.RemovedLines}");
                            }

                            var lines = stat.Count > 0 ? "，" + string.Join(" ", stat) : string.Empty;
                            builder.AppendLine($"- `{artifact.Path}`（{artifact.KindText}{lines}）");
                        }

                        builder.AppendLine();
                    }

                    if (!string.IsNullOrWhiteSpace(entry.Error))
                    {
                        builder.AppendLine("> 这一轮出错了：" + FirstLine(entry.Error));
                        builder.AppendLine();
                    }
                    else if (entry.Stopped)
                    {
                        builder.AppendLine("> 这一轮被你按停。");
                        builder.AppendLine();
                    }

                    break;

                case ChatEntryKind.Notice:
                    builder.AppendLine($"> {entry.Text}");
                    builder.AppendLine();
                    break;
            }
        }

        return builder.ToString().TrimEnd() + Environment.NewLine;
    }

    /// <summary>文件名里不能出现的字符换掉，标题本身可以原样留在正文第一行。</summary>
    public static string SuggestFileName(string title)
    {
        var name = string.IsNullOrWhiteSpace(title) ? "会话" : title.Trim();
        foreach (var invalid in Path.GetInvalidFileNameChars())
        {
            name = name.Replace(invalid, '-');
        }

        name = name.ReplaceLineEndings(" ").Trim();
        if (name.Length > 60)
        {
            name = name[..60];
        }

        return name.Length == 0 ? "会话" : name;
    }

    private static string ToolTarget(string arguments)
    {
        var line = FirstLine(arguments);
        return line.Length > 120 ? line[..120] + "…" : line;
    }

    private static string FirstLine(string text)
    {
        var line = text.ReplaceLineEndings(" ").Trim();
        return line.Length > 200 ? line[..200] + "…" : line;
    }
}
