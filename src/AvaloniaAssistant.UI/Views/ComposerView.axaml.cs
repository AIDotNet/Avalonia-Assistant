using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Markup.Xaml;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using AvaloniaAssistant.Abstractions;
using AvaloniaAssistant.UI.ViewModels;
using ArcGlyph = TKCode.Arc.ArcGlyph;
using ArcIcons = TKCode.Arc.ArcIcons;

namespace AvaloniaAssistant.UI.Views;

public partial class ComposerView : UserControl
{
    public ComposerView()
    {
        AvaloniaXamlLoader.Load(this);
        AddHandler(KeyDownEvent, OnInputKeyDown, RoutingStrategies.Tunnel);

        if (this.FindControl<TextBox>("Input") is { } input)
        {
            // 右键「粘贴」不走按键。先在隧道里拦住，别让原文进输入框。
            input.AddHandler(
                TextBox.PastingFromClipboardEvent,
                OnPastingFromClipboard,
                RoutingStrategies.Tunnel | RoutingStrategies.Bubble);
        }

        AttachedToVisualTree += (_, _) =>
        {
            Dispatcher.UIThread.Post(
                () => this.FindControl<Control>("Input")?.Focus(),
                DispatcherPriority.Input);
        };
    }

    private static bool IsPasteGesture(KeyEventArgs e)
    {
        if (e.Key == Key.V && e.KeyModifiers.HasFlag(KeyModifiers.Control))
        {
            return true;
        }

        return e.Key == Key.Insert && e.KeyModifiers.HasFlag(KeyModifiers.Shift);
    }

    private void OnPastingFromClipboard(object? sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (ViewModel is { } viewModel)
        {
            _ = HandlePasteAsync(viewModel);
        }
    }

    /// <summary>
    /// 一次粘贴：图片仍进待发送列表；短文本写到光标处；超长文本只做卡片，不进输入框。
    /// </summary>
    private async Task HandlePasteAsync(ComposerViewModel viewModel)
    {
        if (Interlocked.Exchange(ref _pasteBusy, 1) == 1)
        {
            return;
        }

        viewModel.BeginExternalPaste();
        var revertUnwantedText = true;
        try
        {
            var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
            if (clipboard is null)
            {
                return;
            }

            Bitmap? bitmap = null;
            try
            {
                if (await clipboard.TryGetValueAsync(DataFormat.Bitmap) is Bitmap image)
                {
                    bitmap = image;
                }
            }
            catch
            {
                // 剪贴板里不是位图
            }

            string? text = null;
            try
            {
                text = await clipboard.TryGetTextAsync();
            }
            catch
            {
                // 没有文本格式
            }

            if (bitmap is not null && !viewModel.AddImage(bitmap))
            {
                viewModel.NotifyImageError("这张图没能保存到数据目录，检查写入权限或磁盘空间。");
            }

            if (string.IsNullOrEmpty(text))
            {
                return;
            }

            if (PastedTextPolicy.ShouldCollapse(text))
            {
                viewModel.AddPastedText(text);
                return;
            }

            InsertAtCaret(text);
            revertUnwantedText = false;
        }
        finally
        {
            viewModel.EndExternalPaste(revertUnwantedText);
            Interlocked.Exchange(ref _pasteBusy, 0);
        }
    }

    /// <summary>短粘贴按当前选区替换，光标停在插入内容末尾。</summary>
    private void InsertAtCaret(string insertion)
    {
        if (this.FindControl<TextBox>("Input") is not { } input)
        {
            return;
        }

        var current = input.Text ?? string.Empty;
        var start = Math.Clamp(Math.Min(input.SelectionStart, input.SelectionEnd), 0, current.Length);
        var end = Math.Clamp(Math.Max(input.SelectionStart, input.SelectionEnd), 0, current.Length);
        input.Text = string.Concat(current.AsSpan(0, start), insertion, current.AsSpan(end));
        var caret = start + insertion.Length;
        input.CaretIndex = Math.Clamp(caret, 0, input.Text?.Length ?? 0);
        input.SelectionStart = input.CaretIndex;
        input.SelectionEnd = input.CaretIndex;
    }

    private int _pasteBusy;

    private ComposerViewModel? ViewModel => DataContext as ComposerViewModel;

