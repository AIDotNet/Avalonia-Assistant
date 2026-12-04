# 两个参考项目的调研结论

## 0. 版本快照与当前状态（2026-12-04 补注）

本文写于 2026-10 首次集成时。下面的版本号、装配代码和部分选型结论已经随上游演进变化，
保留原文是为了记下当时踩过的坑；**当前状态以 [README](../README.md) 和
[架构文档](architecture.md) 为准**。

| 项目 | 调研时 | 当前（2026-12-04） |
| --- | --- | --- |
| pi.net | 1.4.4，只取 `Pi.Agent` | **1.8.0**，改用 `Pi.CodingAgent` 的 `Sdk.CreateAgentSessionAsync` 装配完整 `AgentSession` |
| TKCode.Arc | 0.3.1-preview.3（AtomUI 生态） | **1.3.3-preview.8**，自带控件体系，不再引用 `AtomUI.Desktop.Controls`；Markdown 与代码高亮另装 `TKCode.Arc.Markdown` / `.Highlighting` |
| Avalonia | 12.1.4 | 12.2.1 |
| CommunityToolkit.Mvvm | 8.4.0 | 8.4.2 |

几处最容易误导的地方：

- §1.3「为什么只选 `Pi.Agent`」**已被推翻**：现在技能、MCP、扩展、上下文压缩、自动重试
  都由 CodingAgent 的 `AgentSession` 带着，本项目只在它外面串一层三档权限与授权卡。
- §2.1 的依赖表、§2.2 的启动代码只对应 Arc 0.x；当前初始化是
  `.WithArcFonts().UseArc(arc => arc.UseArcControls())`。
- §2.3 的三个坑里，XAML 命名空间与图标数量差异仍值得看，标准控件无主题也仍成立
  （输入框继续用 Arc 的 `Input` / `Textarea`）。
- §3 末尾的项目引用关系以 README「分层与解耦」一节为准。

## 调研对象

调研对象是本机的两个仓库，同时也核对了它们发布到 NuGet 的包（**下表是调研当时的版本**）：

| 项目 | 本地路径 | 本次使用方式 | 调研时版本 |
| --- | --- | --- | --- |
| pi.net | `D:\AI\参考项目\pi.net` | NuGet 包 `Pi.CodingAgent`（传递引入 `Pi.Agent`、`Pi.Ai`、`Pi.Mcp`） | 1.4.4 |
| TKCode.Arc | `D:\AI\参考项目\TKCode.Arc` | NuGet 包 `TKCode.Arc`、`TKCode.Arc.Fonts`、`TKCode.Arc.Markdown`、`TKCode.Arc.Highlighting` | 1.3.0-preview.3（现已到 1.3.3-preview.8） |

> 包和本地源码在少数地方不完全一致，下面单独标注。实现以**包实际暴露的 API**为准，本地源码用来理解行为和边界。

## 1. pi.net：Agent 框架

### 1.1 结构

pi.net 是 Pi（TypeScript）的 .NET 10 移植，按“越往上越薄”分层：

```
Pi.Ai          多 provider LLM API：流式事件、工具声明、thinking、OAuth
  ↑
Pi.Agent       状态机 + 双队列 + agent-loop + 串行/并行工具执行
  ↑
Pi.CodingAgent 完整 coding agent：内置工具、技能、会话存档、模型目录、CLI
```

另外还有 `Pi.Mcp`、`Pi.Durable`、`Pi.Tui`、`Pi.Chord`、`Pi.Server/Client` 等独立包，本次没有使用。

### 1.2 用到的 API

**装配 Agent**

```csharp
var agent = new Agent(new AgentOptions
{
    StreamFn = streamFn,           // 必填：模型出口
    Model = model,                 // Id / Name / Api / Provider
    Messages = messages,           // 初始 transcript（首条是 SystemMessage）
    Tools = tools,                 // AgentTool 列表
    ToolExecution = ToolExecutionMode.Sequential,
    BeforeToolCall = ...,          // 权限与授权拦截
});
```

