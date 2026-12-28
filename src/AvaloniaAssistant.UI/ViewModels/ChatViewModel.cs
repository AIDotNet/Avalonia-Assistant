using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Text;
using System.Text.Json;
using Avalonia.Media;
using Avalonia.Threading;
using AvaloniaAssistant.Abstractions;
using AvaloniaAssistant.Storage;
using AvaloniaAssistant.UI.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AvaloniaAssistant.UI.ViewModels;

public sealed partial class ChatViewModel : ObservableObject, IDisposable
{
    private readonly MainWindowViewModel _host;
    private readonly IAssistantRuntime _runtime;
    private readonly ISettingsProvider _settings;
    private CancellationTokenSource? _cts;

    /// <summary>「本会话都允许」记住的工具名。只在这次对话里有效，不写进设置。</summary>
    private readonly HashSet<string> _sessionAllowedTools = new(StringComparer.Ordinal);

    /// <summary>生成期间按 Enter 排进来的消息，按先后顺序发。以前只留一条，后到的会把先到的挤掉。</summary>
    private readonly List<PromptRequest> _queuedPrompts = [];

    /// <summary>上一轮是不是失败结束的。失败时排队的消息不再往下发，先还回输入框。</summary>
    private bool _lastRunFailed;

    /// <summary>这一轮开始时的权限。生成中切档位不改变本轮行为，只能下一轮生效。</summary>
    private PermissionMode _runStartPermission;

    /// <summary>
    /// 用户在卡片里改过的参数。模型按理应原样重发；真原样回来时直接放行一次，
    /// 否则「改完重试」会紧接着再弹一张一模一样的卡，等于让用户点两遍。
    /// </summary>
    private string? _pendingCorrectedArguments;

    /// <summary>生成中切过的档位。本轮结束后再补一条提示，不静默吞掉。</summary>
    private PermissionMode? _pendingPermission;

    /// <summary>
    /// 正在跑的这一轮的存档条目和气泡。关窗前要拿它们把已经流出来的半截回复同步写进存档——
    /// 否则「停止并退出」之后重开，那一轮只剩一个空的助手气泡。
    /// </summary>
    private ChatEntry? _activeEntry;

    private AssistantMessageViewModel? _activeAssistant;

    /// <summary>关窗时抢救过半截正文。收尾不能再把「已停止」改回「完成」。</summary>
    private bool _flushedForShutdown;

    public ChatViewModel(
        MainWindowViewModel host,
        ChatSession? session,
        bool consumePendingDraft = true,
        string? workspacePathOverride = null)
    {
        _host = host;
        _runtime = host.Runtime;
        _settings = host.SettingsProvider;

        Session = session ?? new ChatSession
        {
            WorkspacePath = workspacePathOverride ?? host.Settings.WorkspacePath,
            Mode = host.Settings.Mode,
        };

        var isNewSession = session is null;

        Composer = new ComposerViewModel(host);
        Composer.SendRequested += async (_, request) => await SendPromptAsync(request);
        Composer.QueueRequested += OnQueueRequested;
        Composer.QueueCancelled += OnQueueCancelled;
        Composer.StopRequested += (_, _) => Stop();
        Composer.PermissionChanged += OnPermissionChanged;
        Composer.SettingsWriteFailed += OnComposerSettingsWriteFailed;
        Composer.ResetSessionAllowedRequested += OnResetSessionAllowed;

        Messages.CollectionChanged += OnMessagesChanged;
        _settings.Changed += OnSettingsChanged;

        // 从设置页 / 首页转一圈回来，刚才没发出去的那段话还在。
        if (isNewSession)
        {
            // 带着明确提示词开的新任务不接旧草稿：那句话属于上一个没做完的任务，
            // 顶到这里会被随后的发送立刻清掉；留在原地，等下一次「新建任务」再接。
            if (consumePendingDraft && host.TakePendingDraft() is { HasContent: true } pending)
            {
                Composer.ApplyDraft(pending);
            }
        }
        else if (host.TryGetDraft(Session.Id) is { HasContent: true } draft)
        {
            Composer.ApplyDraft(draft);
        }

        LoadEntries();
        RefreshDateHeaders();
        SyncComposerWorkspacePin();
        RefreshContextWindow();
    }

    public ChatSession Session { get; }

    /// <summary>
    /// 定时任务带进来的本轮配置（专用模型 / 专家 / 权限 / 项目 / 推送渠道）。
    /// 只有定时触发的新任务才有值；普通对话为 null，行为完全不变。
    /// </summary>
    public TaskRunConfig? RunConfig { get; set; }

    private PermissionMode EffectivePermission => RunConfig?.Permission ?? _settings.Current.Permission;

    /// <summary>
    /// 一轮跑完（正常 / 失败 / 被停都算）时触发。
    /// 窗口在后台时用它闪任务栏并响一声——用户切去写文档了，不该让他自己回来发现活干完了。
    /// </summary>
    public event EventHandler<ChatRunFinishedEventArgs>? RunFinished;

    /// <summary>
    /// 这条任务钉住的工作区：开口之后就不跟着设置走了。还没发过话时为空。
    /// 输入框下面那颗胶囊按它显示，页头副标题也按它显示，两处同源。
    /// </summary>
    public string? PinnedWorkspacePath => Session.Entries.Count > 0 ? Session.WorkspacePath : null;

    /// <summary>把「钉在哪个目录」同步给胶囊。开会话、切设置、跑完一轮、重跑截断之后都要对一次。</summary>
    private void SyncComposerWorkspacePin()
        => Composer.PinnedWorkspacePath = PinnedWorkspacePath;

    /// <summary>任务被删掉了：这一轮跑完不要再写回存档，否则删掉的任务会自己回来。</summary>
    public bool IsDiscarded { get; set; }

    public void Dispose()
    {
        // 读到哪儿、写到哪儿都在这儿落一次盘：页面被换走之后，滚动位置就没人记得了。
        PersistReadingRatio();

        // 页面被换走（去设置、回首页、开别的任务）时把没发出去的草稿留一份，
        // 否则几十个字跟着 ChatViewModel 一起没了。
        // 一句话都没发过的新任务还没有稳定 id，走单独的待用草稿位。
        // 已经删掉的任务不留草稿：留着的话下次新建任务会冒出一段来自已删任务的话。
        if (!IsDiscarded)
        {
            var draft = Composer.CaptureDraft();
            if (Session.Entries.Count == 0)
            {
                _host.SavePendingDraft(draft);
            }
            else
            {
                _host.SaveDraft(Session.Id, draft);
            }
        }

        _settings.Changed -= OnSettingsChanged;
        Composer.PermissionChanged -= OnPermissionChanged;
        Composer.SettingsWriteFailed -= OnComposerSettingsWriteFailed;
        Composer.ResetSessionAllowedRequested -= OnResetSessionAllowed;
        _toastTimer?.Stop();
        _toastTimer = null;
        _runClockTimer?.Stop();
        _runClockTimer = null;
        Composer.Dispose();
    }

    /// <summary>把「本会话都允许」的放行记录清掉，回到逐次确认。</summary>
    private void OnResetSessionAllowed(object? sender, EventArgs e)
    {
        if (_sessionAllowedTools.Count == 0)
        {
            return;
        }

        _sessionAllowedTools.Clear();
        Composer.SessionAllowedCount = 0;
        Messages.Add(new NoticeMessageViewModel("已恢复逐次确认：执行命令、调用 MCP 前会再问你。"));
        RequestScroll(true);
    }

    /// <summary>设置保存是在线程池上抛事件的，标题栏那行字得回 UI 线程再改。</summary>
    private void OnSettingsChanged(object? sender, EventArgs e)
        => Ui.Post(ApplyWorkspaceChange);

    /// <summary>
    /// 还没开口的任务跟着当前选择走：输入框下面那一下挑的工作区，
    /// 必须在发第一条之前落到这条任务上，否则界面显示 A、跑起来却是空目录。
    /// 一旦发过话就钉住——中途换目录，前面引用过的文件就对不上了。
    /// </summary>
    private void ApplyWorkspaceChange()
    {
        if (Session.Entries.Count == 0
            && !MainWindowViewModel.SamePath(Session.WorkspacePath, _settings.Current.WorkspacePath))
        {
            Session.WorkspacePath = _settings.Current.WorkspacePath;
            Composer.PinnedWorkspacePath = null;
        }

        // 已经开口的会话：胶囊仍显示钉住的那个目录，不能让设置把它带跑
        SyncComposerWorkspacePin();

        // 换了模型：窗口可能完全不同（32k / 128k / 200k），水位条的分母要跟着换
        RefreshContextWindow();

        OnPropertyChanged(nameof(HeaderSubtitle));
    }

    /// <summary>
    /// 权限档位变了就在对话里留一条提示：用户得清楚接下来的命令还会不会问自己。
    /// 只进消息流，不写进会话存档，重新打开不会重复出现。
    /// </summary>
    private void OnComposerSettingsWriteFailed(object? sender, string message)
        => ShowToast(message, null);

    private void OnPermissionChanged(object? sender, PermissionMode permission)
    {
        if (IsBusy)
        {
            // 这一轮用的是开始时的权限快照，切档位只对下一轮生效。
            // 先挂到 pill 上，本轮结束时再补一条提示；不能像以前那样直接 return。
            _pendingPermission = permission;
            Composer.PermissionPendingNextRun = permission != _runStartPermission;
            return;
        }

        _pendingPermission = null;
        Composer.PermissionPendingNextRun = false;
        AppendPermissionNotice(permission);
    }

    private void AppendPermissionNotice(PermissionMode permission)
    {
        Messages.Add(new NoticeMessageViewModel(PermissionNoticeText(permission)));
        RequestScroll(true);
    }

    private static string PermissionNoticeText(PermissionMode permission) => permission switch
    {
        PermissionMode.FullAccess => "已切换为完全访问：执行命令、修改文件都不再逐次确认。",
        PermissionMode.ReadOnly => "已切换为只读：不会修改文件，也不会执行命令。",
        _ => "已切换为工作区可写：执行命令、调用 MCP 工具前会先问你。",
    };

    public ObservableCollection<MessageViewModel> Messages { get; } = [];

    /// <summary>
    /// 这条任务改过的文件。同一路径重复写入时替换而不是追加：
    /// 面板要回答「它现在是什么样」，不是「模型一共写了几次」。
    /// </summary>
    public ObservableCollection<ArtifactViewModel> Artifacts { get; } = [];

    public bool HasArtifacts => Artifacts.Count > 0;