    protected override void OnDataContextChanged(EventArgs e)
    {
        if (oldViewModel is not null)
        {
            oldViewModel.FocusRequested -= OnFocusRequested;
        }

        oldViewModel = ViewModel;
        if (oldViewModel is not null)
        {
            oldViewModel.FocusRequested += OnFocusRequested;

            // 引用失效的确认：Composer 不认识窗口，弹窗在这里接
            oldViewModel.ConfirmAsync = (title, message, confirmLabel, cancelLabel) =>
                ConfirmDialog.ShowAsync(this, title, message, confirmLabel, cancelLabel);
        }

        base.OnDataContextChanged(e);
    }

    private ComposerViewModel? oldViewModel;

    private void OnFocusRequested(object? sender, EventArgs e)
    {
        Avalonia.Threading.Dispatcher.UIThread.Post(() => this.FindControl<Control>("Input")?.Focus(), DispatcherPriority.Input);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        if (oldViewModel is not null)
        {
            oldViewModel.FocusRequested -= OnFocusRequested;
            oldViewModel = null;
        }

        ViewModel?.CancelRecording();
        base.OnDetachedFromVisualTree(e);
    }

    private void OnInputKeyDown(object? sender, KeyEventArgs e)
    {
        var viewModel = ViewModel;
        if (viewModel is null)
        {
            return;
        }

        // 录音中按 Esc：放弃这段录音，别让它继续占着麦克风
        if (e.Key == Key.Escape && viewModel.IsRecording)
        {
            viewModel.CancelRecording();
            e.Handled = true;
            return;
        }

        // 粘贴在这里接管。长文本若先落到 Textarea 里，绑定回写会把原文留在输入框，
        // 卡片和正文就会同时出现。Handled 挡住控件自己的粘贴，再按剪贴板内容决定去向。
        if (IsPasteGesture(e))
        {
            e.Handled = true;
            _ = HandlePasteAsync(viewModel);
            return;
        }

        // 输入法还在组词时（拼音没上屏），回车是给候选词用的，不能拿来发送，
        // 否则打一句中文、按回车选词的那一下就把半句话发出去了。
        var composing = IsComposing();

        // @ 浮层开着的时候，上下键和 Enter 归浮层：先选资料，再把光标交回输入框，
        // 别让用户按 Enter 想选一条却把半截问题发出去了。
        if (viewModel.ShowMention)
        {
            if (viewModel.HasMentionItems)
            {
                switch (e.Key)
                {
                    case Key.Down when !composing:
                        viewModel.MoveMention(1);
                        e.Handled = true;
                        return;

                    case Key.Up when !composing:
                        viewModel.MoveMention(-1);
                        e.Handled = true;
                        return;

                    case Key.Enter when !composing && !e.KeyModifiers.HasFlag(KeyModifiers.Shift):
                        viewModel.AcceptCurrentMention();
                        e.Handled = true;
                        return;

                    case Key.Escape:
                        viewModel.CloseMentionCommand.Execute(null);
                        e.Handled = true;
                        return;
                }
            }
            else if (e.Key == Key.Escape)
            {
                viewModel.CloseMentionCommand.Execute(null);
                e.Handled = true;
                return;
            }
        }

        if (e.Key != Key.Enter || composing || e.KeyModifiers.HasFlag(KeyModifiers.Shift))
        {
            return;
        }

        e.Handled = true;

        // 录音中按 Enter：先把录音停下来转写。以前这一下被 CanExecute 挡掉，
        // 按键被吃掉、界面一声不响，和第一轮修掉的「生成中按 Enter 没反应」是同一个体感。
        if (viewModel.IsRecording)
        {
            viewModel.ToggleVoiceCommand.Execute(null);
            return;
        }

        // 正在读引用：记下来，读完立刻发。不要静默吞掉。
        if (viewModel.IsSending)
        {
            viewModel.SendAfterReading();
            return;
        }

        // 正在转写：同样不许吞键，转完把那句话发出去
        if (viewModel.IsTranscribing)
        {
            viewModel.SendAfterTranscription();
            return;
        }

        if (viewModel.SendCommand.CanExecute(null))
        {
            viewModel.SendCommand.Execute(null);
        }
    }

