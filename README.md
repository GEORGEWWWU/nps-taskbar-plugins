# NPSTaskbarWidget

NotchPeninsula（NPS）的任务栏组件插件：把「待机时间日期 / 媒体控制 / 消息通知」直接做进
**Windows 任务栏**，贴在系统托盘左侧，不占桌面空间、也不会浮在全屏应用上面。

> 产物是一个 dll。放到 NPS 程序目录的 `plugins\` 下即可（或用「插件中心 → 导入」）。

---

## 功能

| 状态 | 显示内容 |
| --- | --- |
| **待机** | 时间 + 日期（无媒体时） |
| **媒体** | 专辑封面、`歌手 - 歌名`、当前歌词（**卡拉 OK 扫光** + 换句上移淡入淡出）、极细进度条、上一曲 / 播放暂停 / 下一曲 |
| **通知** | 系统通知的图标或头像、发送者和内容，随宿主通知时长淡出 |

- **媒体控件默认常显**（右键可切「仅悬停时显示 / 隐藏」）：任务栏这块是分层子窗口，
  逐像素 alpha 的命中判定在收起态并不总可靠，「移到文字上才展开、移向按钮又缩回去」
  实测很难点，所以默认直接把三个按钮摆出来。
- 封面 / 歌名 / 歌手 / 歌词全部来自 NPS 宿主，插件**不自己去接 SMTC**，也不做跨进程内存共享。
- **多语言不缺字**：韩文、泰文、阿拉伯文、藏文、蒙古文、天城文…… 都能正常显示，不再画方块。
- 歌词带**卡拉 OK 扫光**（同款做法见 NPS 的 `DrawKaraoke`）：唱到的部分亮起、没唱到的留在暗处。
- 换句时**上移 + 淡入淡出**（缓动、时长与灵动岛同款）。
- 歌词**只显示原词**：任务栏这块只有一行的高度，把灵动岛那两行（原词 + 译文）拼起来会又长又挤。
- 日期 / 星期跟随系统区域设置生成。
- 跟随系统的深色 / 浅色主题自动取色。
- 自动处理任务栏位置与尺寸变化、DPI 缩放、竖排任务栏（内容旋转 90°）、Explorer 重启后自动重建。
- 组件跑在插件自己的后台线程上，任务栏的消息风暴不会拖慢 NPS 宿主。

## 安装

1. 需要一份**包含 `PluginDataBridge` 的 NPS**（宿主侧只读数据桥，见下文「与宿主的数据通道」）。
2. 把 `NpsTaskbarWidget.dll` 放进 NPS 的 `plugins\` 目录，重启 NPS 或在插件中心点「重新加载」。
3. 在插件中心启用它即可，**不需要**在「显示内容」里勾选 —— 它不在灵动岛上，只在任务栏上。

## 使用

在组件上**右键**可以：

- 播放 / 暂停、上一曲、下一曲
- 组件位置：任务栏开头 / 居中 / 任务栏末尾（贴托盘）
- 位置微调：在当前位置基础上向左 / 向右挪（10 px / 50 px 一档，可反复点，撞到任务栏边界自动停），「偏移归零」回到基准位置
- 媒体控件三档：**常显**（默认）/ 仅悬停时显示 / 隐藏
- 显示 / 隐藏歌词行
- 打开正在播放的应用
- 关闭组件（在插件中心重新启用可恢复）

设置会存进宿主的注册表配置里（`Plugin.com.notchpeninsula.taskbarwidget.*`），重启后保留。
**左键**：点封面跳回播放器，点控件执行上一曲 / 播放暂停 / 下一曲。

## 与宿主的数据通道

插件通过宿主新增的只读数据桥 `NotchPeninsula.Plugins.PluginDataBridge` 取数据：

- `MediaChanged`：宿主每 250ms 采样 `MediaController` 并去重后推送 `MediaSnapshot`
  （歌名 / 歌手 / 歌词 / 译文 / 时间轴 / 应用 AUMID）。封面**编码成 PNG 字节**交出来，
  插件拿到的是自己的副本，不和宿主的原生位图纠缠。
  ⚠️ 去重口径里必须**含封面变化**：封面是异步解析的（先贴应用图标兜底、真封面后到），
  经常正好落在「其它字段都没变」的那一拍；只比文本签名会把这一拍整条丢掉，
  宿主自己读 `Thumbnail` 看着正常，插件却永远停在那张兜底的应用 logo 上。
- `SystemNotification`：系统通知到达时投递 `ToastNotice`。新版宿主的 `DrawIcon` 复用岛上选中的图标或头像，不需要插件缓存或解码。旧版宿主显示通知文字。待机、媒体和通知之间使用 200 ms 透明度过渡。

**1.3.1 新增的传输内容（逐字歌词 / 卡拉 OK）**：

| 字段 | 含义 |
| --- | --- |
| `MediaSnapshot.LyricTimeline` | 本行逐字时间轴：`EndMs[]`（每段结束 ms，相对行首）/ `CumChars[]`（累计字数）/ `TotalChars`；无 yrc 时为 `null`。**每行一个对象、行变了才换引用**，插件可安全缓存 |
| `MediaSnapshot.LyricLineElapsedMs` | 宿主报的「本行已播放毫秒」（含歌词延迟，暂停不涨） |
| `LyricWordTimeline.ProgressAt(ms)` | 宿主那套逐字扫光算法（`ComputeWordAlignedProgress`），插件直接调，口径与灵动岛完全一致 |

⚠️ 这两个字段是 1.3.1 才有的：插件要配 **2026-11-15 之后构建的宿主**，否则订阅后第一帧就会
`MissingMethodException`。编译期仍用 `refs\NotchPeninsula.ref.dll`（版本 0.0.0.0），
宿主新增 API 后先 `dotnet build NpsTaskbarWidget.csproj -t:RefreshHostRef` 再编插件。

无订阅者时该通道零开销。播放控制直接调 `MediaController.Instance` 的公开方法。

## 从源码构建

```powershell
.\build.ps1                     # → dist\NpsTaskbarWidget.dll（PluginRelease）
.\build.ps1 -Configuration Release
```

等价于手写：

```bash
dotnet build NpsTaskbarWidget.csproj -c PluginRelease -p:UseAppHost=false
```

产物在 `bin/PluginRelease/net10.0-windows10.0.19041.0/NpsTaskbarWidget.dll`，
`dist/` 里放的是当前可直接使用的构建产物。

### 与宿主的版本兼容（改构建方式前先读这段）

编译期引的是 **`refs/NotchPeninsula.ref.dll`**（宿主的参考程序集，`AssemblyVersion` 固定 `0.0.0.0`），
**不是** ProjectReference —— 这不是洁癖，是必须的：

.NET 解析程序集引用时只允许**往高版本滚动**，不能往低版本回退。插件 IL 里写死的
`NotchPeninsula, Version=X` 必须 ≤ 宿主实际的 `AssemblyVersion`，否则宿主在
`asm.GetTypes()` 阶段直接抛 `FileNotFoundException`，表现为插件中心「加载失败」：

```
[PluginManager] 类型加载失败: Could not load file or assembly
  'NotchPeninsula, Version=1.9.6.0, ...'. 系统找不到指定的文件。
