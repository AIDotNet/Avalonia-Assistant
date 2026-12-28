namespace AvaloniaAssistant.Abstractions;

/// <summary>
/// 一次粘贴进来的长文本。正文只在预览和发给模型时展开，
/// 输入框和气泡里只放一张卡片，避免几千字把框画破。
/// </summary>
public sealed class PastedText
{
    public string Id { get; set; } = Guid.NewGuid().ToString("n")[..12];

    public string Text { get; set; } = string.Empty;
}

/// <summary>
/// 粘贴多长才收成卡片。短的仍进输入框，用户能接着改；
/// 超过输入框大约能完整看见的篇幅，就不再整段铺开。
/// </summary>
public static class PastedTextPolicy
{
    /// <summary>超过这么多字就收成卡片。大约是输入框里 8 行中文。</summary>
    public const int MaxInlineCharacters = 360;

    /// <summary>超过这么多行就收成卡片，哪怕字数还没到上限。</summary>
    public const int MaxInlineLines = 8;

    public const int PreviewLines = 5;

    public const int PreviewCharacters = 120;

    /// <summary>
    /// 卡片里最多留下这么多字。再长的粘贴（整本日志、误贴的导出文件）
    /// 会把会话存档和预览窗口拖垮，末尾会注明被裁掉了。
    /// </summary>
    public const int MaxStoredCharacters = 200_000;

    public static string TrimForStorage(string text)
    {
        if (text.Length <= MaxStoredCharacters)
        {
            return text;
        }

        var cut = MaxStoredCharacters;
        if (cut > 0 && char.IsHighSurrogate(text[cut - 1]))
        {
            cut--;
        }

        return text[..cut] + "\n（后面的内容太长，没有收进卡片）";
    }

    public static bool ShouldCollapse(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return false;
        }

        if (text.Length > MaxInlineCharacters)
        {
            return true;
        }

        var normalized = text.ReplaceLineEndings("\n");
        var lines = 1;
        foreach (var ch in normalized)
        {
            if (ch != '\n')
            {
                continue;
            }

            lines++;
            if (lines > MaxInlineLines)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// 一次文本变化里如果只多出一段超长插入（粘贴、语音转写），把它拆出来。
    /// <paramref name="restored"/> 是去掉这段之后输入框里该留下的字。
    /// </summary>
    public static bool TryGetCollapsedInsertion(
        string? before,
        string? after,
        out string inserted,
        out string restored)
    {
        inserted = string.Empty;
        var previous = before ?? string.Empty;
        var current = after ?? string.Empty;
        restored = current;

        if (current.Length <= previous.Length)
        {
            return false;
        }

        var prefix = 0;
        var prefixLimit = previous.Length;
        while (prefix < prefixLimit && previous[prefix] == current[prefix])
        {
            prefix++;
        }

        var suffix = 0;
        var suffixLimit = previous.Length - prefix;
        while (suffix < suffixLimit
               && previous[previous.Length - 1 - suffix] == current[current.Length - 1 - suffix])
        {
            suffix++;
        }

        var addedLength = current.Length - prefix - suffix;
        if (addedLength <= 0)
        {
            return false;
        }

        inserted = current.Substring(prefix, addedLength);
        if (!ShouldCollapse(inserted))
        {
            return false;
        }

        restored = string.Concat(current.AsSpan(0, prefix), current.AsSpan(current.Length - suffix));
        return true;
    }

    public static string BuildPreview(string? text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        var normalized = text.ReplaceLineEndings("\n").Trim();
        if (normalized.Length == 0)
        {
            return string.Empty;
        }

        var lines = normalized.Split('\n');
        var take = Math.Min(lines.Length, PreviewLines);
        var budget = PreviewCharacters;
        var parts = new List<string>(take);
        for (var i = 0; i < take && budget > 0; i++)
        {
            var line = lines[i].TrimEnd();
            if (line.Length > budget)
            {
                line = line[..budget];
            }

            parts.Add(line);
            budget -= line.Length;
        }

        var preview = string.Join('\n', parts).TrimEnd();
        var more = lines.Length > take || normalized.Length > preview.Length;
        if (more && !preview.EndsWith('…'))
        {
            preview += "…";
        }

        return preview;
    }

    public static string BuildTitle(string? text)
    {
        var normalized = (text ?? string.Empty).ReplaceLineEndings("\n");
        foreach (var line in normalized.Split('\n'))
        {
            var trimmed = line.Trim();
            if (trimmed.Length == 0)
            {
                continue;
            }

            return trimmed.Length <= 28 ? trimmed : trimmed[..28] + "…";
        }

        return "粘贴的文本";
    }

    public static string FormatStats(string? text)
    {
        var value = text ?? string.Empty;
        if (value.Length == 0)
        {
            return "0 行 · 0 字";
        }

        var lines = 1;
        foreach (var ch in value.ReplaceLineEndings("\n"))
        {
            if (ch == '\n')
            {
                lines++;
            }
        }

        return $"{lines} 行 · {value.Length} 字";
    }
}
