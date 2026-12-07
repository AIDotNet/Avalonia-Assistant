using AvaloniaAssistant.Abstractions;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AvaloniaAssistant.UI.ViewModels;

/// <summary>
/// 输入框或气泡里的一张长文本卡片。全文在 <see cref="Source"/> 里，
/// 界面只绑预览；点开才看全部，发送前可以改、可以撤。
/// </summary>
public sealed partial class PastedTextCardViewModel : ObservableObject
{
    private readonly Action<PastedTextCardViewModel>? _remove;

    public PastedTextCardViewModel(PastedText source, Action<PastedTextCardViewModel>? remove = null)
    {
        Source = source;
        _remove = remove;
    }

    public PastedText Source { get; }

    public string Preview => PastedTextPolicy.BuildPreview(Source.Text);

    public string Title => PastedTextPolicy.BuildTitle(Source.Text);

    public string Stats => PastedTextPolicy.FormatStats(Source.Text);

    public string Tooltip => $"{Stats} · 点击预览全文";

    /// <summary>还在输入框里、没发出去。发出去的卡片只能看，不能改也不能撤。</summary>
    public bool CanRemove => _remove is not null;

    public bool CanEdit => CanRemove;

    public void UpdateText(string text)
    {
        Source.Text = text;
        OnPropertyChanged(nameof(Preview));
        OnPropertyChanged(nameof(Title));
        OnPropertyChanged(nameof(Stats));
        OnPropertyChanged(nameof(Tooltip));
    }

    [RelayCommand]
    private void Remove() => _remove?.Invoke(this);
}