    /// <summary>
    /// 输入法是不是正在组词。模板里的 TextPresenter 会把没上屏的拼音放在 PreeditText，
    /// 非空就说明这一下回车属于输入法，不属于我们。
    /// </summary>
    private bool IsComposing()
    {
        foreach (var presenter in this.GetVisualDescendants().OfType<TextPresenter>())
        {
            if (!string.IsNullOrEmpty(presenter.PreeditText))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// 拖放提示层。接事件的地方在 MainWindow：拖放只发给「鼠标命中的最近一个元素」，
    /// 挂在窗口上才不会被输入框内部控件截断，这里只负责把提示画出来。
    /// </summary>
    public void ShowDropHint(string title, string hint)
    {
        if (this.FindControl<Border>("DropOverlay") is not { } overlay)
        {
            return;
        }

        if (this.FindControl<TextBlock>("DropOverlayText") is { } titleBlock)
        {
            titleBlock.Text = title;
        }

        if (this.FindControl<TextBlock>("DropOverlayHint") is { } hintBlock)
        {
            hintBlock.Text = hint;
        }

        overlay.IsVisible = true;
    }

    public void HideDropHint()
    {
        if (this.FindControl<Border>("DropOverlay") is { } overlay)
        {
            overlay.IsVisible = false;
        }
    }

    public bool IsDropHintVisible
        => this.FindControl<Border>("DropOverlay") is { IsVisible: true };

    public string DropHintTitle
        => this.FindControl<TextBlock>("DropOverlayText")?.Text ?? string.Empty;

    /// <summary>开发用：把拖放提示层摆出来截图。</summary>
    public void ShowDropPreview()
        => ShowDropHint("松开即引用这 2 个文件", "和 @ 引用走同一条路，发送时才读正文");

    private void OnModelClick(object? sender, RoutedEventArgs e)
    {
        var viewModel = ViewModel;
        if (viewModel is null || sender is not Control target)
        {
            return;
        }

        // 再点一次收起，别在原地叠第二层
        if (_modelFlyout is { IsOpen: true })
        {
            _modelFlyout.Hide();
            return;
        }

        _modelFlyout?.Hide();
        _modelFlyout = BuildModelFlyout(viewModel);
        FlyoutDismiss.Show(_modelFlyout, target);
    }

    private Flyout? _modelFlyout;

    /// <summary>开发用：真的打开模型浮层并把弹层交出去，供 --screenshot 截真实版式。</summary>
    public Flyout? ShowModelFlyout()
    {
        if (ViewModel is null || this.FindControl<Button>("ModelButton") is not { } target)
        {
            return null;
        }

        _modelFlyout?.Hide();
        _modelFlyout = BuildModelFlyout(ViewModel);
        FlyoutDismiss.Show(_modelFlyout, target);
        return _modelFlyout;
    }

    /// <summary>
    /// 模型浮层。以前用原生 MenuFlyout，只有一串名字：看不到当前选的是哪个，
    /// 也看不到服务商和说明；而侧栏早就因为原生菜单在当前主题量出 0×0 改成了自绘。
    /// 这里统一成同一套自绘浮层。
    /// </summary>
    private Flyout BuildModelFlyout(ComposerViewModel viewModel)
    {
        var list = new StackPanel { Spacing = 1 };

        var groups = viewModel.Models
            .GroupBy(model => string.IsNullOrWhiteSpace(model.ProviderName) ? "模型" : model.ProviderName)
            .ToList();

        if (groups.Count == 0)
        {
            list.Children.Add(new TextBlock
            {
                Text = "还没配模型：去设置里添加一套（地址、Key、模型名），保存后这里就能选。",
                FontSize = 11.5,
                LineHeight = 17,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(9, 8, 9, 9),
                Foreground = ThemeBrush("TextSecondaryBrush", Brushes.Gray),
            });
        }
        else
        {
            foreach (var group in groups)
            {
                list.Children.Add(new TextBlock
                {
                    Text = group.Key,
                    FontSize = 10.5,
                    Margin = new Thickness(9, 8, 9, 3),
                    Foreground = ThemeBrush("TextMutedBrush", Brushes.Gray),
                });

                foreach (var model in group)
                {
                    list.Children.Add(BuildModelRow(viewModel, model));
                }
            }
        }

        var content = new StackPanel
        {
            Spacing = 2,
            Children =
            {
                new TextBlock
                {
                    Text = "模型",
                    FontSize = 12.5,
                    FontWeight = FontWeight.SemiBold,
                    Margin = new Thickness(9, 3, 0, 3),
                    Foreground = ThemeBrush("TextPrimaryBrush", Brushes.Black),
                },
                new ScrollViewer
                {
                    MaxHeight = 340,
                    VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                    HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                    Content = list,
                },
            },
        };

        return new Flyout
        {
            Placement = PlacementMode.TopEdgeAlignedRight,
            Content = new Border
            {
                Width = 330,
                Padding = new Thickness(8, 7, 8, 8),
                CornerRadius = new CornerRadius(14),
                Background = ThemeBrush("SurfaceBrush", Brushes.White),
                BorderBrush = ThemeBrush("BorderStrongBrush", Brushes.Gainsboro),
                BorderThickness = new Thickness(1),
                BoxShadow = ThemeShadow("ComposerShadow"),
                Child = content,
            },
        };
    }

    private Button BuildModelRow(ComposerViewModel viewModel, ModelOption model)
    {
        var isCurrent = string.Equals(model.Id, viewModel.CurrentProfileId, StringComparison.Ordinal);

        var grid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("18,*,Auto"),
            VerticalAlignment = VerticalAlignment.Center,
        };

        grid.Children.Add(new ArcGlyph
        {
            Data = ArcIcons.Check,
            Size = 12,
            IsVisible = isCurrent,
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = ThemeBrush("AccentBrush", Brushes.Black),
        });

        var texts = new StackPanel { Spacing = 1 };
        texts.Children.Add(new TextBlock
        {
            Text = model.Name,
            FontSize = 12.5,
            FontWeight = isCurrent ? FontWeight.SemiBold : FontWeight.Normal,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Foreground = ThemeBrush("TextPrimaryBrush", Brushes.Black),
        });

        // 第二行先说上下文窗口：换模型时最该知道的就是它（决定水位条和压缩时机）
        var detail = string.Join(
            " · ",
            new[]
            {
                model.ContextWindow > 0
                    ? $"{model.ContextWindow / 1000d:0.#}k 上下文{(model.ContextWindowEstimated ? "*" : string.Empty)}"
                    : string.Empty,
                model.Description,
            }.Where(part => !string.IsNullOrWhiteSpace(part)));

        if (detail.Length > 0)
        {
            texts.Children.Add(new TextBlock
            {
                Text = detail,
                FontSize = 10.5,
                TextTrimming = TextTrimming.CharacterEllipsis,
                Foreground = ThemeBrush("TextMutedBrush", Brushes.Gray),
            });
        }

        Grid.SetColumn(texts, 1);
        grid.Children.Add(texts);

        if (isCurrent)
        {
            var tag = new Border
            {
                Background = ThemeBrush("SurfaceMutedBrush", Brushes.Gainsboro),
                CornerRadius = new CornerRadius(5),
                Padding = new Thickness(5, 1),
                VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock
                {
                    Text = "使用中",
                    FontSize = 9.5,
                    Foreground = ThemeBrush("TextMutedBrush", Brushes.Gray),
                },
            };
            Grid.SetColumn(tag, 2);
            grid.Children.Add(tag);
        }

        var button = new Button
        {
            Classes = { "model-row" },
            Content = grid,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            VerticalContentAlignment = VerticalAlignment.Center,
            Padding = new Thickness(9, 6),
            CornerRadius = new CornerRadius(9),
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
        };

        button.Click += async (_, _) =>
        {
            _modelFlyout?.Hide();
            await viewModel.SetModelAsync(model.Id);
        };

        return button;
    }

    private void OnPermissionClick(object? sender, RoutedEventArgs e)
    {
        var viewModel = ViewModel;
        if (viewModel is null || sender is not Control target)
        {
            return;
        }

        // 再点一次收起，和模型胶囊一样：否则会「收起又立刻弹一个一样的」，看着像没反应
        if (_permissionFlyout is { IsOpen: true })
        {
            _permissionFlyout.Hide();
            return;
        }

        _permissionFlyout?.Hide();
        _permissionFlyout = BuildPermissionFlyout(viewModel);
        FlyoutDismiss.Show(_permissionFlyout, target);
    }

    private Flyout? _permissionFlyout;

    /// <summary>开发用：打开工具权限浮层并把弹层交出去，供 --verify-flyout-dismiss 验收收起。</summary>
    public Flyout? ShowPermissionFlyout()
    {
        var target = this.GetVisualDescendants()
            .OfType<Button>()
            .FirstOrDefault(button => button.Classes.Contains("permission-pill"));

        if (ViewModel is null || target is null)
        {
            return null;
        }

        _permissionFlyout?.Hide();
        _permissionFlyout = BuildPermissionFlyout(ViewModel);
        FlyoutDismiss.Show(_permissionFlyout, target);
        return _permissionFlyout;
    }

    /// <summary>
    /// 权限浮层：一句当前说明 + 三个档位。完全访问是危险态，选中它之后所有工具直接执行。
    /// </summary>
    private Flyout BuildPermissionFlyout(ComposerViewModel viewModel)
    {
        var stack = new StackPanel { Width = 306, Spacing = 9 };

        stack.Children.Add(new TextBlock
        {
            Text = "工具权限",
            FontSize = 12.5,
            FontWeight = FontWeight.SemiBold,
            Foreground = ThemeBrush("TextPrimaryBrush", Brushes.Black),
        });

        stack.Children.Add(new TextBlock
        {
            Text = viewModel.PermissionDetail,
            FontSize = 11.5,
            LineHeight = 17,
            TextWrapping = TextWrapping.Wrap,
            Foreground = ThemeBrush("TextSecondaryBrush", Brushes.Gray),
        });

        // 放过「都允许」就把这件事摆出来：否则 pill 上写着默认权限，行为其实已经变了。
        if (viewModel.HasSessionAllowedTools)
        {
            var reset = new Button
            {
                Classes = { "ghost-action" },
                Content = "恢复逐次确认",
                HorizontalAlignment = HorizontalAlignment.Left,
                Padding = new Thickness(0),
                Foreground = ThemeBrush("WarningBrush", Brushes.DarkOrange),
            };
            reset.Click += (_, _) =>
            {
                _permissionFlyout?.Hide();
                viewModel.ResetSessionAllowedCommand.Execute(null);
            };

            var allowed = new StackPanel { Spacing = 3 };
            allowed.Children.Add(new TextBlock
            {
                Text = $"本次对话已放行 {viewModel.SessionAllowedCount} 个工具，不再逐次确认",
                FontSize = 11,
                LineHeight = 16,
                TextWrapping = TextWrapping.Wrap,
                Foreground = ThemeBrush("WarningBrush", Brushes.DarkOrange),
            });
            allowed.Children.Add(reset);

            stack.Children.Add(new Border
            {
                Background = ThemeBrush("WarningSubtleBrush", Brushes.Wheat),
                CornerRadius = new CornerRadius(9),
                Padding = new Thickness(10, 7),
                Child = allowed,
            });
        }

        stack.Children.Add(new Border
        {
            Height = 1,
            Margin = new Thickness(0, 2),
            Background = ThemeBrush("BorderBrush", Brushes.Gainsboro),
        });

        stack.Children.Add(BuildPermissionOption(viewModel, PermissionMode.Workspace, "工作区可写", "执行命令、调用 MCP 前先问你"));
        stack.Children.Add(BuildPermissionOption(viewModel, PermissionMode.FullAccess, "完全访问", "所有工具直接执行，不再逐次确认"));
        stack.Children.Add(BuildPermissionOption(viewModel, PermissionMode.ReadOnly, "只读", "不改文件、不执行命令"));

        return new Flyout
        {
            Placement = PlacementMode.TopEdgeAlignedRight,
            Content = new Border
            {
                Padding = new Thickness(14, 12),
                CornerRadius = new CornerRadius(14),
                Background = ThemeBrush("SurfaceBrush", Brushes.White),
                BorderBrush = ThemeBrush("BorderStrongBrush", Brushes.Gainsboro),
                BorderThickness = new Thickness(1),
                BoxShadow = ThemeShadow("ComposerShadow"),
                Child = stack,
            },
        };
    }

    private Button BuildPermissionOption(
        ComposerViewModel viewModel,
        PermissionMode mode,
        string title,
        string description)
    {
        var selected = viewModel.Permission == mode;
        var accent = mode == PermissionMode.FullAccess
            ? ThemeBrush("WarningBrush", Brushes.DarkOrange)
            : ThemeBrush("TextPrimaryBrush", Brushes.Black);

        var grid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("16,*,Auto"),
            VerticalAlignment = VerticalAlignment.Center,
        };

        grid.Children.Add(new TextBlock
        {
            Text = "✓",
            FontSize = 12,
            IsVisible = selected,
            Foreground = accent,
            VerticalAlignment = VerticalAlignment.Center,
        });

        var texts = new StackPanel { Spacing = 1 };
        texts.Children.Add(new TextBlock
        {
            Text = title,
            FontSize = 12.5,
            Foreground = accent,
        });
        texts.Children.Add(new TextBlock
        {
            Text = description,
            FontSize = 11,
            Foreground = ThemeBrush("TextMutedBrush", Brushes.Gray),
        });
        Grid.SetColumn(texts, 1);
        grid.Children.Add(texts);

        var button = new Button
        {
            Classes = { "permission-option" },
            Content = grid,
            Tag = mode,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
        };
        if (selected)
        {
            button.Classes.Add("active");
        }

        button.Click += OnPermissionOptionClick;
        return button;
    }

