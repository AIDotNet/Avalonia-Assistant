using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Markup.Xaml;
using AvaloniaAssistant.UI.ViewModels;
using ArcTextarea = TKCode.Arc.Textarea;

namespace AvaloniaAssistant.UI.Views;

/// <summary>
/// 长文本卡片的全文。聊天里只露几行预览，点开这里才看到全部，发送前也可以改。
/// </summary>
public partial class PastedTextPreviewDialog : Window
{
    private PastedTextCardViewModel? _card;

    public PastedTextPreviewDialog()
    {
        AvaloniaXamlLoader.Load(this);
    }

    public static async Task ShowAsync(Visual anchor, PastedTextCardViewModel card, bool edit)
    {
        if (TopLevel.GetTopLevel(anchor) is not Window owner)
        {
            return;
        }

        var dialog = new PastedTextPreviewDialog();
        dialog.Apply(card, edit);

        var origin = owner.PointToScreen(new Point(0, 0));
        dialog.WindowStartupLocation = WindowStartupLocation.Manual;
        dialog.Position = origin;
        dialog.Width = owner.ClientSize.Width;
        dialog.Height = owner.ClientSize.Height;

        await dialog.ShowDialog(owner);
    }

    private void Apply(PastedTextCardViewModel card, bool edit)
    {
        _card = card;

        if (this.FindControl<TextBlock>("TitleText") is { } title)
        {
            title.Text = card.Title;
        }

        if (this.FindControl<TextBlock>("StatsText") is { } stats)
        {
            stats.Text = card.Stats;
        }

        if (this.FindControl<SelectableTextBlock>("ContentText") is { } content)
        {
            content.Text = card.Source.Text;
        }

        if (this.FindControl<ArcTextarea>("Editor") is { } editor)
        {
            editor.Text = card.Source.Text;
        }

        if (this.FindControl<TextBlock>("HintText") is { } hint)
        {
            hint.Text = card.CanEdit
                ? "聊天里只显示卡片。发送时这段全文会交给模型。"
                : "这是已经发出的粘贴内容。";
        }

        if (this.FindControl<Button>("EditButton") is { } editButton)
        {
            editButton.IsVisible = card.CanEdit && !edit;
        }

        if (edit && card.CanEdit)
        {
            ShowEditor();
        }
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            Close();
            return;
        }

        base.OnKeyDown(e);
    }

    private void OnCloseClick(object? sender, RoutedEventArgs e) => Close();

    private void OnEditClick(object? sender, RoutedEventArgs e) => ShowEditor();

    private void ShowEditor()
    {
        if (this.FindControl<ScrollViewer>("ReadPane") is { } read)
        {
            read.IsVisible = false;
        }

        if (this.FindControl<ArcTextarea>("Editor") is { } editor)
        {
            editor.IsVisible = true;
            editor.Focus();
        }

        if (this.FindControl<Button>("EditButton") is { } editButton)
        {
            editButton.IsVisible = false;
        }

        if (this.FindControl<Button>("SaveButton") is { } save)
        {
            save.IsVisible = true;
        }
    }

    private void OnSaveClick(object? sender, RoutedEventArgs e)
    {
        if (_card is null || this.FindControl<ArcTextarea>("Editor") is not { } editor)
        {
            return;
        }

        var updated = editor.Text ?? string.Empty;
        if (string.IsNullOrWhiteSpace(updated))
        {
            if (this.FindControl<TextBlock>("HintText") is { } hint)
            {
                hint.Text = "内容不能是空的。要丢掉这段，关掉窗口后点卡片上的 ×。";
            }

            return;
        }

        _card.UpdateText(updated);
        Close();
    }
}