- `StreamFn` 的签名是 `(Model, TranscriptContext, SimpleStreamOptions?, CancellationToken) → Task<IAssistantMessageEventStream>`。
- 旧版入口 `OpenAiCompletions.StreamSimple(Model, context, options, ct)` 和
  `AnthropicMessages.StreamSimple(...)` 正好匹配这个签名，可以直接作为 `StreamFn`。
- `SimpleStreamOptions` 里放 `ApiKey`、`BaseUrl`、`MaxTokens`、`Temperature`、`Signal`。
  兼容端点必须显式给 `BaseUrl`，适配器会自己拼 `/chat/completions` 或 `/v1/messages`，**不要重复写 `/v1` 之后再拼一次**。

**消息**

`ChatMessage` 的四个标准变体是 `SystemMessage` / `UserMessage` / `AssistantMessage` / `ToolResultMessage`。
`Messages.UserText`、`Messages.AssistantText` 是便捷工厂。
只要 `Messages` 的第一条是 `SystemMessage`，`AgentOptions.SystemPrompt` 就不会再被折成前导消息——本项目的 system prompt 是自己构造的。

**工具**

```csharp
new AgentTool(
    Name, Description,
    new ToolSchema(jsonSchema),
    Label,
    Execute: async (callId, args, ct, onUpdate) => new AgentToolResult([new TextContent(text)]));
```

- `args` 反序列化后通常是 `JsonElement`，统一序列化再读属性最稳。
- 工具失败返回 `AgentToolResult.FromError(...)`，模型会看到错误文本。
- `BeforeToolCall` 返回 `Block = true` 时，工具不会执行，模型会收到拒绝原因。

**事件**

`agent.Subscribe((evt, ct) => ...)`：

| 事件 | 用途 |
| --- | --- |
| `MessageUpdate { AssistantMessageEvent: TextDelta }` | 正文增量 |
| `MessageUpdate { AssistantMessageEvent: ThinkingDelta }` | 思考增量 |
| `ToolExecutionStart` | 工具开始，带 callId / name / args |
| `ToolExecutionEnd` | 工具结束，带结果 / IsError / 耗时 |
| `AgentEnd` | 整个运行结束 |

`agent.Prompt(text)` 在整轮（含工具调用轮次）跑完后才返回；`agent.Abort()` 可中止；
`agent.Messages` 是完整 transcript。

### 1.3 为什么只选 `Pi.Agent`（历史结论，现已推翻）

> **2026-11-14 补注**：现在用的是 `Pi.CodingAgent` 的 `Sdk.CreateAgentSessionAsync`，
> 技能、MCP、扩展、上下文压缩、自动重试都由 `AgentSession` 带着；三档权限仍是本项目在
> `BeforeToolCall` 外面自己串的一层（`PiAgentRuntime.InstallPermissionHook`），provider 配置也仍是自己的。
> 下面只记录当时的选型理由。

`Pi.CodingAgent` 自带 read/bash/edit/write、技能、扩展、会话存档、模型目录和 CLI。
这些能力很强，但会把本项目的工具集、权限模型和会话格式绑死在它的实现上。
`Pi.Agent` 只做“循环 + 工具执行”，正好留出：

- 自己的工具注册表（文件 / 命令 / 网络 / 时间）；
- 自己的三档权限与逐次授权；
- 自己的 JSON 会话格式与 UI 事件协议；
- 自己的 provider 配置（不碰 `~/.pi` 凭据体系）。

`PiAgentRuntime` 是整个解决方案里唯一 `using Pi.*` 的实现文件（测试除外），这是刻意划的边界。

### 1.4 包与源码的差异

- 包 `Pi.CodingAgent` 1.4.4 与本地源码 API 对得上，源码 `<Version>` 也是 1.4.4。
- 1.4.4 把扩展的默认装载器换成了真实 ALC。本项目没有直接加载外部程序集（不用
  `AssemblyLoadContext` / ExtensionLoader），只借 `ToolDefinition` 注册自建工具、
  用 `skillsOverride` 过滤启用的技能，所以这条改动碰不到。