    public int ArtifactCount => Artifacts.Count;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowArtifactPanel))]
    [NotifyPropertyChangedFor(nameof(ArtifactToggleHint))]
    private bool isArtifactPanelOpen;

    /// <summary>用户自己收起过面板。之后再出产物只更新计数，不抢他的视线。</summary>
    private bool _artifactPanelDismissed;

    /// <summary>
    /// WorkBuddy 的三区布局：右侧「结果区」是常驻入口，不管这次有没有改过文件都能打开
    /// （没产物时落在「全部文件」）。以前只有改过文件才出现，结果区时有时无。
    /// </summary>
    public bool ShowArtifactPanel => IsArtifactPanelOpen;

    public string ArtifactToggleHint => IsArtifactPanelOpen ? "收起结果区" : "打开结果区";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsOverviewTab))]
    [NotifyPropertyChangedFor(nameof(IsArtifactsTab))]
    [NotifyPropertyChangedFor(nameof(IsFilesTab))]
    [NotifyPropertyChangedFor(nameof(IsChangesTab))]
    private string resultsTab = "artifacts";

    public bool IsOverviewTab => ResultsTab == "overview";

    public bool IsArtifactsTab => ResultsTab == "artifacts";

    public bool IsFilesTab => ResultsTab == "files";

    public bool IsChangesTab => ResultsTab == "changes";

    [RelayCommand]
    private void ShowResultsTab(string tab) => ResultsTab = tab;

    // ── 概览：WorkBuddy 结果区的第一屏，一眼看清「这个任务在哪、动了什么」 ──

    public string OverviewWorkspacePath => PlainWorkspace.Resolve(Session.WorkspacePath);

    public string OverviewWorkspaceShort => Ui.ShortenPath(OverviewWorkspacePath);

    public int OverviewFileCount => WorkspaceFiles.Count(item => !item.IsDirectory);

    public int OverviewFolderCount => WorkspaceFiles.Count(item => item.IsDirectory);

    public int OverviewChangedCount => Artifacts.Count;

    public string OverviewModel => _settings.Current.ActiveModel?.DisplayName ?? _settings.Current.Model;

    public string OverviewChangesText => Artifacts.Count == 0
        ? "这一轮还没有改动文件"
        : $"新建 / 修改 / 删除 {Artifacts.Count} 个文件";

    public bool HasOverviewChanges => Artifacts.Count > 0;

    /// <summary>
    /// 概览里的「应用内预览」：工作区里能读成文字 / 表格的文件（含 .html / .htm）。
    /// WorkBuddy 在概览放内置浏览器；本项目用同一个应用内文档预览窗口，不引 WebView。
    /// </summary>
    public IEnumerable<WorkspaceFileViewModel> OverviewPreviewFiles
        => WorkspaceFiles.Where(item => item.CanPreview).Take(6);

    public bool HasOverviewPreviewFiles => OverviewPreviewFiles.Any();

    /// <summary>「变更」页有没有内容：只有带逐行差异的产物才会进去。</summary>
    public bool HasChangeGroups => Artifacts.Any(item => item.HasDiff);

    public IEnumerable<ArtifactViewModel> ChangeGroups => Artifacts.Where(item => item.HasDiff);

    [RelayCommand]
    private void OpenWorkspaceFolder()
    {
        if (!Ui.OpenExternal(OverviewWorkspacePath))
        {
            ShowToast("打不开工作区目录：" + OverviewWorkspacePath, null);
        }
    }

    private void RaiseOverviewChanged()
    {
        OnPropertyChanged(nameof(OverviewWorkspacePath));
        OnPropertyChanged(nameof(OverviewWorkspaceShort));
        OnPropertyChanged(nameof(OverviewFileCount));
        OnPropertyChanged(nameof(OverviewFolderCount));
        OnPropertyChanged(nameof(OverviewChangedCount));
        OnPropertyChanged(nameof(OverviewModel));
        OnPropertyChanged(nameof(OverviewChangesText));
        OnPropertyChanged(nameof(HasOverviewChanges));
        OnPropertyChanged(nameof(OverviewPreviewFiles));
        OnPropertyChanged(nameof(HasOverviewPreviewFiles));
        OnPropertyChanged(nameof(HasChangeGroups));
        OnPropertyChanged(nameof(ChangeGroups));
    }

    /// <summary>结果区「全部文件」：工作区目录树（顶层 + 一层），只读列举。</summary>
    public ObservableCollection<WorkspaceFileViewModel> WorkspaceFiles { get; } = [];

    public bool HasWorkspaceFiles => WorkspaceFiles.Count > 0;

    public string WorkspaceFilesHint { get; private set; } = string.Empty;

    private const int MaxWorkspaceFiles = 120;

    private static readonly string[] SkippedFolders =
        [".git", ".pi", ".vs", "node_modules", "bin", "obj", "__pycache__"];

    /// <summary>列出工作区文件。目录读不动、路径失效都给一句原因，不抛到界面外。</summary>
    public void LoadWorkspaceFiles()
    {
        WorkspaceFiles.Clear();

        var root = string.IsNullOrWhiteSpace(Session.WorkspacePath) || !Directory.Exists(Session.WorkspacePath)
            ? PlainWorkspace.Root
            : Path.GetFullPath(Session.WorkspacePath);

        if (!Directory.Exists(root))
        {
            WorkspaceFilesHint = "这个任务还没有工作区文件。选一个工作区，或让模型先写出第一份。";
            RaiseWorkspaceFilesChanged();
            return;
        }

        var entries = new List<(string Path, bool IsDirectory, string Folder)>();
        try
        {
            foreach (var path in Directory.EnumerateFileSystemEntries(root))
            {
                var name = Path.GetFileName(path);
                if (name.StartsWith('.') || SkippedFolders.Contains(name, StringComparer.OrdinalIgnoreCase))
                {
                    continue;
                }

                var isDir = Directory.Exists(path);
                entries.Add((path, isDir, string.Empty));
                if (entries.Count >= MaxWorkspaceFiles)
                {
                    break;
                }

                if (!isDir)
                {
                    continue;
                }

                foreach (var child in Directory.EnumerateFiles(path))
                {
                    entries.Add((child, false, name));
                    if (entries.Count >= MaxWorkspaceFiles)
                    {
                        break;
                    }
                }

                if (entries.Count >= MaxWorkspaceFiles)
                {
                    break;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            WorkspaceFilesHint = "目录读不出来：" + ex.Message;
            RaiseWorkspaceFilesChanged();
            return;
        }

        foreach (var (path, isDir, folder) in entries
                     .OrderBy(item => item.IsDirectory ? 0 : 1)
                     .ThenBy(item => item.Path, StringComparer.OrdinalIgnoreCase))
        {
            WorkspaceFiles.Add(new WorkspaceFileViewModel(path, isDir, message => ShowToast(message, null))
            {
                Folder = folder,
            });
        }

        WorkspaceFilesHint = WorkspaceFiles.Count == 0
            ? "工作区里还没有文件。"
            : $"{root} · {WorkspaceFiles.Count} 项";
        RaiseWorkspaceFilesChanged();
    }

    private void RaiseWorkspaceFilesChanged()
    {
        OnPropertyChanged(nameof(WorkspaceFilesHint));
        OnPropertyChanged(nameof(HasWorkspaceFiles));
        RaiseOverviewChanged();
    }

    /// <summary>面板标题右边那行统计：几个文件、加了多少行、删了多少行。</summary>
    public string ArtifactSummary
    {
        get
        {
            if (Artifacts.Count == 0)
            {
                return string.Empty;
            }

            var added = Artifacts.Sum(item => item.Record.AddedLines);
            var removed = Artifacts.Sum(item => item.Record.RemovedLines);

            var parts = new List<string>(3) { $"{Artifacts.Count} 个文件" };
            if (added > 0)
            {
                parts.Add($"+{added}");
            }

            if (removed > 0)
            {
                parts.Add($"-{removed}");
            }

            return string.Join(" · ", parts);
        }
    }

    [RelayCommand]
    private void ToggleArtifactPanel()
    {
        IsArtifactPanelOpen = !IsArtifactPanelOpen;

        // 手动收起算一次明确表态，后面就别再自动弹了
        _artifactPanelDismissed = !IsArtifactPanelOpen;

        if (IsArtifactPanelOpen)
        {
            LoadWorkspaceFiles();
            // 没改过文件就直接落在「全部文件」，别对着一个空产物列表发呆
            if (!HasArtifacts)
            {
                ResultsTab = "files";
            }
        }
    }

    /// <summary>模型用来报进度的工具名。它不在对话里显示成工具行，直接换成清单。</summary>
    private const string PlanToolName = "update_plan";

    /// <summary>
    /// 把 update_plan 的参数换成清单。每次给的是全量计划，
    /// 所以直接整张替换——改了一半的清单比旧清单更难读。
    /// </summary>
    private void ApplyPlan(AssistantMessageViewModel assistant, ChatEntry entry, string arguments)
    {
        var text = ReadArgument(arguments, "steps");
        if (text is null)
        {
            return;
        }

        var steps = PlanText.Parse(text);
        if (steps.Count == 0)
        {
            return;
        }

        assistant.SetPlan(steps);
        entry.Plan = steps;
        RequestScroll(false);
    }

    /// <summary>从格式化过的参数 JSON 里取一个字符串。取不到就返回 null，调用方按「没有」处理。</summary>
    private static string? ReadArgument(string arguments, string name)
    {
        if (string.IsNullOrWhiteSpace(arguments))
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(arguments);

            if (document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty(name, out var value)
                && value.ValueKind == JsonValueKind.String)
            {
                return value.GetString();
            }
        }
        catch (JsonException)
        {
            // 参数被截断或压根不是 JSON，当作这次没给计划
        }

        return null;
    }

    /// <summary>把一次文件改动同时写进存档和面板。</summary>
    private void AddArtifact(FileChangeRecord record, ChatEntry entry)
    {
        entry.Artifacts.Add(record);

        var view = new ArtifactViewModel(record, message => ShowToast(message, null));
        var existing = Artifacts.FirstOrDefault(item =>
            string.Equals(item.FullPath, record.FullPath, StringComparison.OrdinalIgnoreCase));

        if (existing is null)
        {
            // 最近改的排最前：用户刚回头找的是「刚才那个文件」
            Artifacts.Insert(0, view);
        }
        else
        {
            Artifacts[Artifacts.IndexOf(existing)] = view;
        }

        RaiseArtifactsChanged();

        if (!_artifactPanelDismissed)
        {
            var wasOpen = IsArtifactPanelOpen;
            IsArtifactPanelOpen = true;
            // 刚写出了文件：自动弹出时默认看「产物」，同时把「全部文件」刷到最新。
            // 面板本来就开着、且用户自己选了「全部文件」时别把标签抢回去。
            if (!wasOpen)
            {
                ResultsTab = "artifacts";
            }

            LoadWorkspaceFiles();
        }
    }

    private void RaiseArtifactsChanged()
    {
        OnPropertyChanged(nameof(HasArtifacts));
        OnPropertyChanged(nameof(ArtifactCount));
        OnPropertyChanged(nameof(ArtifactSummary));
        OnPropertyChanged(nameof(ShowArtifactPanel));
        RaiseOverviewChanged();
    }

    /// <summary>打开旧会话时把产物接回来，别让面板看起来像是这条任务什么都没改过。</summary>
    private void RebuildArtifacts()
    {
        Artifacts.Clear();

        foreach (var record in Session.Artifacts.Reverse())
        {
            Artifacts.Add(new ArtifactViewModel(record, message => ShowToast(message, null)));
        }

        // 重开旧任务时面板默认收起：用户先看对话，需要了再点开
        _artifactPanelDismissed = true;
        RaiseArtifactsChanged();
    }

    public ComposerViewModel Composer { get; }

    public string Title => Session.Title;

    public string HeaderSubtitle
    {
        get
        {
            var workspace = string.IsNullOrWhiteSpace(Session.WorkspacePath)
                ? "普通任务"
                : Path.GetFileName(Session.WorkspacePath.TrimEnd(Path.DirectorySeparatorChar));
            var model = RunConfig?.ModelProfileId is { Length: > 0 } id
                ? _settings.Current.Models.FirstOrDefault(item => item.Id == id)?.DisplayName
                  ?? _settings.Current.Model
                : _settings.Current.Model;
            var line = $"{workspace} · {model} · {WorkModeText.Describe(Session.Mode)}";
            if (RunConfig is { } config)
            {
                line = config.ProjectName is { Length: > 0 } project
                    ? $"定时任务 · {project} · {line}"
                    : $"定时任务 · {line}";
            }

            return UsageText.Length > 0 ? $"{line} · {UsageText}" : line;
        }
    }

    public bool HasMessages => Messages.Count > 0;

    /// <summary>刚建、还没说过话：整块消息区显示上下文和三个入口提示，而不是一片空白。</summary>
    public bool ShowEmptyState => Messages.Count == 0;

    /// <summary>用户当前是不是停在底部。由 ChatView 的滚动策略实时回写，审批和浮标都靠它判断。</summary>
    public bool IsAtBottom { get; set; } = true;

    /// <summary>
    /// 上次读到哪儿（0~1）。打开会话时视图按它定位——
    /// 以前固定跳到底部，翻到一半去改设置再回来，又得重新往下滚一遍。
    /// </summary>
    public double ReadingRatio => Session.ReadingRatio;

    /// <summary>位置真的挪过才值得重写整份会话。</summary>
    private bool _readingRatioDirty;

    /// <summary>视图滚完把新位置告诉 VM，只记在内存里，落盘等到切页 / 关窗。</summary>
    public void ReportReadingRatio(double ratio)
    {
        if (double.IsNaN(ratio) || double.IsInfinity(ratio))
        {
            return;
        }

        // 还没说过话的会话不记位置：记了就会在磁盘上留一份空存档
        if (Session.Entries.Count == 0)
        {
            return;
        }

        ratio = Math.Clamp(ratio, 0, 1);

        // 停在底部本来就是这个应用的默认行为（-1 等于「打开就到底」）：
        // 记成 1 只会让「打开一条任务再关掉」也重写一遍存档，没有信息量。
        if (Session.ReadingRatio < 0 && ratio >= 0.995)
        {
            return;
        }

        if (Math.Abs(Session.ReadingRatio - ratio) < 0.01)
        {
            return;
        }

        Session.ReadingRatio = ratio;
        _readingRatioDirty = true;
    }

    /// <summary>截图/自动化跑批：临时会话不该写进真实存档（和窗口尺寸同一条规则）。</summary>
    private static bool IsScreenshotRun
        => !string.IsNullOrWhiteSpace(AppLaunchOptions.ScreenshotPath) && !AppLaunchOptions.IsolatedData;

    /// <summary>切页 / 关窗时落盘。滚动过程中一次都不写文件。</summary>
    public void PersistReadingRatio()
    {
        // 任务已经删掉：这一写会把刚删的存档又写回磁盘，下次启动它自己回来。
        // DeleteSessionAsync 的顺序是「删文件 → 切页 → Dispose」，正好会走到这里。
        if (IsDiscarded || IsScreenshotRun)
        {
            return;
        }

        if (!_readingRatioDirty || Session.Entries.Count == 0)
        {
            return;
        }

        _readingRatioDirty = false;

        // 关窗路径上进程不等异步任务，这里同步写一次
        _host.SaveSessionNow(Session);
    }

    /// <summary>停在上面时，底部飘一句「有新内容 / 有操作待确认」，点一下回到底部。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowFloatingHint))]
    private string? floatingHint;

    public bool ShowFloatingHint => !string.IsNullOrEmpty(FloatingHint);

    [RelayCommand]
    private void JumpToLatest()
    {
        FloatingHint = null;
        RequestScroll(true);
        Composer.RequestFocus();
    }

    /// <summary>用户自己滚回底部了，浮标就没必要再挂着。</summary>
    public void ClearFloatingHint() => FloatingHint = null;

    /// <summary>
    /// 有工具调用在等确认。整轮 Agent 已经阻塞在这儿，
    /// 光在消息流里插一张卡不够——用户滚上去或切走就看不见了。
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasPendingApproval))]
    private string? pendingApprovalText;

    public bool HasPendingApproval => !string.IsNullOrWhiteSpace(PendingApprovalText);

    /// <summary>
    /// 当前模型的上下文窗口。以前写死 128k：换到 32k 的模型后，水位条显示 84% 时其实早就超了；
    /// 换到 200k 的模型，70% 的提醒又来得太早。数值来自本地模型目录，查不到才用保守值。
    /// </summary>
    private long _contextWindow = 128_000;

    /// <summary>窗口是保守值而不是目录里的真实值。界面上要标「估算」，不能装作知道。</summary>
    private bool _contextWindowEstimated = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ContextUsageRatio))]
    [NotifyPropertyChangedFor(nameof(ContextMeterWidth))]
    [NotifyPropertyChangedFor(nameof(ContextUsageText))]
    [NotifyPropertyChangedFor(nameof(ShowContextMeter))]
    [NotifyPropertyChangedFor(nameof(IsContextTight))]
    [NotifyPropertyChangedFor(nameof(ContextMeterBrush))]
    [NotifyPropertyChangedFor(nameof(ContextMeterHint))]
    private long contextTokens;

    public double ContextUsageRatio => Math.Clamp(ContextTokens / (double)_contextWindow, 0, 1);

    /// <summary>
    /// 水位条的填充宽度。轨道固定 720（输入框 840 减去右侧百分比文字），
    /// 不用 ProgressBar：Arc 主题下 3px 高的进度条渲染不出来，自绘两段 Border 更可控。
    /// </summary>
    public double ContextMeterWidth => Math.Max(4, 720 * ContextUsageRatio);

    /// <summary>低于 40% 不显示：常态下多一条横线只会变成噪声。</summary>
    public bool ShowContextMeter => ContextTokens > _contextWindow * 0.4;

    /// <summary>超过 70% 提示会开始压缩早期内容。</summary>
    public bool IsContextTight => ContextTokens > _contextWindow * 0.7;

    public string ContextUsageText
        => $"{ContextTokens / 1000d:0.#}k / {FormatWindow(_contextWindow)}"
           + (_contextWindowEstimated ? "*" : string.Empty)
           + $" · {ContextUsageRatio:P0}";

    /// <summary>悬停说明：这个分母是从哪来的。目录里没有的模型要直说（* 就是它）。</summary>
    public string ContextMeterHint => _contextWindowEstimated
        ? $"本地模型目录里没有「{_settings.Current.Model}」的上下文窗口，* 表示按 {FormatWindow(_contextWindow)} 估算。"
        : $"按「{_settings.Current.Model}」的 {FormatWindow(_contextWindow)} 上下文计算。";

    private static string FormatWindow(long window)
        => window >= 1000 ? $"{window / 1000d:0.#}k" : window.ToString();

    /// <summary>模型切换会让窗口跟着变：换完模型，水位条的分母和 70% 那条线都得重算。</summary>
    private void RefreshContextWindow()
    {
        // 列表里的 Id 是「模型配置」的 id，不是模型名——两套配置可以指向同一个模型，
        // 但上下文窗口的覆盖值各自不同，所以必须按当前配置找。
        var activeId = _settings.Current.ActiveModelId;
        var model = _runtime.Models.FirstOrDefault(
            item => string.Equals(item.Id, activeId, StringComparison.Ordinal));

        _contextWindow = model?.ContextWindow is > 0 ? model.ContextWindow : 128_000;
        _contextWindowEstimated = model?.ContextWindowEstimated ?? true;

        OnPropertyChanged(nameof(ContextUsageRatio));
        OnPropertyChanged(nameof(ContextMeterWidth));
        OnPropertyChanged(nameof(ContextUsageText));
        OnPropertyChanged(nameof(ShowContextMeter));
        OnPropertyChanged(nameof(IsContextTight));
        OnPropertyChanged(nameof(ContextMeterBrush));
        OnPropertyChanged(nameof(ContextMeterHint));
    }

    public IBrush ContextMeterBrush => IsContextTight
        ? new SolidColorBrush(Color.Parse("#B3261E"))
        : new SolidColorBrush(Color.Parse("#8A8A82"));

    [RelayCommand]
    private void JumpToApproval()
    {
        FloatingHint = null;
        RequestScroll(true);
    }

    /// <summary>把这条会话导成 Markdown：粘进文档、发给同事都不用再排版。</summary>
    [RelayCommand]
    private async Task ExportAsync()
    {
        if (!HasMessages)
        {
            ShowToast("还没有内容可以导出", null);
            return;
        }

        var path = await _host.Picker.PickSaveFileAsync(
            "导出会话",
            SessionExport.SuggestFileName(Session.Title) + ".md",
            "md");

        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        try
        {
            await File.WriteAllTextAsync(path, SessionExport.ToMarkdown(Session), Encoding.UTF8);

            // 回执带动作：刚存到哪儿了、点一下就能打开，不用自己去资源管理器翻
            ShowToast($"已导出 {Path.GetFileName(path)}", Path.GetDirectoryName(path));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ShowToast("导出失败：" + ex.Message, null);
        }
    }

    // ---- 会话内查找 ----

    /// <summary>把某条消息滚进视野。视图负责找容器，VM 只说"是这一条"。</summary>
    public event EventHandler<MessageViewModel>? ScrollToMessageRequested;

    /// <summary>
    /// 让视图把正文里的命中词标出来。<see cref="SearchHighlightRequest.Query"/> 为空表示清掉高亮。
    /// 以前只能把整条消息染一层浅底，长回复里还得自己往下找那一行。
    /// </summary>
    public event EventHandler<SearchHighlightRequest>? SearchHighlightRequested;

    [ObservableProperty]
    private bool isSearchOpen;

    [ObservableProperty]
    private string searchQuery = string.Empty;

    /// <summary>「第 2 / 共 7 处」或「没有匹配」。</summary>
    [ObservableProperty]
    private string searchCounter = string.Empty;

    /// <summary>
    /// 命中的消息，按出现顺序排，同一条只算一次；右边记它在本条里出现了几次。
    /// 以前同一条消息命中两次就进两次列表，指针数到 7、屏幕上却只有一条变色。
    /// </summary>
    private readonly List<MessageViewModel> _searchHits = [];

    private readonly Dictionary<MessageViewModel, int> _searchHitCounts = [];

    private int _searchHitIndex = -1;

    /// <summary>
    /// 命中的那几条消息。视图挂载晚于查找时（截图、自动化），要按这份名单补一次高亮。
    /// </summary>
    public IReadOnlyList<MessageViewModel> SearchHitMessages => _searchHits;

    partial void OnSearchQueryChanged(string value) => RebuildSearchHits(value);

    [RelayCommand]
    private void OpenSearch()
    {
        IsSearchOpen = true;

        if (!string.IsNullOrWhiteSpace(SearchQuery))
        {
            RebuildSearchHits(SearchQuery);
        }
    }

    [RelayCommand]
    private void CloseSearch()
    {
        IsSearchOpen = false;
        SearchQuery = string.Empty;
        SearchCounter = string.Empty;
        SearchSnippet = null;
        _searchHits.Clear();
        _searchHitCounts.Clear();
        _searchHitIndex = -1;
        SearchHighlightRequested?.Invoke(this, new SearchHighlightRequest(string.Empty, null));
        Composer.RequestFocus();
    }

    /// <summary>当前命中在消息里的上下文片段；搜索条下面那一行。</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSearchSnippet))]
    private string? searchSnippet;

    public bool HasSearchSnippet => !string.IsNullOrWhiteSpace(SearchSnippet);

    private string _searchKeyword = string.Empty;

    [RelayCommand]
    private void NextSearchHit() => MoveSearchHit(1);

    [RelayCommand]
    private void PreviousSearchHit() => MoveSearchHit(-1);

    private void RebuildSearchHits(string? query)
    {
        _searchHits.Clear();
        _searchHitCounts.Clear();
        _searchHitIndex = -1;

        var keyword = (query ?? string.Empty).Trim();
        _searchKeyword = keyword;
        if (keyword.Length == 0)
        {
            SearchCounter = string.Empty;
            SearchSnippet = null;
            SearchHighlightRequested?.Invoke(this, new SearchHighlightRequest(string.Empty, null));
            return;
        }

        foreach (var message in Messages)
        {
            var count = 0;
            foreach (var text in SearchableTexts(message))
            {
                count += CountOccurrences(text, keyword);
            }

            if (count == 0)
            {
                continue;
            }

            _searchHits.Add(message);
            _searchHitCounts[message] = count;
        }

        if (_searchHits.Count == 0)
        {
            SearchCounter = "没有匹配";
            SearchHighlightRequested?.Invoke(this, new SearchHighlightRequest(string.Empty, null));
            return;
        }

        MoveSearchHit(1);
    }

    private static int CountOccurrences(string text, string keyword)
    {
        var count = 0;
        var index = 0;
        while (index < text.Length)
        {
            index = text.IndexOf(keyword, index, StringComparison.OrdinalIgnoreCase);
            if (index < 0)
            {
                break;
            }

            count++;
            index += keyword.Length;
        }

        return count;
    }

    private void MoveSearchHit(int delta)
    {
        if (_searchHits.Count == 0)
        {
            return;
        }

        var next = _searchHitIndex + delta;
        if (next < 0)
        {
            next = _searchHits.Count - 1;
        }
        else if (next >= _searchHits.Count)
        {
            next = 0;
        }

        _searchHitIndex = next;
        var target = _searchHits[next];

        var occurrences = _searchHitCounts.TryGetValue(target, out var value) ? value : 0;
        SearchCounter = $"第 {next + 1} 条 / 共 {_searchHits.Count} 条"
                        + (occurrences > 1 ? $" · 本条 {occurrences} 处" : string.Empty);

        // 正文里那一处已经标出来了，搜索条下面再补一句上下文：
        // 不用把视线挪回正文，也知道命中的是命令、路径还是正文。
        SearchSnippet = BuildSnippet(target, _searchKeyword);

        ScrollToMessageRequested?.Invoke(this, target);

        // 正文里所有命中都标出来，当前这一条的第一处设为当前
        SearchHighlightRequested?.Invoke(this, new SearchHighlightRequest(_searchKeyword, target, _searchHits));
    }

    /// <summary>命中那一句的上下文。没有行内高亮（arc:Markdown 不暴露分词），至少给出前后文。</summary>
    private static string? BuildSnippet(MessageViewModel message, string keyword)
    {
        if (keyword.Length == 0)
        {
            return null;
        }

        foreach (var text in SearchableTexts(message))
        {
            var index = text.IndexOf(keyword, StringComparison.OrdinalIgnoreCase);
            if (index < 0)
            {
                continue;
            }

            var start = Math.Max(0, index - 16);
            var end = Math.Min(text.Length, index + keyword.Length + 26);
            var slice = text[start..end].ReplaceLineEndings(" ").Trim();

            return (start > 0 ? "…" : string.Empty)
                   + slice
                   + (end < text.Length ? "…" : string.Empty);
        }

        return null;
    }

    /// <summary>能被搜到的东西：用户原话、助手正文、工具那一行和它的结果。</summary>
    private static IEnumerable<string> SearchableTexts(MessageViewModel message)
    {
        switch (message)
        {
            case UserMessageViewModel user:
                if (!string.IsNullOrWhiteSpace(user.Text))
                {
                    yield return user.Text;
                }

                foreach (var paste in user.Pastes)
                {
                    if (!string.IsNullOrWhiteSpace(paste.Text))
                    {
                        yield return paste.Text;
                    }
                }

                break;

            case AssistantMessageViewModel assistant:
                if (!string.IsNullOrWhiteSpace(assistant.Text))
                {
                    yield return assistant.Text;
                }

                foreach (var tool in assistant.Tools)
                {
                    if (!string.IsNullOrWhiteSpace(tool.Summary))
                    {
                        yield return tool.Summary;
                    }

                    if (!string.IsNullOrWhiteSpace(tool.Result))
                    {
                        yield return tool.Result!;
                    }
                }

                break;

            case NoticeMessageViewModel notice when !string.IsNullOrWhiteSpace(notice.Text):
                yield return notice.Text;
                break;
        }
    }


    public event EventHandler<bool>? ScrollToEndRequested;

    [ObservableProperty]
    private bool isBusy;

    /// <summary>
    /// 运行中不让改提问：改了要截断后面几轮，会和正在跑的这一轮抢同一个会话。
    /// 跑完立刻恢复，用户回头发现上一句打错了还能救。
    /// </summary>
    partial void OnIsBusyChanged(bool value) => RefreshMessageEditability();

    private void RefreshMessageEditability()
    {
        var canEdit = !IsBusy && !IsDiscarded;

        foreach (var message in Messages.OfType<UserMessageViewModel>())
        {
            message.CanEdit = canEdit;
        }
    }

    [ObservableProperty]
    private string statusText = "就绪";

    /// <summary>
    /// 本轮用时。跑的时候每秒跳一次，跑完停下并保留最终值——
    /// 以前只有「正在回复…」这类状态词，等了两分钟不知道到底是在想还是卡住了。
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasRunClock))]
    private string? runClockText;

    public bool HasRunClock => !string.IsNullOrEmpty(RunClockText);

    private DispatcherTimer? _runClockTimer;
    private DateTimeOffset _runStartedAt;

    private void StartRunClock()
    {
        _runStartedAt = DateTimeOffset.Now;
        TickRunClock();

        _runClockTimer?.Stop();
        _runClockTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _runClockTimer.Tick += (_, _) => TickRunClock();
        _runClockTimer.Start();
    }

    private void TickRunClock()
        => RunClockText = FormatDuration(DateTimeOffset.Now - _runStartedAt);

    /// <summary>停下计时并定格成「用时 x」。</summary>
    private void StopRunClock()
    {
        _runClockTimer?.Stop();
        _runClockTimer = null;

        if (_runStartedAt == default)
        {
            return;
        }

        RunClockText = "用时 " + FormatDuration(DateTimeOffset.Now - _runStartedAt);
        _runStartedAt = default;
    }

    private static string FormatDuration(TimeSpan span)
    {
        var seconds = Math.Max(0, (int)span.TotalSeconds);
        if (seconds < 60)
        {
            return $"{seconds}s";
        }

        if (seconds < 3600)
        {
            return $"{seconds / 60}m{seconds % 60:00}s";
        }

        return $"{seconds / 3600}h{seconds % 3600 / 60:00}m";
    }

    // ---- 用量 ----

    /// <summary>本任务累计输入 / 输出 token。只看单条气泡，回答不了「这活一共花了多少」。</summary>
    public long SessionInputTokens => Session.Entries.Sum(entry => entry.InputTokens);

    public long SessionOutputTokens => Session.Entries.Sum(entry => entry.OutputTokens);

    public int SessionTurnCount => Session.Entries.Count(entry => entry.Kind == ChatEntryKind.Assistant);

    /// <summary>页头副标题尾巴上的那一小截：没有用量时整段不出现。</summary>
    public string UsageText
    {
        get
        {
            var total = SessionInputTokens + SessionOutputTokens;
            return total <= 0 ? string.Empty : $"累计 {FormatTokens(total)}";
        }
    }

    public string UsageHint
        => SessionInputTokens + SessionOutputTokens <= 0
            ? "本任务还没有用量记录"
            : $"本任务累计：输入 {SessionInputTokens:N0} · 输出 {SessionOutputTokens:N0} token"
              + $"（{SessionTurnCount} 轮回复）。单条的用量挂在每条回复下面。";

    private static string FormatTokens(long value)
        => value >= 1_000_000
            ? $"{value / 1_000_000d:0.##}M"
            : value >= 1000 ? $"{value / 1000d:0.#}k" : value.ToString();

    /// <summary>一轮跑完补上这笔账，页头副标题跟着换。</summary>
    private void RefreshUsage()
    {
        OnPropertyChanged(nameof(SessionInputTokens));
        OnPropertyChanged(nameof(SessionOutputTokens));
        OnPropertyChanged(nameof(SessionTurnCount));
        OnPropertyChanged(nameof(UsageText));
        OnPropertyChanged(nameof(UsageHint));
        OnPropertyChanged(nameof(HeaderSubtitle));
    }

    /// <summary>
    /// 一次性回执（导出成功之类）。页头那颗胶囊只放运行状态——
    /// 以前导出完标题会一直写着「已导出」，直到下一轮才被覆盖，读起来像状态坏了。
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasToast))]
    private string? toastText;

    public bool HasToast => !string.IsNullOrWhiteSpace(ToastText);

    public string ToastActionLabel => "打开所在文件夹";

    /// <summary>回执上那个动作要打开的位置。</summary>
    private string? _toastTarget;

    private DispatcherTimer? _toastTimer;

    private void ShowToast(string text, string? target)
    {
        ToastText = text;
        _toastTarget = target;

        _toastTimer?.Stop();
        _toastTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(9) };
        _toastTimer.Tick += (_, _) => ClearToast();
        _toastTimer.Start();
    }

    private void ClearToast()
    {
        _toastTimer?.Stop();
        _toastTimer = null;
        ToastText = null;
        _toastTarget = null;
    }

    [RelayCommand]
    private void OpenToastTarget()
    {
        if (!string.IsNullOrWhiteSpace(_toastTarget))
        {
            Ui.RevealInExplorer(_toastTarget);
        }
    }

    [RelayCommand]
    private void DismissToast() => ClearToast();

    [RelayCommand]
    private void Back() => _host.OpenHome();

    [RelayCommand]
    private void Stop()
    {
        _cts?.Cancel();
        _runtime.Abort(Session.Id);
        StatusText = "正在停止…";

        // 停止是明确的"不要继续"，排在后面的消息也不该再自己发出去。
        var dropped = DropQueuedPrompts();
        if (dropped > 0)
        {
            Messages.Add(new NoticeMessageViewModel($"已停止，排队的 {dropped} 条消息没有发送。"));
            RequestScroll(true);
        }
    }

    /// <summary>
    /// 关窗前调用：把当前流式输出的正文同步写回存档。
    /// 正常收尾在 RunPromptAsync 的 finally 里，但那个 finally 是异步的——进程退出不会等它。
    /// 这里先把已经生成的内容落到盘上，再让调用方去停。
    /// </summary>
    public void FlushPartialForShutdown()
    {
        if (_activeEntry is not { } entry)
        {
            return;
        }

        var assistant = _activeAssistant;
        if (assistant is not null)
        {
            entry.Text = assistant.Text;
            entry.Reasoning = assistant.Reasoning;
            entry.Model = assistant.Model ?? entry.Model;
            entry.InputTokens = assistant.InputTokens;
            entry.OutputTokens = assistant.OutputTokens;
        }

        // 这一轮确定跑不完了，存档里标成被停止：重开时不会显示成「完成」
        entry.Stopped = true;
        _flushedForShutdown = true;
        Session.UpdatedAt = DateTimeOffset.Now;
        _host.SaveSessionNow(Session);
    }

    /// <summary>生成期间按了发送：按先后顺序记下来，本轮结束后一条一条接着发。</summary>
    private void OnQueueRequested(object? sender, PromptRequest request)    {
        _queuedPrompts.Add(request);
        UpdateQueueHint();
    }

    private void OnQueueCancelled(object? sender, EventArgs e)
    {
        _queuedPrompts.Clear();
        UpdateQueueHint();
    }

    /// <summary>提示条上写清楚排了几条、最后一条是什么；只有一条时保持原来的写法。</summary>
    private void UpdateQueueHint()
    {
        Composer.QueuedCount = _queuedPrompts.Count;

        if (_queuedPrompts.Count == 0)
        {
            Composer.QueuedHint = null;
            return;
        }

        var preview = Preview(_queuedPrompts[^1]);
        Composer.QueuedHint = _queuedPrompts.Count == 1
            ? $"已排队：{preview}"
            : $"已排队 {_queuedPrompts.Count} 条 · 最后一条：{preview}";
    }

    private static string Preview(PromptRequest request)
    {
        var flat = (request.Text ?? string.Empty).ReplaceLineEndings(" ").Trim();
        if (flat.Length == 0 && request.Pastes is { Count: > 0 })
        {
            flat = request.Pastes[0].Text.ReplaceLineEndings(" ").Trim();
        }

        if (flat.Length == 0)
        {
            return "（图片）";
        }

        return flat.Length <= 24 ? flat : flat[..24] + "…";
    }

    /// <summary>丢掉全部排队内容，返回丢掉几条。</summary>
    private int DropQueuedPrompts()
    {
        var count = _queuedPrompts.Count;
        if (count == 0)
        {
            return 0;
        }

        _queuedPrompts.Clear();
        UpdateQueueHint();
        return count;
    }

    public async Task SendPromptAsync(string text)
        => await SendPromptAsync(PromptRequest.Plain(text));

    public async Task SendPromptAsync(PromptRequest request)
    {
        var text = request.Text?.Trim() ?? string.Empty;
        var hasPayload = text.Length > 0
            || request.HasPastes
            || request.HasImages
            || request.Attachments.Count > 0;
        if (IsBusy || !hasPayload)
        {
            return;
        }

        await RunPromptAsync(request with { Text = text }, addUserMessage: true);

        // 这一轮结束，按排队顺序接着发。已经删掉的任务不再往下跑。
        if (IsDiscarded || _queuedPrompts.Count == 0)
        {
            return;
        }

        var queued = _queuedPrompts[0];
        _queuedPrompts.RemoveAt(0);
        UpdateQueueHint();

        // 上一轮是失败结束的（401、断网），这时候再发也只会再失败一次，
        // 反而把用户排队的消息烧掉。全部还回输入框，让他决定。
        if (_lastRunFailed)
        {
            var restored = new List<PromptRequest> { queued };
            restored.AddRange(_queuedPrompts);
            _queuedPrompts.Clear();
            UpdateQueueHint();

            var queuedText = string.Join(
                Environment.NewLine + Environment.NewLine,
                restored.Select(item => item.Text).Where(item => !string.IsNullOrWhiteSpace(item)));

            if (!string.IsNullOrWhiteSpace(queuedText))
            {
                Composer.Text = string.IsNullOrWhiteSpace(Composer.Text)
                    ? queuedText
                    : Composer.Text.TrimEnd() + Environment.NewLine + Environment.NewLine + queuedText;
            }

            foreach (var paste in restored.SelectMany(item => item.Pastes ?? []))
            {
                Composer.AddExistingPaste(paste);
            }

            Messages.Add(new NoticeMessageViewModel($"上一轮没有跑完，排队的 {restored.Count} 条已放回输入框。"));
            RequestScroll(true);
            Composer.RequestFocus();
            return;
        }

        await SendPromptAsync(queued);
    }

    /// <summary>
    /// 需要用户点头的动作（目前只有「重跑会删掉后面几轮」）走这里。
    /// VM 不认识窗口，由 ChatView 把弹窗接上；没接的时候按「不确认」处理，宁可不删。
    /// </summary>
    public Func<string, string, string, bool, Task<bool>>? ConfirmAsync { get; set; }

    /// <summary>
    /// 从某条回复重来：截掉它和它后面的一切，用同一轮的用户提问重跑。
    /// 重试挂在回复下面，点哪条就从哪轮开始，而不是永远重跑最后一轮。
    /// </summary>
    private async Task RetryFromAsync(AssistantMessageViewModel message)
    {
        if (IsBusy)
        {
            return;
        }

        var messageIndex = Messages.IndexOf(message);
        if (messageIndex < 0)
        {
            return;
        }

        var userIndex = -1;
        for (var i = messageIndex; i >= 0; i--)
        {
            if (Messages[i] is UserMessageViewModel)
            {
                userIndex = i;
                break;
            }
        }

        if (userIndex < 0)
        {
            return;
        }

        // 只有「这条之后还有提问」时才会真的丢东西，这时候才拦一下。
        // 最后一条回复的重试是无损的，弹窗只会变成纯摩擦。
        var laterTurns = Messages.Skip(userIndex + 1).Count(item => item is UserMessageViewModel);
        if (laterTurns > 0)
        {
            if (ConfirmAsync is null)
            {
                return;
            }

            var confirmed = await ConfirmAsync(
                "从这里重跑？",
                $"会先删掉这条提问之后的 {laterTurns} 轮对话，再重新回答。删掉的内容不能恢复。",
                "重跑并删除",
                true);

            if (!confirmed)
            {
                return;
            }
        }

        var userMessage = (UserMessageViewModel)Messages[userIndex];
        var prompt = new PromptRequest(userMessage.Text, userMessage.Attachments, userMessage.SourceImages, userMessage.Pastes);

        // 用户消息和 Session.Entries 里的 User 条目严格一一对应（提示条只进消息流不进存档），
        // 所以按「第几轮提问」定位要截断的存档位置，比按消息下标找更稳。
        var turn = Messages.Take(userIndex + 1).Count(item => item is UserMessageViewModel) - 1;
        var entryIndex = FindUserEntryIndex(turn);
        if (entryIndex < 0)
        {
            return;
        }

        if (Session.Entries.Count > entryIndex + 1)
        {
            Session.Entries.RemoveRange(entryIndex + 1, Session.Entries.Count - entryIndex - 1);
        }

        while (Messages.Count > userIndex + 1)
        {
            Messages.RemoveAt(Messages.Count - 1);
        }

        // 截到一条不剩时这条任务又变成「没开口」，工作区重新跟着选择走
        SyncComposerWorkspacePin();

        // 命中的消息已经被删掉了：不重算的话，查找条上的「共 N 条」还挂着不存在的那几轮
        if (IsSearchOpen && !string.IsNullOrWhiteSpace(SearchQuery))
        {
            RebuildSearchHits(SearchQuery);
        }

        await RunPromptAsync(prompt, addUserMessage: false);
    }

    /// <summary>第 <paramref name="turn"/> 次提问（从 0 数）在存档里的位置。找不到返回 -1。</summary>
    private int FindUserEntryIndex(int turn)
    {
        for (var i = 0; i < Session.Entries.Count; i++)
        {
            if (Session.Entries[i].Kind != ChatEntryKind.User)
            {
                continue;
            }

            if (turn-- == 0)
            {
                return i;
            }
        }

        return -1;
    }

    /// <summary>
    /// 改一条已经发出去的提问，从这句重来。
    /// 后面几轮都是基于旧问题答的，留着只会让人对不上号，所以一并截掉——
    /// 和重试共用同一套截断，两种操作在存档里的结果才一致。
    /// </summary>
    private async Task EditAndResendAsync(UserMessageViewModel message, string newText)
    {
        if (IsBusy)
        {
            // 编辑框已经收起来了，不说一句的话用户会以为改动丢了
            ShowToast("这一轮还在跑，等它结束再改。", null);
            return;
        }

        var messageIndex = Messages.IndexOf(message);
        if (messageIndex < 0)
        {
            return;
        }

        var turn = Messages.Take(messageIndex + 1).Count(item => item is UserMessageViewModel) - 1;
        var entryIndex = FindUserEntryIndex(turn);
        if (entryIndex < 0)
        {
            return;
        }

        // 这一轮之后还有提问才会真丢东西，和重试一样先问一句
        var laterTurns = Messages.Skip(messageIndex + 1).Count(item => item is UserMessageViewModel);
        if (laterTurns > 0)
        {
            if (ConfirmAsync is null)
            {
                return;
            }

            var confirmed = await ConfirmAsync(
                "改完要重发，后面的会删掉",
                $"这条提问之后还有 {laterTurns} 轮对话，重发会先把它们删掉。删掉的内容不能恢复。",
                "改了重发",
                true);

            if (!confirmed)
            {
                // 用户取消了，把气泡恢复成原文，别停在编辑态
                message.CancelEditCommand.Execute(null);
                return;
            }
        }

        var prompt = new PromptRequest(newText, message.Attachments, message.SourceImages, message.Pastes);

        // 这条提问本身也要重写，所以从它开始删（不是从下一条）
        if (Session.Entries.Count > entryIndex)
        {
            Session.Entries.RemoveRange(entryIndex, Session.Entries.Count - entryIndex);
        }

        while (Messages.Count > messageIndex)
        {
            Messages.RemoveAt(Messages.Count - 1);
        }

        SyncComposerWorkspacePin();

        // 命中的消息已经被删掉了，查找条上的「共 N 条」要重算
        if (IsSearchOpen && !string.IsNullOrWhiteSpace(SearchQuery))
        {
            RebuildSearchHits(SearchQuery);
        }

        await RunPromptAsync(prompt, addUserMessage: true);
    }

    /// <summary>
    /// 接着一条被停掉的回复继续写：不新增用户消息、不新增气泡，让同一条回复往下长。
    /// 只允许最后一条——改中间那条会把后面的内容全冲掉。
    /// </summary>
    private async Task ContinueFromAsync(AssistantMessageViewModel message)
    {
        if (IsBusy || !message.IsStopped)
        {
            return;
        }

        if (!ReferenceEquals(LastMeaningfulMessage(), message))
        {
            return;
        }

        // 这句话不写进消息流，也不写进存档：用户没有真的提问，只是让模型接着写。
        var instruction = new PromptRequest(
            "接着上面没写完的部分继续，不要重复已经写过的内容，也不要重新开头。",
            []);

        await RunPromptAsync(instruction, addUserMessage: false, continuation: message);
    }

    /// <summary>
    /// 跑一轮。<paramref name="continuation"/> 非空表示「接着这条回复继续写」：
    /// 不新增用户消息、不新增气泡，把新内容追加到同一个 AssistantMessageViewModel 上。
    /// </summary>
    private async Task RunPromptAsync(PromptRequest input, bool addUserMessage, AssistantMessageViewModel? continuation = null)
    {
        IsBusy = true;
        Composer.IsBusy = true;
        StatusText = "正在准备…";
        StartRunClock();

        // 上一轮留下的「改后自动放行」不跨轮生效
        _pendingCorrectedArguments = null;

        // 这一轮用开始时的权限快照（定时任务可以带专用档位）。生成中再切档位，要等到下一轮。
        _runStartPermission = EffectivePermission;
        _pendingPermission = null;
        Composer.PermissionPendingNextRun = false;

        AssistantMessageViewModel? assistant = continuation;
        ChatEntry? assistantEntry = null;
        var stopReason = AgentStopReason.Completed;
        var failed = false;

        try
        {
            if (continuation is null)
            {
                if (addUserMessage)
                {
                    Session.Entries.Add(new ChatEntry
                    {
                        Kind = ChatEntryKind.User,
                        Text = input.Text,
                        Attachments = [.. input.Attachments],
                        Images = [.. input.Images ?? []],
                        Pastes = [.. input.Pastes ?? []],
                    });

                    var userBubble = new UserMessageViewModel(input.Text, input.Attachments, input.Images, input.Pastes);
                    userBubble.EditRequested = text => EditAndResendAsync(userBubble, text);
                    userBubble.CanEdit = !IsBusy;
                    Messages.Add(userBubble);

                    if (Session.Entries.Count(entry => entry.Kind == ChatEntryKind.User) == 1)
                    {
                        var titleSource = string.IsNullOrWhiteSpace(input.Text)
                            ? input.Pastes?.FirstOrDefault()?.Text ?? string.Empty
                            : input.Text;
                        Session.Title = SessionText.BuildTitle(titleSource);
                        OnPropertyChanged(nameof(Title));

                        // 第一句话落下来就把任务写进侧栏，不等这一轮跑完：
                        // 模型还在流的时候侧栏里本来什么都没有，用户会以为任务没建成；
                        // 而且整轮跑完才写文件的话，中途关掉应用这条任务就没了。
                        await _host.RegisterSessionAsync(Session);
                    }
                }

                assistantEntry = new ChatEntry
                {
                    Kind = ChatEntryKind.Assistant,
                    Model = _settings.Current.Model,
                };
                Session.Entries.Add(assistantEntry);

                assistant = new AssistantMessageViewModel
                {
                    ScrollRequested = () => RequestScroll(false),
                };
                // 重试要能定位到自己这一轮，所以先把实例建好再把回调挂上去
                assistant.RetryRequested = () => RetryFromAsync(assistant);
                assistant.ContinueRequested = () => ContinueFromAsync(assistant);
                Messages.Add(assistant);
            }
            else
            {
                // 继续写：沿用原来那条助手条目，跑完把整段文字一次性写回去，存档里仍是一条回复
                assistantEntry = Session.Entries.LastOrDefault(entry => entry.Kind == ChatEntryKind.Assistant);
                if (assistantEntry is null)
                {
                    // 理论上不会发生；真碰上了也别让工具事件往 null 上写
                    assistantEntry = new ChatEntry { Kind = ChatEntryKind.Assistant, Model = _settings.Current.Model };
                    Session.Entries.Add(assistantEntry);
                }

                assistant!.Resume();
            }

            // 两个分支都保证条目已建好：收窄成非空别名，后面几百行事件处理不必逐个判空。
            // catch / finally 可能在初始化完成前进入，那里仍用可为 null 的 assistantEntry。
            ChatEntry entry = assistantEntry
                ?? throw new InvalidOperationException("助手条目未初始化");

            // 记下这一轮的落点：关窗时用它把已经流出来的半截回复同步写进存档
            _activeEntry = entry;
            _activeAssistant = assistant;

            // addUserMessage=false（重试）时，最后一条也是这次要重发的 user，一并排除；
            // 继续写则保留半截回复，模型得看见自己写到哪儿了。
            var historyEntries = continuation is null
                ? Session.Entries.Take(Session.Entries.Count - 1).ToList()
                : Session.Entries.ToList();

            var request = new AgentRunRequest(
                Session.Id,
                BuildModelPrompt(input.Text, input.Attachments, input.Pastes),
                BuildHistory(historyEntries),
                Session.Mode,
                EffectivePermission,
                Session.WorkspacePath,
                new ChatApprovalGate(this),
                input.Images,
                RunConfig?.ModelProfileId);

            _cts?.Dispose();
            _cts = new CancellationTokenSource();

            await foreach (var @event in _runtime.RunAsync(request, _cts.Token))
            {
                switch (@event)
                {
                    case AgentStreamEvent.RunStarted started:
                        StatusText = $"正在连接 {started.Model}…";
                        assistant.Model = started.Model;
                        break;

                    case AgentStreamEvent.TextDelta delta:
                        assistant.AppendText(delta.Delta);
                        StatusText = "正在回复…";
                        if (!IsAtBottom)
                        {
                            FloatingHint = "有新内容，点这里回到底部";
                        }

                        break;

                    case AgentStreamEvent.ThinkingDelta thinking:
                        assistant.AppendReasoning(thinking.Delta);
                        StatusText = "正在思考…";
                        break;

                    case AgentStreamEvent.ToolStarted toolStarted:
                    {
                        entry.ToolCalls.Add(new ToolCallRecord
                        {
                            Id = toolStarted.CallId,
                            Name = toolStarted.Name,
                            Label = toolStarted.Label,
                            Arguments = toolStarted.Arguments,
                        });

                        // 计划不是一次工具调用，是给用户看的进度：不占一行工具卡，直接换成清单
                        if (string.Equals(toolStarted.Name, PlanToolName, StringComparison.Ordinal))
                        {
                            ApplyPlan(assistant, entry, toolStarted.Arguments);
                            StatusText = "正在更新计划…";
                            break;
                        }

                        var tool = new ToolCallViewModel(
                            toolStarted.CallId,
                            toolStarted.Name,
                            toolStarted.Label,
                            toolStarted.Arguments,
                            message => ShowToast(message, null));
                        assistant.Tools.Add(tool);

                        StatusText = $"正在执行「{toolStarted.Label}」…";
                        RequestScroll(false);
                        break;
                    }

                    case AgentStreamEvent.ToolFinished toolFinished:
                    {
                        var tool = assistant.Tools.FirstOrDefault(item => item.Id == toolFinished.CallId);
                        tool?.Finish(toolFinished.Result, toolFinished.IsError, toolFinished.DurationMs);

                        var record = entry.ToolCalls.FirstOrDefault(item => item.Id == toolFinished.CallId);
                        if (record is not null)
                        {
                            record.Result = toolFinished.Result;
                            record.IsError = toolFinished.IsError;
                            record.DurationMs = toolFinished.DurationMs;
                        }

                        StatusText = toolFinished.IsError ? "工具执行失败，继续处理…" : "工具执行完成，继续处理…";
                        RequestScroll(false);
                        break;
                    }

                    // 文件改动由运行时采集好送上来，界面只负责记下来给面板显示
                    case AgentStreamEvent.FileChanged fileChanged:
                        AddArtifact(fileChanged.Change, entry);
                        break;

                    case AgentStreamEvent.RunCompleted completed:
                    {
                        stopReason = completed.StopReason;
                        assistant.Model = completed.Model ?? assistant.Model;
                        assistant.InputTokens = completed.InputTokens;
                        assistant.OutputTokens = completed.OutputTokens;
                        ContextTokens = completed.InputTokens + completed.OutputTokens;
                        entry.Model = assistant.Model;
                        entry.InputTokens = completed.InputTokens;
                        entry.OutputTokens = completed.OutputTokens;

                        if (!string.IsNullOrWhiteSpace(completed.Error))
                        {
                            SetError(assistant, entry, completed.Error);
                            failed = true;
                        }

                        if (completed.StopReason == AgentStopReason.Aborted && string.IsNullOrWhiteSpace(assistant.Error))
                        {
                            // 用户按停不是故障：走中性提示，不套危险色。
                            assistant.IsStopped = true;
                            entry.Stopped = true;
                        }
                        else if (completed.StopReason == AgentStopReason.Length)
                        {
                            SetError(assistant, entry, "回复达到长度上限，已截断。");
                        }

                        break;
                    }

                    case AgentStreamEvent.RunFailed runFailed:
                        SetError(assistant, entry, runFailed.Message);
                        failed = true;
                        StatusText = "运行失败";
                        break;
                }
            }
        }
        catch (OperationCanceledException)
        {
            stopReason = AgentStopReason.Aborted;
            if (assistant is not null)
            {
                assistant.IsStopped = true;
            }
        }
        catch (Exception ex)
        {
            if (assistant is not null)
            {
                SetError(assistant, assistantEntry, ex.Message);
            }

            failed = true;
            StatusText = "运行失败";
        }
        finally
        {
            if (assistant is not null)
            {
                // 按停时 ToolFinished 不会再来。不在这里收尾的话，那一行会永远写着「运行中」，
                // 而用户刚按完停止，正盯着屏幕看它到底停没停。
                foreach (var tool in assistant.Tools.Where(item => item.IsRunning))
                {
                    tool.Abort();

                    var record = assistantEntry?.ToolCalls.FirstOrDefault(item => item.Id == tool.Id);
                    if (record is not null)
                    {
                        record.Aborted = true;
                        record.DurationMs = tool.DurationMs;
                    }
                }

                assistant.Complete();
                if (!assistant.HasText && !assistant.HasTools && assistant.Error is null)
                {
                    if (stopReason == AgentStopReason.Aborted)
                    {
                        assistant.IsStopped = true;
                    }
                    else
                    {
                        SetError(assistant, assistantEntry, "模型没有返回内容。");
                    }
                }
            }

            if (assistantEntry is not null)
            {
                assistantEntry.Text = assistant?.Text ?? string.Empty;
                assistantEntry.Reasoning = assistant?.Reasoning;
                assistantEntry.Error = assistant?.Error;
                assistantEntry.Stopped = _flushedForShutdown || (assistant?.IsStopped ?? false);
                assistantEntry.Model = assistant?.Model ?? assistantEntry.Model;
                assistantEntry.InputTokens = assistant?.InputTokens ?? 0;
                assistantEntry.OutputTokens = assistant?.OutputTokens ?? 0;
            }

            Session.UpdatedAt = DateTimeOffset.Now;
            _lastRunFailed = failed || !string.IsNullOrWhiteSpace(assistant?.Error);
            StopRunClock();
            RefreshUsage();
            IsBusy = false;
            Composer.IsBusy = false;

            // 第一轮跑完，「还没开口」变成「钉在这个目录」：胶囊从此跟任务走，不再跟设置走
            SyncComposerWorkspacePin();

            // 生成中切过权限：这一轮按旧档位跑完了，现在把「已生效」补上。
            Composer.PermissionPendingNextRun = false;
            if (_pendingPermission is { } pending)
            {
                _pendingPermission = null;
                if (pending != _runStartPermission)
                {
                    Messages.Add(new NoticeMessageViewModel(PermissionNoticeText(pending)));
                    RequestScroll(true);
                }
            }

            StatusText = failed
                ? "运行失败"
                : stopReason == AgentStopReason.Aborted ? "已停止" : "完成";
            if (IsAtBottom)
            {
                FloatingHint = null;
            }

            // 跑了十分钟的任务不该让用户自己回来发现跑完了。窗口不在前台时靠这个闪任务栏。
            if (!IsDiscarded)
            {
                RunFinished?.Invoke(this, new ChatRunFinishedEventArgs(Session.Id, Title, failed));
            }

            RequestScroll(false);

            // 任务已经被删了就别再写回去，否则删掉的任务会自己回来
            if (IsDiscarded)
            {
                StatusText = "已删除";
            }
            else
            {
                try
                {
                    await _host.SaveSessionAsync(Session);
                }
                catch (Exception ex)
                {
                    StatusText = "会话保存失败：" + ex.Message;
                }
            }

            // 这一轮已经完整收尾，关窗时不用再抢救了
            _activeEntry = null;
            _activeAssistant = null;
            _flushedForShutdown = false;
        }
    }

    /// <summary>
    /// 仅用于 --screenshot：摆出「这一轮已经跑了一会儿」的页头，检查状态词旁边的计时。
    /// 真跑一轮才有这个状态，截图里没有模型可调，只能这样摆。
    /// </summary>
    public void ShowDemoRunning()
    {
        StatusText = "正在执行「执行命令」…";
        RunClockText = "1m23s";
        Composer.IsBusy = true;
    }

    /// <summary>
    /// 仅用于 --screenshot：摆一条导出回执。真实导出要经过系统另存为对话框，截不到这一条。
    /// </summary>
    public void ShowDemoToast()
    {
        var target = string.IsNullOrWhiteSpace(_settings.Current.WorkspacePath)
            ? Path.GetTempPath()
            : _settings.Current.WorkspacePath;

        ShowToast("已导出 整理电脑配置清单.md", target);
    }

    /// <summary>
    /// 仅用于 --screenshot：把最后一条提问摆进编辑态，检查输入框和两个按钮的版式。
    /// 真实交互要点「编辑」才会出现。
    /// </summary>
    public void ShowDemoMessageEdit()
    {
        if (Messages.OfType<UserMessageViewModel>().LastOrDefault() is not { } message)
        {
            return;
        }

        message.CanEdit = true;
        message.StartEditCommand.Execute(null);
    }

    /// <summary>
    /// 仅用于 --screenshot：把产物面板摆出来，并展开第一条的逐行差异。
    /// 真实运行时要等工具真的改过文件才会有内容，截图里没有工具可跑。
    /// </summary>
    public void ShowDemoArtifacts()
    {
        if (!HasArtifacts)
        {
            return;
        }

        _artifactPanelDismissed = false;
        IsArtifactPanelOpen = true;
        ResultsTab = "artifacts";
        LoadWorkspaceFiles();

        if (AppLaunchOptions.ResultsFilesTab)
        {
            ResultsTab = "files";
        }

        if (Artifacts.FirstOrDefault() is { } first)
        {
            first.IsExpanded = true;
        }
    }

    /// <summary>
    /// 仅用于 --screenshot：摆一张待确认的授权卡，检查快捷键提示和按钮版式。
    /// <paramref name="edited"/> 为 true 时顺便把参数改成「用户改过」的样子，
    /// 用来检查主按钮切换（允许一次 → 按修改重试）和「还原」入口。
    /// </summary>
    public void AddDemoApproval(bool edited = false)
    {
        var card = new ApprovalMessageViewModel(
            "run_command",
            "执行命令",
            "{\n  \"command\": \"dotnet build\"\n}",
            "run_command 会用 shell 执行命令，需要你确认。",
            _ => { });

        if (edited)
        {
            card.EditedArguments = "{\n  \"command\": \"dotnet build -c Release\"\n}";
        }

        Messages.Add(card);
        RequestScroll(true);
    }

    private void LoadEntries()
    {
        foreach (var entry in Session.Entries)
        {
            switch (entry.Kind)
            {
                case ChatEntryKind.User:
                    ResolveAttachmentPaths(entry);

                    var restoredBubble = new UserMessageViewModel(entry.Text, entry.Attachments, entry.Images, entry.Pastes)
                    {
                        CreatedAt = entry.CreatedAt,
                    };
                    restoredBubble.EditRequested = text => EditAndResendAsync(restoredBubble, text);
                    restoredBubble.CanEdit = !IsBusy;
                    Messages.Add(restoredBubble);
                    break;

                case ChatEntryKind.Assistant:
                {
                    var assistant = new AssistantMessageViewModel
                    {
                        CreatedAt = entry.CreatedAt,
                        Model = entry.Model,
                        InputTokens = entry.InputTokens,
                        OutputTokens = entry.OutputTokens,
                        Error = entry.Error,
                        ScrollRequested = () => RequestScroll(false),
                    };
                    assistant.RetryRequested = () => RetryFromAsync(assistant);
                    assistant.ContinueRequested = () => ContinueFromAsync(assistant);
                    assistant.SetPersisted(entry.Text, entry.Reasoning);
                    assistant.IsStopped = entry.Stopped;

                    // 重开旧任务时把上次的计划接回来，用户能看到它做到哪一步了。
                    // 旧存档没有这个字段，反序列化出来是 null。
                    if (entry.Plan is { Count: > 0 })
                    {
                        assistant.SetPlan(entry.Plan);
                    }

                    // 存档里只有原始报错，分类和按钮要在这里补回来
                    if (!string.IsNullOrWhiteSpace(entry.Error))
                    {
                        SetError(assistant, null, entry.Error!);
                    }

                    foreach (var record in entry.ToolCalls)
                    {
                        var tool = new ToolCallViewModel(
                            record.Id,
                            record.Name,
                            record.Label,
                            record.Arguments,
                            message => ShowToast(message, null));
                        tool.Finish(record.Result, record.IsError, record.DurationMs);

                        // 重新打开会话时也要记得这一轮是被停掉的，不能显示成「完成」
                        if (record.Aborted)
                        {
                            tool.MarkAborted(record.DurationMs);
                        }

                        assistant.Tools.Add(tool);
                    }

                    Messages.Add(assistant);
                    break;
                }

                case ChatEntryKind.Notice:
                    Messages.Add(new NoticeMessageViewModel(entry.Text));
                    break;
            }
        }

        // 打开旧会话时把水位接上，别让用户以为这条会话是空的
        ContextTokens = Session.Entries.LastOrDefault(entry => entry.Kind == ChatEntryKind.Assistant) is { } latest
            ? latest.InputTokens + latest.OutputTokens
            : 0;

        RebuildArtifacts();
    }

    /// <summary>
    /// 旧存档只记了相对路径。打开会话时补一次绝对路径，
    /// 否则「在资源管理器中显示」只能靠当前进程目录去猜。
    /// </summary>
    private void ResolveAttachmentPaths(ChatEntry entry)
    {
        if (entry.Attachments.Count == 0)
        {
            return;
        }

        foreach (var attachment in entry.Attachments)
        {
            if (!string.IsNullOrWhiteSpace(attachment.FullPath) || string.IsNullOrWhiteSpace(attachment.Path))
            {
                continue;
            }

            var candidate = Path.IsPathRooted(attachment.Path)
                ? attachment.Path
                : Path.Combine(PlainWorkspace.Resolve(Session.WorkspacePath), attachment.Path);

            if (File.Exists(candidate))
            {
                attachment.FullPath = candidate;
            }
        }
    }

    private static IReadOnlyList<HistoryTurn> BuildHistory(IEnumerable<ChatEntry> entries)    {
        var history = new List<HistoryTurn>();
        foreach (var entry in entries)
        {
            if (entry.Kind == ChatEntryKind.User)
            {
                // 历史轮次不再重复注入工作模式：模式只对这一次提问生效，
                // 每轮都塞一遍会白烧 token，还容易让模型以为模式中途变过。
                // 只有卡片、没有短句时 Text 是空的，正文在 Pastes 里，不能整轮丢掉。
                var composed = PromptComposer.Compose(entry.Text, entry.Attachments, pastes: entry.Pastes);
                if (string.IsNullOrWhiteSpace(composed))
                {
                    continue;
                }

                history.Add(HistoryTurn.User(composed));
            }
            else if (entry.Kind == ChatEntryKind.Assistant && !string.IsNullOrWhiteSpace(entry.Text))
            {
                history.Add(HistoryTurn.Assistant(entry.Text));
            }
        }

        return history;
    }

    /// <summary>
    /// 把引用的资料拼进发给模型的文本。气泡里只显示用户原话——
    /// 几千字的文档塞进用户消息，界面就没法看了。
    /// </summary>
    private string BuildModelPrompt(
        string text,
        IReadOnlyList<ChatAttachment> attachments,
        IReadOnlyList<PastedText>? pastes)
        => PromptComposer.Compose(
            text,
            attachments,
            mode: Session.Mode,
            style: WorkStyleText.Normalize(_settings.Current.WorkStyle),
            expertDirective: RunConfig?.ExpertDirective ?? _host.ActiveExpertDirective,
            pastes: pastes);

    private void RequestScroll(bool force) => ScrollToEndRequested?.Invoke(this, force);

    private void OnMessagesChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        OnPropertyChanged(nameof(HasMessages));
        OnPropertyChanged(nameof(ShowEmptyState));
        RefreshContinueAvailability();
        RefreshDateHeaders();

        var addedUserMessage = e.NewItems?.OfType<UserMessageViewModel>().Any() == true;
        RequestScroll(addedUserMessage);

        // 不在这里重算命中：回复流式输出时每加一张工具卡都重算，会把用户正在看的那一处
        // 拽回第一处。查找结果按用户按下的一刻为准，改关键词才刷新。
    }

    /// <summary>
    /// 「继续」只挂在最后一条消息上，而且这条必须是助手回复：
    /// 后面已经有新提问（或别的条目）时，接着写会把后面的内容冲掉。
    /// 权限变更那类提示不算「后文」，它们只是插在后面的说明，不影响继续。
    /// </summary>
    private void RefreshContinueAvailability()
    {
        var last = LastMeaningfulMessage() as AssistantMessageViewModel;
        foreach (var message in Messages.OfType<AssistantMessageViewModel>())
        {
            message.IsLatest = ReferenceEquals(message, last);
        }
    }

    /// <summary>跳过只有提示性质的系统消息，找真正的内容尾巴。</summary>
    private MessageViewModel? LastMeaningfulMessage()
    {
        for (var index = Messages.Count - 1; index >= 0; index--)
        {
            if (Messages[index] is not NoticeMessageViewModel)
            {
                return Messages[index];
            }
        }

        return null;
    }

    /// <summary>
    /// 失败时不要只丢一段原文：分成几类，给一句人话和一个真的能解决问题的按钮。
    /// </summary>
    private void SetError(AssistantMessageViewModel message, ChatEntry? entry, string raw)
    {
        message.Error = raw;
        if (entry is not null)
        {
            entry.Error = raw;
        }

        var info = RunErrorInfo.Classify(raw);
        message.ErrorTitle = info.Title;
        message.ErrorHint = info.Hint;
        message.ErrorActionLabel = info.ActionLabel;
        message.ErrorActionKind = info.Kind;
        message.ErrorActionRequested = () => HandleErrorActionAsync(message);
    }

    private async Task HandleErrorActionAsync(AssistantMessageViewModel message)
    {
        switch (message.ErrorActionKind)
        {
            case RunErrorKind.Auth:
            case RunErrorKind.ModelNotFound:
            case RunErrorKind.Quota:
            case RunErrorKind.LengthLimit:
                await _host.OpenSettingsAsync();
                break;

            case RunErrorKind.ContextTooLong:
                _host.NewTaskCommand.Execute(null);
                break;

            default:
                await RetryFromAsync(message);
                break;
        }
    }

    /// <summary>
    /// 跨天的消息之间插一条日期。只是给消息打个标记，不往 Messages 里加条目——
    /// 消息和存档条目一一对应，多一个条目会把重试的轮次定位算错。
    /// </summary>
    private void RefreshDateHeaders()
    {
        DateTime? previous = null;
        foreach (var message in Messages)
        {
            var date = message.CreatedAt.LocalDateTime.Date;
            var show = previous != date;
            message.ShowDateHeader = show;
            if (show)
            {
                message.DateHeaderText = DescribeDate(date);
            }

            previous = date;
        }
    }

    /// <summary>
    /// 用键盘回答最后一张待审批卡。返回 false 表示当前没有待确认的卡片，
    /// 按键应该继续交回输入框，别把 Esc 吞掉。
    /// </summary>
    public bool TryAnswerApproval(bool allow, bool always)
    {
        var card = Messages.OfType<ApprovalMessageViewModel>().LastOrDefault(item => item.ShowActions);
        if (card is null)
        {
            return false;
        }

        if (!allow)
        {
            card.DenyCommand.Execute(null);
        }
        else if (always)
        {
            card.AllowAlwaysCommand.Execute(null);
        }
        else if (card.HasEdits)
        {
            // 用户已经改过参数：Ctrl+Enter 提交的是眼前这份，不是模型原来那份
            card.AllowEditedCommand.Execute(null);
        }
        else
        {
            card.AllowCommand.Execute(null);
        }

        return true;
    }

    private static string DescribeDate(DateTime date)
    {
        var today = DateTime.Today;
        if (date == today)
        {
            return "今天";
        }

        if (date == today.AddDays(-1))
        {
            return "昨天";
        }

        var weekday = date.DayOfWeek switch
        {
            DayOfWeek.Monday => "周一",
            DayOfWeek.Tuesday => "周二",
            DayOfWeek.Wednesday => "周三",
            DayOfWeek.Thursday => "周四",
            DayOfWeek.Friday => "周五",
            DayOfWeek.Saturday => "周六",
            _ => "周日",
        };

        return $"{date:M月d日} {weekday}";
    }

    /// <summary>
    /// 两份工具参数是否等价。先按文本比，再按 JSON 结构比：
    /// 模型原样重发时缩进、字段顺序可能变，纯文本比较会误判成「没改」。
    /// </summary>
    private static bool ArgumentsMatch(string left, string right)
    {
        if (string.Equals(left.Trim(), right.Trim(), StringComparison.Ordinal))
        {
            return true;
        }

        try
        {
            var a = System.Text.Json.Nodes.JsonNode.Parse(left);
            var b = System.Text.Json.Nodes.JsonNode.Parse(right);
            return a is not null && b is not null && System.Text.Json.Nodes.JsonNode.DeepEquals(a, b);
        }
        catch (System.Text.Json.JsonException)
        {
            return false;
        }
    }

    private sealed class ChatApprovalGate(ChatViewModel owner) : IToolApprovalGate
    {
        public async Task<ToolApprovalDecision> RequestAsync(
            ToolApprovalRequest request,
            CancellationToken cancellationToken)
        {
            // 完全访问在运行时那一层已经放行；这里再兜一次，避免会话复用了旧权限的闭包
            // 又把确认卡片弹出来。
            if (PermissionModeText.SkipsApproval(owner._settings.Current.Permission))
            {
                return ToolApprovalDecision.Allow;
            }

            // 这一轮里用户点过「本会话都允许」，同一个工具不再问第二遍。
            if (owner._sessionAllowedTools.Contains(request.ToolName))
            {
                return ToolApprovalDecision.Allow;
            }

            // 一条命令要跑，用户改了参数又点了「按修改重试」：模型把改后的参数原样发回来时
            // 直接放行一次。不然紧接着会再弹一张同样的卡，等于让人点两遍。
            if (owner._pendingCorrectedArguments is { } corrected
                && ArgumentsMatch(corrected, request.Arguments))
            {
                owner._pendingCorrectedArguments = null;
                return ToolApprovalDecision.Allow;
            }

            var completion = new TaskCompletionSource<ToolApprovalDecision>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            ApprovalMessageViewModel? card = null;

            await Ui.OnUiAsync(() =>
            {
                card = new ApprovalMessageViewModel(
                    request.ToolName,
                    request.Label,
                    request.Arguments,
                    request.Reason,
                    decision =>
                    {
                        owner._pendingCorrectedArguments = decision.CorrectedArguments;
                        completion.TrySetResult(decision);
                    });
                card.AllowAlwaysRequested = () =>
                {
                    owner._sessionAllowedTools.Add(request.ToolName);
                    owner.Composer.SessionAllowedCount = owner._sessionAllowedTools.Count;
                };
                owner.Messages.Add(card);
                owner.PendingApprovalText = $"等待你确认：{request.Label}";

                // 用户正在上面读旧内容时不要抢滚动条，只在底部飘一句提示；
                // 停在底部就照常跟到卡片。
                owner.RequestScroll(owner.IsAtBottom);
                if (!owner.IsAtBottom)
                {
                    owner.FloatingHint = "有操作等待你确认，点这里查看";
                }
            });

            using var registration = cancellationToken.Register(
                () => completion.TrySetResult(ToolApprovalDecision.Deny));
            var decision = await completion.Task;

            if (card is not null)
            {
                await Ui.OnUiAsync(card.Cancel);
                await Ui.OnUiAsync(() => owner.PendingApprovalText = null);
            }

            return decision;
        }
    }
}

/// <summary>会话内查找要在正文里标出来的东西：命中词、当前停在哪条消息上、以及哪几条消息里有命中。</summary>
public sealed record SearchHighlightRequest(
    string Query,
    MessageViewModel? Target,
    IReadOnlyList<MessageViewModel>? Hits = null);

/// <summary>一轮运行的结束通知。带上标题和成败，窗口才能决定提不提醒、提醒什么。</summary>
public sealed class ChatRunFinishedEventArgs(string sessionId, string title, bool failed) : EventArgs
{
    public string SessionId { get; } = sessionId;

    public string Title { get; } = title;

    public bool Failed { get; } = failed;
}