```

宿主每发一版都会改自己 csproj 的 `<Version>`，所以一旦用 ProjectReference 把编译时的
宿主版本号烧进 dll，就会变成「宿主升一版插件就废一次」。固定成 `0.0.0.0` 后，
`请求版本(0) ≤ 任何宿主版本` 恒成立，插件对老的 / 新的 NPS 都能加载。

宿主 `PluginApi` 有新增成员、要用上新 API 时，刷新参考程序集（会顺带把 `refs/` 提交）：

```bash
dotnet build -t:RefreshHostRef     # 用 HostRef 配置构建宿主，只把参考程序集抄进 refs/，不动宿主产物
```

顺带一提：插件工程**不会**去构建宿主工程，所以插件构建不需要宿主目录可写（不会被
「NPS 正在运行 / VS 占用」的锁挡住）。

要求 .NET 10 SDK，目标框架 `net10.0-windows10.0.19041.0`（必须与 NPS 一致）。

## 多语言文本与卡拉 OK（`FontFallback.cs`）

**缺字兜底**。组件的文字画笔取自宿主的 `FontConfig`（默认 Microsoft YaHei UI），
它只覆盖中文 + 拉丁 + 西里尔 —— 韩 / 泰 / 阿拉伯 / 藏 / 蒙古 / 天城文在这里全都没有字形，
直接 `DrawText` 就是一片方块。`FontFallback` 是宿主 `Renderer.BuildTextRuns` + `LyricsFont`
的精简移植：

- 先把整串文本按「码点该用哪套字体」切成若干连续片段（run），每段绑一套字体面，测量与绘制走同一套 run；
- 缺字时问系统字体服务（`SKFontManager.MatchCharacter`），而不是硬编码字体族名 ——
  后者既覆盖不全，又会在用户机器上没装那套字体时静默退回默认字体继续画方块；
- 码点决议按码点缓存（含负缓存），run 按 (文本, 字号) 缓存，稳态零重算；
- 字体面一律**弱引用持有、绝不手动 Dispose**：SkiaSharp 的实例注册表会让 `MatchCharacter`
  返回的字面与宿主正在用的是同一个托管对象，手动 Dispose 就是 use-after-dispose。

**卡拉 OK 扫光 = 宿主逐字时间轴 + 本地线性外推**（1.3.1 起，接入宿主管理的逐字歌词）：

宿主在 `MediaSnapshot` 里**新推**一份本行的逐字时间轴 `LyricWordTimeline`
（`EndMs[]` 每段结束时刻 / `CumChars[]` 累计字数 / `TotalChars`）以及
`LyricLineElapsedMs`（宿主单调时钟算出来的「本行已播放毫秒」，含歌词延迟补偿）。
插件拿这两个在 60fps 上跑：

```
扫光 = timeline.ProgressAt(宿主报的本行毫秒 + 本地流逝毫秒 × 播放速率)
```

`ProgressAt` 就是宿主灵动岛用的那套算法（`ComputeWordAlignedProgress`：逐字边界精确对齐、
字内线性插值），所以**任务栏与岛上的扫光是同一帧的口径**，不是两套各猜各的。
两次 250ms 推送之间用本地时钟按 1× 速度把「本行毫秒」往前推，于是扫光连续、不跳。

> 早先的版本之所以「一次都不读宿主进度」，是因为当时桥里只有一个 0~1 的
> `LyricProgress`：它在有 yrc 时逐字跳变，250ms 采样之间又是常数，跟着它走必然抖。
> 现在拿到的是**时间轴本身**，抖的根源（只能猜速率）已经不存在了。

没有 yrc 的老歌词（纯 lrc）仍然退回原来的虚拟时间轴：`扫光 = 本句已过秒数 / 本句时长`，
时长用**上一句实测停留时长**预测（插件自己量、两次平滑），首句 3 秒起手。

不管走哪条路，**「换句」完全听宿主的**：文本变了算换句；文本没变但进度从高位掉回句首也算换句 ——
同一句连着唱两遍（「啦啦啦」连着两句）文本一模一样，只看文本会把第二遍漏掉。

暂停时冻结、换句时归零。渲染是 NPS 那套两遍画法：先整句铺四成亮度做底板，
再把画布裁到 `总宽 × 进度` 重画一遍全亮度。

**节奏与开销**。`TaskbarHost` 在「歌词在扫 / 换句动画在跑」时把定时器切到 16ms（≈60fps），
其余时间回到 500ms。要真的跑满 60fps，光 `SetTimer(16)` 不够 —— 系统定时器分辨率默认约 15.6ms，
正好卡在 60fps 边缘且容易被拖后腿，所以进快拍时会 `timeBeginPeriod(1)`、退快拍时立刻
`timeEndPeriod(1)` 还回去（进程级全局设置，不能一直压着）。

另外：**重定位必须按时间而不是按 tick 计数** —— 快拍下按计数会变成每 100ms 重新
`SetWindowPos` 一次，那是肉眼可见的抖动。热路径上的画笔与截断结果都做了复用/缓存，
每帧不再新建 SKPaint、也不重复做截断回归试探。

## 实现要点

- 窗口是 **任务栏的子窗口**（`WS_CHILD` + `SetParent` 到 `Shell_TrayWnd`），
  `SetWindowPos(HWND_TOP)` 压过任务栏的 XAML 内容层。
- 用 SkiaSharp 画到 DIB，再用 `UpdateLayeredWindow` 输出分层窗口。
  ⚠️ `UpdateLayeredWindow` **必须显式传尺寸**，传 NULL 会「返回成功但什么都不显示」。
- 默认不画背景与描边：整块只铺 `alpha = 2` —— 肉眼全透明，但分层窗口按逐像素 alpha 判命中，
  `alpha > 0` 才吃鼠标（用 1 在个别 DWM 路径上会被当全透明，那样收起态只有文字笔画能悬停 / 能点，
  表现正是「鼠标非得压到文字上才出控件」）。
- 屏蔽 `WM_GETOBJECT` / `WM_SHOWWINDOW` / `WM_WINDOWPOSCHANGING` / `WM_NCCALCSIZE` / `WM_IME_*`
  这几条消息：辅助功能工具与任务栏改版收集信息时会发它们，放行会让组件甚至整条任务栏卡住。
- **悬停以光标真实位置为准，不信 `WM_MOUSELEAVE`**：分层窗口（`UpdateLayeredWindow`）的命中判定是
  **逐像素 alpha**，圆角边缘、窗口 resize 的一刹那、跨进程子窗口重排时系统都会误报「鼠标已离开」，
  于是控件刚展开又缩回去 —— 鼠标移过去根本点不到。现在的做法是：`WM_MOUSELEAVE` 只当提示，
  真正收放由定时器按 `GetCursorPos` + 当前窗口矩形复核（悬停期间定时器走 100ms 中间档），
  并且离开后给 140ms 宽限期。判据必须是「**展开后**的矩形」，否则鼠标一碰展开出来的控件区就收起。
- 卸载时**先 `PostMessage(WM_CLOSE)` 让窗口线程自己销毁窗口、再注销窗口类**，
  并且用 `_stopping` 标志阻止队列里残留的 `WM_TIMER` 重建窗口 ——
  否则会留下一个窗口过程指向「即将被卸载的程序集」的孤儿窗口，之后任务栏一派发消息就崩
  （`System.ExecutionEngineException 0x80131506`）。

## 许可与致谢

- 任务栏挂载与定位这部分逻辑（找到任务栏、`SetParent`、client 坐标换算、按 DPI 缩放、
  竖排任务栏旋转、托盘对齐、Explorer 重启恢复、以及上面那套防卡死消息屏蔽）
  **移植自 [FluentFlyout](https://github.com/unchihugo/FluentFlyout)**，
  该项目以 **GPL-3.0-or-later** 分发。
- 因此本仓库**按 GPL-3.0-or-later 分发**；如需其他许可，请先移除/重写这部分移植代码。
- 其余部分（SkiaSharp 自绘、双行排版、数据桥消费、交互）为本项目自有实现。