    private async void OnPermissionOptionClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: PermissionMode mode } || ViewModel is null)
        {
            return;
        }

        _permissionFlyout?.Hide();

        // 切到完全访问等于把确认步骤全关掉，先让用户明确点一次同意。
        if (mode == PermissionMode.FullAccess && !PermissionModeText.SkipsApproval(ViewModel.Permission))
        {
            if (!await PermissionConfirmDialog.ShowAsync(this))
            {
                return;
            }
        }

        await ViewModel.SetPermissionAsync(mode);
    }

    /// <summary>
    /// WorkBuddy 的「工作模式」入口：执行 / 计划 / 仅问答。沿用权限浮层那套自绘卡片——
    /// 原生 MenuFlyout 在这套主题里量出来是 0×0，塞不下说明文字。
    /// </summary>
    private void OnWorkStyleClick(object? sender, RoutedEventArgs e)
    {
        var viewModel = ViewModel;
        if (viewModel is null || sender is not Control target)
        {
            return;
        }

        if (_workStyleFlyout is { IsOpen: true })
        {
            _workStyleFlyout.Hide();
            return;
        }

        _workStyleFlyout?.Hide();
        _workStyleFlyout = BuildWorkStyleFlyout(viewModel);
        FlyoutDismiss.Show(_workStyleFlyout, target);
    }

    private Flyout? _workStyleFlyout;

    /// <summary>开发用：真的打开工作模式浮层，供 --screenshot 验收版式。</summary>
    public Flyout? ShowWorkStyleFlyout()
    {
        if (ViewModel is null || this.FindControl<Button>("WorkStyleButton") is not { } target)
        {
            return null;
        }

        _workStyleFlyout?.Hide();
        _workStyleFlyout = BuildWorkStyleFlyout(ViewModel);
        FlyoutDismiss.Show(_workStyleFlyout, target);
        return _workStyleFlyout;
    }

    private Flyout BuildWorkStyleFlyout(ComposerViewModel viewModel)
    {
        var stack = new StackPanel { Width = 292, Spacing = 9 };

        stack.Children.Add(new TextBlock
        {
            Text = "工作模式",
            FontSize = 12.5,
            FontWeight = FontWeight.SemiBold,
            Foreground = ThemeBrush("TextPrimaryBrush", Brushes.Black),
        });

        stack.Children.Add(new TextBlock
        {
            Text = "决定这一轮怎么干：直接执行、先出计划、还是只回答不动手。切换后下一轮生效。",
            FontSize = 11.5,
            LineHeight = 17,
            TextWrapping = TextWrapping.Wrap,
            Foreground = ThemeBrush("TextSecondaryBrush", Brushes.Gray),
        });

        stack.Children.Add(new Border
        {
            Height = 1,
            Margin = new Thickness(0, 2),
            Background = ThemeBrush("BorderBrush", Brushes.Gainsboro),
        });

        stack.Children.Add(BuildWorkStyleOption(viewModel, WorkStyleText.Craft, "执行", "直接干活，边做边给结果"));
        stack.Children.Add(BuildWorkStyleOption(viewModel, WorkStyleText.Plan, "计划", "先出分步计划，等你确认再执行"));
        stack.Children.Add(BuildWorkStyleOption(viewModel, WorkStyleText.Ask, "仅问答", "只回答、读文件、做分析，不动手"));

        return new Flyout
        {
            Placement = PlacementMode.TopEdgeAlignedLeft,
            Content = new Border
            {
                Padding = new Thickness(14, 12),
                CornerRadius = new CornerRadius(14),
                Background = ThemeBrush("SurfaceBrush", Brushes.White),
                BorderBrush = ThemeBrush("BorderStrongBrush", Brushes.Gainsboro),
                BorderThickness = new Thickness(1),
                BoxShadow = ThemeShadow("ComposerShadow"),
                Child = stack,
            },
        };
    }

    private Button BuildWorkStyleOption(
        ComposerViewModel viewModel,
        string style,
        string title,
        string description)
    {
        var selected = string.Equals(viewModel.WorkStyle, style, StringComparison.Ordinal);
        var grid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("16,*,Auto"),
            VerticalAlignment = VerticalAlignment.Center,
        };

        grid.Children.Add(new TextBlock
        {
            Text = "✓",
            FontSize = 12,
            IsVisible = selected,
            Foreground = ThemeBrush("TextPrimaryBrush", Brushes.Black),
            VerticalAlignment = VerticalAlignment.Center,
        });

        var texts = new StackPanel { Spacing = 1 };
        texts.Children.Add(new TextBlock
        {
            Text = title,
            FontSize = 12.5,
            Foreground = ThemeBrush("TextPrimaryBrush", Brushes.Black),
        });
        texts.Children.Add(new TextBlock
        {
            Text = description,
            FontSize = 11,
            Foreground = ThemeBrush("TextMutedBrush", Brushes.Gray),
        });
        Grid.SetColumn(texts, 1);
        grid.Children.Add(texts);

        var button = new Button
        {
            Classes = { "permission-option" },
            Content = grid,
            Tag = style,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
        };
        if (selected)
        {
            button.Classes.Add("active");
        }

        button.Click += OnWorkStyleOptionClick;
        return button;
    }

    private async void OnWorkStyleOptionClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string style } || ViewModel is null)
        {
            return;
        }

        _workStyleFlyout?.Hide();
        await ViewModel.SetWorkStyleAsync(style);
    }

    private static IBrush ThemeBrush(string key, IBrush fallback)
        => Application.Current?.FindResource(key) as IBrush ?? fallback;

    private static BoxShadows ThemeShadow(string key)
        => Application.Current?.FindResource(key) is BoxShadows shadow ? shadow : default;

    /// <summary>
    /// 输入框下面那条工作区：点开是「搜索 + 列表 + 新建 / 打开 / 不使用」，
    /// 不再是一个塞满整条路径的原生菜单（那套菜单在当前主题里量出来是 0×0，根本不显示）。
    /// </summary>
    private void OnWorkspaceClick(object? sender, RoutedEventArgs e)
    {
        if (ViewModel is null || sender is not Control target)
        {
            return;
        }

        // 再点一次就收起，别在原地叠出第二层
        if (_workspaceFlyout is { IsOpen: true })
        {
            _workspaceFlyout.Hide();
            return;
        }

        _workspaceFlyout?.Hide();
        _workspaceFlyout = WorkspacePickerPopup.Show(target, ViewModel.Host, PlacementMode.TopEdgeAlignedLeft);
    }

    /// <summary>开发用：直接打开工作区浮层并把弹层交出去，供 --screenshot 截真实的弹层。</summary>
    public Flyout? ShowWorkspaceFlyout()
    {
        if (ViewModel is null || this.FindControl<Button>("WorkspaceButton") is not { } target)
        {
            return null;
        }

        _workspaceFlyout?.Hide();
        _workspaceFlyout = WorkspacePickerPopup.Show(target, ViewModel.Host, PlacementMode.TopEdgeAlignedLeft);
        return _workspaceFlyout;
    }

    private Flyout? _workspaceFlyout;
}