- 本地源码的 `TreatWarningsAsErrors=true` 只影响它自己的仓库；以包方式引用不会把这条规则带进来。

## 2. TKCode.Arc：UI 框架

### 2.1 结构

Arc 1.x 自带控件体系，不再单独引用 `AtomUI.Desktop.Controls`；包对 Avalonia 的版本是区间约束：

| 依赖 | 版本 |
| --- | --- |
| Avalonia | 12.2.1（包要求 `[12.2.1, 13.0.0)`） |
| AtomUI 主题系统 | 由 Arc 传递引入，本项目不再直接引用 |
| StreamMark（Markdown） | 1.1.1 起走 `TKCode.Arc.Markdown`；1.3.0 起引擎并入 `TKCode.Arc.StreamMark*`（StreamMark 0.1.2） |
| 代码高亮 | `TKCode.Arc.Highlighting`；1.3.3-preview.6 起用 Arc 自带的 Monarch 词法器，不再依赖 TextMate / Oniguruma |

组件按 Arc 侧边栏分类组织：`Buttons`、`Cards`、`Content`、`Editors`、`Messages`、`Navigation`、`Selects`、`TextFields`、`Toggles`、`Activity` 等。
本项目主要用到：

- `Markdown`（`TKCode.Arc.Markdown`）：流式 Markdown，围栏代码的高亮由 `TKCode.Arc.Highlighting` 提供；
- `TextFields/Textarea`：输入框；
- `TextFields/Input`：设置表单；
- `Buttons/Button` 与 `ArcGlyph`：图标按钮；
- `Avatars`、`Cards`、`Toggles/Switch`、`Selects/ChipGroup`；
- `ArcDesignTokenResource`：颜色 / 圆角 / 字体令牌。

### 2.2 启动方式

```csharp
AppBuilder.Configure<AssistantApp>()
    .UsePlatformDetect()
    .WithInterFont()
    .WithArcFonts()
    .UseArc(arc => arc.UseArcControls().UseArcMarkdown().UseArcHighlighting());
```

`UseArc(...)` 一次装好控件与主题（1.x 起不再经 `UseAtomUI`），三个注册器各管一段：
`UseArcControls()` 是控件，`UseArcMarkdown()` 是 `Markdown` / `ChatThread`，
`UseArcHighlighting()` 是 TextMate 代码高亮。之后**不需要**再手动 `StyleInclude` 主题。
0.x 时代这三样都在 `UseArcControls()` 里，1.1.1 之后要各自显式注册（见 2.3 第 4 条）。

### 2.3 包与本地源码的五个差异（踩过的坑）

1. **XAML 命名空间变过一次。**
   preview.1 的包里是 `https://github.com/AtomUICommunity/TKCode.Arc`，
   从 preview.2 起改回 `https://github.com/AIDotNet/TKCode.Arc`，与本地源码一致。
   升级到 preview.3 时把全部 `xmlns:arc` 从 `AtomUICommunity` 改成 `AIDotNet`，
   XAML 里 `arc:ArcGlyph` / `arc:ArcIcons` / `arc:Textarea` 才解析得到。

2. **图标数量不同。**
   本地源码有 213 个 `ArcIcons`，包里有 187 个。
   包内没有 `Wrench` / `BookOpen` / `ShieldCheck` / `Brain` / `Cpu`，本项目改用
   `Zap` / `FolderOpen` / `Shield` / `Sparkles` / `Monitor`。

3. **标准 Avalonia 控件没有主题。**
   只调用 `UseArcControls()` 时，`Avalonia.Controls.TextBox` 能找到类型但**没有模板**，运行起来是隐形的。
   因此输入框统一改用 Arc 的 `Input` / `Textarea`，不要混用标准 `TextBox`。

