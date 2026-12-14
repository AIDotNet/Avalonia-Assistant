using AvaloniaAssistant.Abstractions;

namespace AvaloniaAssistant.UI.ViewModels;

/// <summary>
/// 离开对话页时留下来的输入。长文本卡片和输入框里的字分开记，
/// 回来时卡片还是卡片，不会重新铺进输入框。
/// </summary>
public sealed record ComposerDraft(string? Text, IReadOnlyList<PastedText> Pastes)
{
    public bool HasContent => !string.IsNullOrWhiteSpace(Text) || Pastes.Count > 0;
}
