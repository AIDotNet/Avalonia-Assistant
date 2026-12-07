using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using AvaloniaAssistant.UI.ViewModels;
using AvaloniaAssistant.UI.Views;

namespace AvaloniaAssistant.UI.Controls;

/// <summary>
/// 长文本粘贴的卡片。短预览固定在框里，点一下才打开全文。
/// </summary>
public partial class PastedTextCard : UserControl
{
    public PastedTextCard()
    {
        AvaloniaXamlLoader.Load(this);
    }

    private PastedTextCardViewModel? Card => DataContext as PastedTextCardViewModel;

    private void OnPreviewClick(object? sender, RoutedEventArgs e)
    {
        if (Card is not { } card)
        {
            return;
        }

        e.Handled = true;
        _ = PastedTextPreviewDialog.ShowAsync(this, card, edit: false);
    }

    private void OnEditClick(object? sender, RoutedEventArgs e)
    {
        if (Card is not { CanEdit: true } card)
        {
            return;
        }

        e.Handled = true;
        _ = PastedTextPreviewDialog.ShowAsync(this, card, edit: true);
    }
}