4. **1.1.1 起 Markdown 和代码高亮搬出了主包。**
   `Markdown`、`MarkdownHighlightPlugin`、`ChatThread`、`ChatComposer` 进了新包 `TKCode.Arc.Markdown`，
   代码块的高亮进了 `TKCode.Arc.Highlighting`；`TKCode.Arc` 不再传递引入 StreamMark、Markdig、TextMate，
   单包瘦了约 8.5 MiB。升级时只改版本号会编译不过
   （`CS0234: 命名空间“TKCode.Arc”中不存在类型或命名空间名“Markdown”`），要补这两个包引用，
   并在 `UseArc(...)` 里加 `UseArcMarkdown()` 和 `UseArcHighlighting()`。少了后者不报错，
   只是围栏代码块退化成纯文本——实测加上后关键字是橙红、字符串是深绿。

5. **1.3.3-preview.6 把高亮引擎从 TextMate 换成了 Arc 自己的 Monarch。**
   `UseArcHighlighting()` 的调用方式不变，`CodeBlock`、Markdown 围栏代码照旧着色，但底下不再有
   TextMateSharp、6.7 MB 语法文件和原生 Oniguruma。代价是两条 API 被直接删掉（作者按“不在 1.x 走废弃期”
   处理）：`ArcHighlighting.SharedHighlighter` 和 MSBuild 属性 `ArcHighlightLanguages`。
   本项目只调 `UseArcHighlighting()`，所以升级无感；实测颜色略有变化（关键字橙红、字符串转为蓝/紫），
   属于换词法器的正常差异，不是样式坏了。

> 也试过加 `FluentTheme` 来补标准控件模板，但它会覆盖侧边栏导航按钮的背景（实测“助理”和“添加工作区”变成灰色块），
> 所以最终没有引入 FluentTheme，而是全部使用 Arc 控件。

### 2.4 样式定制

- 颜色、字体、阴影放在 `Styles/Tokens.axaml`，尽量用语义名（`SurfaceBrush`、`TextMutedBrush`…）。
- 组件级样式放在 `Styles/AppStyles.axaml`，用 class 选择器（`.nav`、`.chip`、`.task`、`.tool-head`）。
- `Textarea` 作为输入框时，外面已经有圆角卡片，所以用后代选择器把内层 `FieldFrame` 的边框和背景去掉，
  避免“框中框”：

```xml
<Style Selector="arc|Textarea.composer arc|FieldFrame">
  <Setter Property="Background" Value="Transparent" />
  <Setter Property="BorderThickness" Value="0" />
</Style>
```

## 3. 职责划分

| 关注点 | pi.net | TKCode.Arc | 本项目 |
| --- | --- | --- | --- |
| LLM 协议、流式、工具调用 | ✅ | | |
| Agent 循环、abort、队列 | ✅ | | |
| 控件、主题、Markdown、输入 | | ✅ | |
| 工具实现（文件 / 系统 / 网络） | | | ✅ |
| 权限与逐次授权 | 提供钩子 | | ✅ 策略与 UI |
| 会话 / 设置持久化 | | | ✅ |
| UI 事件协议 | | | ✅ |
| 依赖注入 / 组合根 | | | ✅ |

**依赖规则（由项目引用强制）**

```
Desktop ──► UI ───────┐
   │                  ▼
   ├──► Agent ──► Abstractions
   ├──► Storage ──────┘
   └──► Speech ───────┘
```

- `AvaloniaAssistant.UI` 只引用 `Abstractions`（外加 `Storage`），**不引用** `Pi.*`；
- `AvaloniaAssistant.Agent` 只引用 `Abstractions` + `Pi.*`，**不引用** Avalonia；
- `AvaloniaAssistant.Desktop` 是唯一同时认识两边的项目，负责组装。

> 上图是当时的简化版；当前以 README「分层与解耦」为准（`Storage` / `Speech` 也挂在 `Abstractions` 之下）。
