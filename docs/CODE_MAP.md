# 绳忆代码地图：改动前先读这一页

[README.md](../README.md) 的「从源码构建」章节有逐文件的模块职责表。本文件补的是 README 不记录、但每次改动都会踩到的三类知识：**一个改动会牵动哪些文件**、**哪些设计是刻意为之**、**发布流水线为什么必须一次跑完**。目标是在动手之前一次拿到完整影响面，避免边改边找、漏改返工。

---

## 1. 改动影响面矩阵

几乎不存在「只改一个文件」的功能改动。按层列出必查点：

| 层 | 文件 | 什么时候必须动 |
|---|---|---|
| 版本 | `shengyi.csproj` `<Version>`（唯一版本源）、`installer/shengyi.iss` `#define AppVersion`、`CHANGELOG.md` 顶部条目 | 每次产品功能/缺陷改动，按下方版本规则 |
| 设置 | `Settings.cs`（字段、默认值、`Load()` 里的旧配置迁移）、`Theme.cs`（快照属性）、`Dialogs.cs`（控件与 `Refresh()`）、`Ui.cs`（控件工厂）、`Strings.cs`（中英文案） | 新增、重命名、改单位、改取值范围 |
| 纯逻辑 | `src/` 下零依赖模块 + `_verify/Program.cs` 断言 + `_verify/verify.csproj` 的 `<Compile Include>` | 新增算法、解析规则、换算、识别逻辑 |
| 用户可见层 | `CardView.cs`（外观、尺寸、悬浮提示）、`LineWindow.cs`（布局、绳子渐变）、`SearchPanel.cs`（筛选抽屉）、`Shots.cs`（截图场景） | 外观、尺寸、排序、渐变、截图 |
| 搜索 | `ClipText.cs`（可索引文本）、`SearchIndex.cs`、`SearchQuery.cs`、`SearchPanel.cs`、`Strings.cs` | 索引字段、查询语法、筛选条件 |
| 文档 | `README.md`（功能说明 + 源码清单表）、`docs/*.png` | 用户可见变化、升版本 |
| 全局快捷键 | `Watchers.cs`（`MessageWindow` 注册 / 注销 / `ProbeChord`）、`Dialogs.cs`（`ChordFieldBox`、`LocalChordCheck`、保存拦截）、`Strings.cs`、`KeyChord.cs`、`HotkeyCheck.cs`、`AppController.cs`（注入回调）、`Shots.cs`（离屏渲染） | 新增组合键、改探测或注册状态、改冲突判定 |
| 诊断日志 | `src/Diag.cs`（核心 + 纯逻辑）、`Program.cs`（三通道异常兜底）、`Settings.cs`（开关 / 级别）、`Dialogs.cs` / `Strings.cs`（设置项）、`AppController.cs`（启动、屏幕 / DPI、导出诊断包）、`Actions.cs` / `Watchers.cs` / `Reveal.cs`（埋点）、`_verify/Program.cs` + `verify.csproj` | 新增埋点、改级别 / 脱敏 / 滚动规则、改设置项或导出内容 |
| 数据安全（0.10.1） | `src/JsonRobust.cs`、`src/AtomicFile.cs`、`Settings.cs`（Load/Save）、`Clips.cs`（Load/Save + `Retag`）、`AppController.cs`（恢复提示）、`Strings.cs` | 改 JSON 读写、容错策略、备份命名、启动打标时机 |
| 粘贴与可见性（0.10.1） | `src/PasteGuard.cs`、`src/VisibleRange.cs`、`Native.cs`（SendInput 返回值）、`Actions.cs`（PasteInto / 序列令牌 / WebP 回退）、`Watchers.cs`（重试 / 热键恢复）、`LineWindow.cs`（二分切片 / brush 池）、`CardView.cs`（WidestCard）、`SmartTags.cs`（正则预编译） | 改注入回退、令牌规则、可见切片边界、卡片宽度上限 |
| 性能与交互（0.12.0） | `Clips.cs`（`Ranked()` / `BumpRank()` / 写盘防抖）、`LineWindow.cs`（排序缓存 / 搜索防抖 / 复用集合 / 清空按钮 / 输入焦点守卫）、`SearchIndex.cs`（longCards + postings∩allowed）、`Thumbs.cs`（缩略图 LRU）、`Program.cs` + `AppController.cs`（复用 boot / 托盘去抖 / 热键单通道）、`Actions.cs` + `Strings.cs`（Copy 失败提示） | 改排序失效条件、搜索防抖时长、缩略图缓存策略、输入焦点规则；新增影响顺序的变更必须 `BumpRank()` |
| 剪贴板位图（0.12.1） | `Actions.cs`（`Copy()` 中 `bitmap` / `bitmapStream` 的生命周期） | 改图片写入剪贴板的格式、位图或流的释放时机；GDI+ 位图与其 backing stream 必须活过 `SetDataObject()`，早释放会让钉钉 / Chromium 读到损坏的 CF_BITMAP/CF_DIB |
| 剪贴板预算与采集（0.13.0） | `SizeLimits.cs`、`ClipboardContentPolicy.cs`、`ImageFormats.cs`（`FromExtension`）、`Native.cs`（`ClipboardDataSize`）、`Watchers.cs`（预检 / 判别 / 缓存图）、`Settings.cs`（5 个预算字段）、`Clips.cs`（增量用量 / `SweepPreview` / `.bak` 恢复）、`AtomicFile.cs`、`Dialogs.cs`（预算卡片）、`LineWindow.cs`（Banner / 空状态）、`Theme.cs` + `Strings.cs`（2 套深色主题 / 文案）、`AppController.cs`（设置注入 / 提示）、`_verify` | 改采集上限、内容判别、预算清理规则、备份策略、就地提示或主题清单 |
| 外观样式与大规模历史（0.14.0） | `Styles.cs`（样式 id / 默认值）、`Settings.cs`（2 个样式字段 + `MaxItems` 上限）、`Theme.cs`（快照属性）、`LineWindow.cs`（绳笔触 / `rank` 表 / 装饰只遍历可见卡片）、`CardView.cs`（夹面绘制）、`Ui.cs`（预览）、`Dialogs.cs` + `Strings.cs`（下拉框与文案）、`Clips.cs`（Hash 字典 / 清理早退 / 增量索引挂接 / 日志回放）、`SearchIndex.cs`（按卡片实例的 postings）、`Journal.cs`（快照 + 增量日志）、`_verify` | 改样式 id / 几何槽位、索引键、日志帧格式、压缩阈值、上限范围 |
| 大规模历史启动与写盘（0.15.0） | `Clips.cs`（dirty 标志 / 后台压缩 / `Dispose` 同步等待 / 阈值）、`JournalReplay.cs`（链表 + Id 字典回放）、`Journal.cs`（`TruncateKeeping`）、`_verify`（回放等价 / 截断 / 黄金基线）、`scripts/bench-large.ps1` | 改回放语义、压缩触发或截断规则、启动变更路径；新增启动期变更路径必须置 `loadDirty`，否则变更只存在于内存 |
| 搜索索引分片（0.16.0） | `SearchIndex.cs`（`BuildNorm` / 热片 + `unindexed` + `building` / `TakeShard` / `BuildNorms` / `CommitShard` / generation）、`Clips.cs`（`ScheduleShards` 调度 / 构造与 `RefreshTags` 重启 / `Dispose` 停止）、`_verify`（分片等价 / 边界 / 竞态断言）、`scripts/bench-large.ps1` | 改热窗或分片大小、评分路径、兜底候选集；任何新增索引路径必须走 `BuildNorm()`，`Candidates()` 只做剪枝不得当真值；增量变更必须在 UI 线程走 `Index.Add/Remove/Update` |
| 冷数据归档与上限（0.17.0） | `Archive.cs`（资格判定纯逻辑）、`Settings.cs`（`ArchiveEnabled` 默认 false / `ArchiveAfterDays`）、`Dialogs.cs` + `Strings.cs`（开关与阈值、上限 200000）、`Clips.cs`（`archive.json` 原子读写 / `AllCardsView` 全集 / `ArchiveCold` / `Recall` / `ClearUnpinned`）、`SearchIndex.cs`（`Reset(items,syncLimit)` / `Promote`）、`_verify` | 改归档条件、召回行为、搜索全集；新增持久化路径不得绕过 `AtomicFile`，新增索引路径必须共用 `BuildNorm()` |
| 核心分词（0.18.0） | `Keywords.cs`（词典 / 最大匹配 / 实体屏蔽 / 打分，零依赖纯逻辑）、`Settings.cs`（`ShowKeywords` / `KeywordCount`）、`Theme.cs`（快照属性）、`Dialogs.cs` + `Strings.cs`（开关与词数）、`Clips.cs`（`[JsonIgnore]` 内存缓存及编辑清缓存）、`CardView.cs`（底部 chip 行 / 点击独立复制 / ToolTip 补字数与词表）、`Actions.cs`（`CopyText` 带 `SelfFormat` 防自采集）、`_verify`、`Shots.cs` + `docs/*.png` | 改词典、排序、chip 外观或点击行为；任何新增缓存不得写入 `clips.json` / `clips.journal`，点击复制必须带 `ClipboardWatcher.SelfFormat` |
| 实体外观重构（0.19.0） | `Theme.cs`（7 套材质调色板 + 4 材质字段）、`Styles.cs`（绳宽 2.6 / 夹 24px）、`CardView.cs`（基准尺寸、1px 高光、chip 分隔线、两片夹）、`LineWindow.cs`（双股绳 + 端结、Gap / PinGap / BarTop）、`Settings.cs`（默认 Sag=10）、`Strings.cs` / `Ui.cs`（文案与预览）、`_verify`、`Shots.cs` + `docs/*.png` | 改卡片尺寸须同步 `TallestCard` / `WidestCard` / `BarTop` / `PanelHeight`；改主题须写齐全部字段并保持 7 项顺序；绳渐变池化与可见切片热路径不得回退 |
| 挂饰体系与细节修正（0.20.0） | `Ornaments.cs`（两套体系 id / 线宽 / PegDrop）、`Settings.cs`（`Ornament` 默认 botanical、默认 Sag=14、旧 LineStyle/PegStyle 迁移）、`Theme.cs`（13 个材质色字段 + 7 套差异调色板）、`LineWindow.cs`（花藤叶花 / 织带织纹与铜收头）、`CardView.cs`（蝴蝶停驻 / 花瓣铜扣 / 链接卡分隔线 / 移除 Aa 角标）、`Dialogs.cs` + `Ui.cs` + `Strings.cs`（体系选择器与预览）、`_verify`、`Shots.cs` + `docs/*.png` | 新增体系须在 `Ornaments.cs` 追加 id 并同步 `S.OrnamentNames`；花藤叶花只在 `Relayout` 生成，不得进入滚动帧；`PegDrop` 随体系变化，须同步 `BarTop` / `PanelHeight` / `TallestCard` |
| 发布 | `scripts/build-release.ps1`、`check-version.ps1`、`check-release.ps1` | 发布链路本身；日常改动无需动 |

**实例（0.8.0，把统计窗口从天改成分钟）** 实际联动 12 处：新增 `FreqWindow.cs`；改 `Clips.cs`（截止与计数）、`Settings.cs`（字段 + 旧 `FreqWindowDays` ×1440 迁移）、`Theme.cs`（快照）、`Dialogs.cs`（可输入数字步进器）、`Ui.cs`（步进器实现）、`Strings.cs`（单位与提示）、`CardView.cs`（悬浮提示易读单位）；改 `_verify/Program.cs` + `verify.csproj`；改 `README.md`、`CHANGELOG.md`、`shengyi.csproj`、`installer/shengyi.iss`；最后重拍全部截图。只搜 `FreqWindowDays` 会漏掉 README 里的「近 N 天」、CHANGELOG、截图版本号和旧配置迁移。

**实例（0.9.0，组合键占用提示）** 联动 9 处：新增 `HotkeyCheck.cs`；改 `Watchers.cs`（`MessageWindow` 注册状态镜像 + `ProbeChord`）、`Dialogs.cs`（`ChordFieldBox`、保存拦截、`LocalChordCheck`）、`Strings.cs`、`AppController.cs`（注入 `messages.ProbeChord`）、`_verify/Program.cs` + `verify.csproj`、`README.md`、`CHANGELOG.md`、版本两处。`Shots.cs` 无需改：构造函数第 5 个参数可空，离屏渲染时 `probeChord = null` 自动降级为「保存时检查是否可用」，不会在截图里留下「检测中」中间态。关键约束：**探测必须先注销自身 4 个热键 ID**（否则自己的键 100% 误报为被占用），恢复时尊重录制主热键期间的挂起状态，且保存必须同步复验、不能只依赖防抖定时器。

动手前先跑一次：

```powershell
powershell -File scripts\impact.ps1 -Keyword FreqWindowMinutes
```

它输出关键词命中 + 上面的横切清单，一次拿全影响面（支持 `-Regex`）。

---

## 2. 已确认的设计约束（不要当成 bug 修）

这些是反复被误判过的点，改之前先确认意图：

- **卡片尺寸按内容类型固定，是预期行为**（0.19.0 已按用户要求重设基准，但仍固定不按字数自适应）。`CardView.BaseSizeOf()` 按 Kind 写死（文字 196×126、代码 224×126、链接 212×108、文件 196×78、便签 184×132、色卡 104×108），只有图片按宽高比变化（高 112，宽上限 232）；`PegDrop` 随挂饰体系为 34（花藤）/ 20（亚麻），`TallestCard=132`、`WidestCard=242`、`Gap=20`、`PinGap=44`。不要「修复」成随字数自适应。
- **按类型配色默认关闭**（`CardTintScheme = "off"`），老用户升级外观零变化；需在设置里主动选方案。改成「升级即彩色」属外观破坏性变更，先问用户。
- **色值卡（`ClipKind.Color`）与图片卡（`ClipKind.Image`）完全不染色**，也不贡献绳子渐变 stop；`CardTints.IsUntinted` 保证这一点。
- **文字/链接/代码粘贴时自带的颜色必须做 WCAG 对比度保护**：解析 HTML CSS / RTF 颜色表，保留色相但按实测对比度推到 ≥4.5:1（对卡片上下沿同时成立）。实现在 `CardTints.SafeInk` / `ExtractRichColors`。
- **原有外观设置没有被取代，不能删**。`ThemePalette` 约 50 个颜色字段、产品代码约 135 处 `p.*` 引用仍依赖主题（窗口、设置面板、搜索栏、Tab、夹子、色值卡/图片卡外框、便签默认纸色、绳子基色、按钮与选中环）。按类型配色只是叠在主题上的可选层。
- **智能排序窗口以分钟计**（1–129600，默认 10080 = 7 天），旧 `FreqWindowDays` 在 `Settings.Load()` 中迁移。筛选抽屉的「今天 / 7 天 / 30 天」与 `in:7d` 是**搜索时间过滤**，与统计窗口无关，不要一起改。
- **便签的第二根绳、Markdown、待办、提醒均未实现**，不要在文档里当成已有能力。
- 搜索入口只在键盘模式显示：鼠标顶边呼出走 `Reveal(false)`，`bar` 折叠；真实热键 Alt+V / Win+V。看不到搜索框不是 bug。
- **粘贴方式的「下一条」组合键不是队列启动键**：队列只能由卡片右键「逐条粘贴这 N 条…」创建（手动模式要求该开关已开启），第 1 条在启动时立即贴出。空队列按组合键必须给托盘提示，不能静默返回；`Actions.SequenceNext()` 用 `seqTimer.IsEnabled` 区分「热键空按」与「队列正常收尾」。
- **`QuickInsert()` 里 `PickInsertItem()` 必须早于 `RetractAll()`**：`ActiveKeyboardWindow` 要求 `IsOut && KeyboardMode`，收起后恒为 false，搜索首条命中会丢失。收起后还要 `ForceForeground` + 90 ms 等待并释放仍按住的 Shift/Ctrl/Alt，否则 Unicode 会打进正在关闭的绳子窗口。
- **热键注册失败要报出具体键名并用弹窗告知**：托盘气泡常被通知中心吞掉。`MessageWindow.SetAuxHotkeys()` 返回逐键 `AuxHotkeyResult`，`HotkeyCheck.FailedChords()` 只列「已启用且确实失败」的键；便签热键 `SetNoteHotkey()` 的返回值同样不能忽略。
- **诊断日志绝不记录剪贴板内容**：只记类型、格式名、字节数、结果、耗时与窗口 / 屏幕几何。任何路径字段必须过 `Diag.PathShape()`（只返回扩展名），来源进程名遵循 `RecordSourceApp` 开关。`Reveal.Tick()` 每 30 ms 跑一次，只允许记录**状态变化**并用 `Diag.Throttled()` 做 60 s 节流，禁止逐次落盘；高频细节一律 `Diag.Debug()`（默认关闭）。`--shots` / `--preview` 在 `Program.Main` 里提前返回、不调用 `Diag.Init()`，所以离屏构建不产生任何日志。日志写入在后台线程，导出前 `Diag.Export()` 内部会 `Flush()` 同步排空队列。
- **0.11.0 数据安全**：`Settings.Save` / `Clips.Save` 必须走 `AtomicFile.WriteText`（临时文件 + Move 原子替换），不得改回直接 `File.WriteAllText`。JSON 读取必须走 `JsonRobust`（逐字段 / 逐条容错），单个坏值不得清空整个对象；整文件不可读时先 `AtomicFile.Quarantine` 备份为 `.bad.<UTC>` 再返回空。启动打标只对 `Tags == null` 的旧历史执行，`RefreshTags()` 才 `force: true` 全量重扫。
- **0.11.0 粘贴回退**：`Native.SendKeys` / `SendUnicode` 的返回值必须检查；焦点未匹配、前台仍属自身、注入数不足一律回退「仅复制」并提示，**绝不谎报已粘贴**。逐条队列的每次 `PasteInto` 都要捕获 `seqToken`，90 ms 等待后令牌变了就丢弃；`StartSequence` 与 `StopSequence` 都必须递增令牌。
- **0.11.0 渲染热路径**：`Realize()` 与 `UpdateRopeGradient()` 必须先用 `VisibleRange` 二分求可见切片再逐卡判断，`xs` 严格递增（Gap=18）是这个前提；卡片宽度上界取 `CardView.WidestCard`（210）。`UpdateDecor()` 的淡出 brush / stop 只能复用 `fadePaint` / `fadeStops`，不得每帧 `new LinearGradientBrush`。剪贴板重试走 `DispatcherTimer`，禁止在 UI 线程 `Thread.Sleep`。
- **0.12.0 排序缓存**：`ClipStore.Ranked()` 是唯一的全量排序入口，reveal / 无词搜索必须读缓存，不得在 `Visible()` 里直接调 `Ranking.Order(store.Items)`。缓存键含 `rankVersion`（`Version` setter、`RecordUse`、`ResetUsage`、`SetPinned` 都会递增）+ 分钟桶（滚动窗口老化）+ `FreqThreshold/FreqWindowMinutes`；新增任何影响顺序的变更时**必须**同步 `BumpRank()`，否则排序会过期。有词搜索只排一次（pinned/score/time 复合排序），不要先 `Ranking.Order(match)` 再排第二遍。
- **0.12.0 缩略图与分配**：`Thumbs.LoadFull(path, height>0)` 的 200px 解码走有界 LRU（96，键含文件时间戳自失效）；全尺寸解码（`height==0`，QuickLook / 复制 / 哈希）**不得缓存**，避免大位图常驻。`Realize()` 只能用复用字段 `wanted` / `toUnrealize`，`UpdateRopeGradient()` 只能用 `gradientCards`，禁止每帧新建集合或 LINQ。搜索框 `TextChanged` 走 90 ms `searchTimer` 防抖，`SetQuery`（截图）与 `OnKey` 命令键必须 `FlushSearch()` 才能看到即时结果。
- **0.12.0 输入焦点**：搜索框有文字且获得焦点时，Left/Right/Home/End/Space/Delete 属于光标编辑，`OnKey` 必须让位给 TextBox，不得切卡片。所有 `Copy()` 失败分支必须 `Notify(S.CopyFailed)`，不得静默。
- **0.12.1 剪贴板位图生命周期**：`DataObject.SetImage()` 只保存 `Image` 引用，`System.Drawing.Bitmap` 及其 backing `MemoryStream` 必须存活到 `Clipboard.SetDataObject()` 完成之后再释放（放在最后的 `finally` 与 `!placed` 提前返回里），不得用 `using` 把它们限制在 `case` 块内。否则钉钉 / Chromium 读到的 CF_BITMAP/CF_DIB 是失效句柄产生的损坏位图，提示「图片文件损坏」；0.9.2 补的标准 MIME 格式本身是无损的，不要去动它。
- **0.13.0 读取前预检**：`Native.ClipboardDataSize()` 返回 0 表示「格式不存在或剪贴板正被占用」，此时**降级到旧的读取后检查路径**，不能直接丢内容；超限才拒绝并写 `Diag.Warn`。像素上限必须用 `SizeLimits.WithinPixelLimit()` 的除法比较，不得改回 `width * height`。单条上限来自 `Settings`，不再硬编码。
- **0.13.0 内容判别**：只能由 `ClipboardContentPolicy.Choose()` 决定卡片类型，不要在 `Watchers.Capture()` 里恢复「文件优先」的旧顺序——聊天软件复制图片会同时放缓存路径和位图。缓存图来自 Temp / LocalAppData / RoamingAppData；扩展名用 `ImageFormats.FromExtension()`，**不能**用 `TryMatch()`（后者只匹配剪贴板格式名）。未知扩展名必须重编码为 PNG，避免文件扩展名和 `ImageFormat` 不一致。
- **0.13.0 预算语义**：点「应用预算」只写设置草稿并预览会清理多少条，真正删除发生在保存后的 `store.Sweep()`。`SweepPreview(draft)` 只计算 victims、绝不调用 `Remove()`。固定卡片与便签不参与任何预算；总量超限按时间从旧到新删。用量统计是增量维护的（`Track()`），只有 Load / 外部改图 / `Settle()` 才 `RecomputeUsage()`，不要在每次 `Add()` 里重新编码全部文本。`Sweep()` 现在返回删除条数，调用方可忽略。
- **0.13.0 恢复提示**：`.bad.<UTC>` 是隔离的损坏文件，`.bak` 是可恢复的第二副本，两者语义不同。`Settings.LoadRestored` 只在 `clips.json` 真的从 `.bak` 还原时置位，`AppController` 用它选择「已从备份恢复」提示；不要把它和 `LoadRecovered` 混用。备份失败退避 15 分钟，不能让磁盘故障卡住每次保存。
- **0.13.0 就地提示与主题**：Banner 只在 `IsOut && Stage == null` 时显示（离屏截图不出现），4 秒自动收起，显示时临时长高窗口、收起即恢复，因此 `PanelHeight` / 截图布局不变。`Theme.Names` 与 `S.ThemeNames` 必须同序同长（当前 7 项：soft / silver / linen / porcelain / graphite / ink / blueprint）；新增主题要逐字段写满 `ThemePalette`，不许只 `Copy()` graphite 后改两三个颜色。按类型配色的 WCAG 保护仍由 `CardTints.SafeInk` 负责，不随主题走。
- **0.14.0 样式与几何（已由 0.20.0 取代）**：`LineStyles` / `PegStyles` 仅保留用于旧 `settings.json` 迁移，不再出现在 UI；现由 `Ornaments` 的两套体系决定线宽与 `PegDrop`。切换体系不改变卡片 `SizeOf` 与水平坐标 `xs`，但 `PegDrop` 会随体系变化（34 / 20），须同步窗口高度。固定卡与便签必须保持各自的视觉区分，`Theme.Names` 与 `S.ThemeNames` 仍须同序同长。
- **0.19.0 / 0.20.0 外观约束**：7 个主题 id 与 `Theme.Names` / `S.ThemeNames` 顺序长度不变；0.20.0 新增 13 个材质字段（Vine / Leaf / Bloom / WingA / WingB / WingLine / Ribbon / RibbonHi / RibbonShade / ClaspA / ClaspB / ClaspShade / ClaspPin），每套主题须逐字段写齐。`ropeShade` / `ropeHi` / `rope` 共享同一 `rope.Data`，`UpdateRopeGradient()` 的可见视口切片与笔刷池不得改回每帧新建；花藤叶花仅在 `Relayout()` 生成。改 `PegDrop` 或卡片基准尺寸必须同步 `TallestCard` / `WidestCard` / `BarTop` / `PanelHeight`。`clips.json` / `journal` / `archive.json` / 搜索索引与黄金签名不变。
- **0.14.0 大规模历史**：`byHash` / `unpinnedCount` / `oldestUnpinned` 必须与 `Items` 同步（新增、删除、去重、置顶、改 Hash 都要更新），否则清理早退会漏删；新增影响顺序的变更仍需 `BumpRank()`。搜索索引 postings 按 `ClipItem` 实例作键，禁止改回列表下标——置顶 / 去重移动卡片会让所有下标失效。所有直接改 `Items` 的新路径都要显式调用 `Index.Add/Remove/Update/Reset`。
- **0.14.0 持久化**：`clips.json` 仍是可读快照，但不能再假定每次保存都整表重写；`clips.journal` 的帧格式是 `<UTF-8 字节数>\t<json>\n`，尾部无 `\n` 的半条必须忽略并截断。回放操作要幂等（按 `Id` 查找），压缩快照成功后才能清空日志；`.bak` / `.bad` 与 `Settings.LoadRestored` / `LoadRecovered` 的语义不得混用。
- **0.15.0 启动与写盘**：回放必须逐条等价于旧的线性路径（重复 Id 取第一个、原位替换、首节点 bump 不计数），实现位于零依赖的 `JournalReplay.cs`，禁止改回按列表下标的写法。启动期任何改动 `Items` 的路径都要置 `loadDirty` 或返回 true，否则该变更尚无 journal 记录，崩溃即丢失。后台压缩只能截断快照已覆盖的 journal 字节数（`TruncateKeeping`），不得用 `Clear()` 删除并发新增；`Dispose()` 必须先等待后台任务再写最终快照。`.bak` 仍按 500 次保存 / 24 h 滚动，阈值 2000 只影响非备份压缩。`_verify` 里的搜索黄金签名是 v0.14.0 的结果冻结，v0.16.0 改索引后必须保持一致。
- **0.16.0 搜索分片**：分片只改变「何时建索引」，绝不改变「如何评分排序」。`BuildNorm()` 是 Norm 的唯一定义，`Insert()` / `CommitShard()` / `NormOf()` 兜底必须共用，拼音全拼 / 首字母 / ü-v 变体一个都不能少，否则黄金签名会变。`Candidates()` 的 `null`（短词全扫）与空集（postings 未命中）语义不同，未索引卡只能在 `MatchTerm()` 层并入，`allowed` 必须来自 `source` 全集而非 `byItem`。后台线程只做纯函数 `BuildNorms()`，`TakeShard` / `CommitShard` / `ReturnShard` 与全部增量变更都在 UI 线程；generation 变化即丢弃旧分片，构建期间被 `Remove` 的卡不得复活。
- **0.17.0 冷数据归档**：归档默认关闭（`ArchiveEnabled=false`），未开启时行为与 0.16.0 完全一致；开启后只搬移超过 `ArchiveAfterDays` 且未固定、非便签、`LastUsedMs` 也过期的卡。`archive.json` 走 `AtomicFile.WriteText` + `JsonRobust.MergeList`，损坏时隔离为 `.bad` 视为空，绝不静默丢弃或阻塞启动。搜索索引的 `source` 必须是 `AllCardsView`（`Items ∪ archived`），`Reset(allCards, Items.Count)` 保证归档卡始终留在兜底路径；命中归档卡须经 `Recall()` 移回 `Items` 并 `Index.Promote()` + `RebuildLookup()` + `BumpRank()`，避免索引重复与卡片操作失效。`ClearUnpinned()` 必须同步清空归档，否则用户清空历史后归档卡会在搜索中复现。`.bak` / `.bad` / `clips.journal` 语义一字不改，黄金签名 `D2E399FD…` 不变。

---

## 3. 版本规则（强制）

- 主.次.修：**新增功能 → 次版本 +1**；只修缺陷 → 修订号 +1；破坏性/数据格式不兼容 → 主版本 +1；混合按最高档升一次。
- 唯一版本源是 `shengyi.csproj` 的 `<Version>`；必须同步 `installer/shengyi.iss` 的 `#define AppVersion`，并在 `CHANGELOG.md` 顶部新增条目。
- `check-version.ps1` 校验一致性、递增与 CHANGELOG；`build-release.ps1` 自动调用，不通过直接拒绝打包。产物名与 Release tag 都从 csproj 派生，不要覆盖旧 Release 资产。
- **只改工程脚本 / 文档不算产品功能，不升版本**；但会改变源码包内容，需要重跑一次 `build-release.ps1`。

---

## 4. 发布流水线：一次调用完成

旧流程有回环：脚本把 `docs/` 打进源码包，但截图必须用脚本产出的新 exe 渲染，于是「打包 → 重拍 → 包过期 → 再打包」，一次发版曾重复 5 次全量打包。现在截图生成已并入脚本内部：

```
check-version（自动）
  → dotnet publish（便携 exe）
  → ISCC（安装引擎）+ .NET Framework 编译安装窗口
  → 用本次构建的 exe 重拍 docs/*.png 与 setup-*.png   ← 关键：在打 zip 之前
  → 拷贝源码 + docs + scripts → 压缩 src.zip
  → check-release（自动：版本、截图、源码包一致性、产物摘要）
```

```powershell
powershell -File scripts\build-release.ps1 -Iscc "D:\App\Develop\Inno Setup 7\ISCC.exe"
```

- 截图进程必须**显式等待**：`--shots` / `--shot` 都是 GUI 子系统程序，PowerShell 的 `&` 不会等它们退出，脚本可能在渲染写完前就把 `docs/` 打进 zip（`check-release` 之前确实抓到过这种半渲染状态）。脚本用 `Start-Process -Wait -PassThru` 并检查退出码。
- 一次运行即产出三件一致产物，**不要在打包之后再手工重拍或改代码**。
- `-SkipShots` 可跳过截图（例如渲染环境异常），但此时 `docs/*.png` 可能残留旧版本号，`check-release.ps1` 只比对字节一致性、不做图像文字识别，发布前需目视确认。
- `check-release.ps1` 也可单独运行：它比对源码包内 `docs/*.png`、`src/*.cs`、`scripts/*.ps1` 与仓库的 sha256，能直接发现「改了文件但没重打包」。
- 「打包后又改了一行」会让源码包立刻过期——这是本仓库最常见的隐性返工来源。

---

## 5. 建议的改动流程

1. 读本文件 + README 模块表，确认是否触碰第 2 节的约束。
2. `scripts\impact.ps1 -Keyword <关键词>` 拿命中与必查清单。
3. **代码冻结**：源码、文案、断言、README、CHANGELOG、版本四处一次性改完。
4. `dotnet build -c Release` 零警告；`_verify` 全 PASS；`--preview` 冒烟。
5. 只跑**一次** `build-release.ps1`（内含截图 + `check-release`）。
6. 必要时再发布；远端推送与 Release 由仓库外的 `sync_release.py` 处理。

---

## 6. 环境与已知陷阱

- PATH 里的 `dotnet` 只有运行时；可用 SDK 在 `C:\Users\wangrt\AppData\Local\Temp\dotnet-sdk\dotnet.exe`（8.0.427）。脚本会自动回退。
- Inno Setup 7.1.1 装在自定义路径 `D:\App\Develop\Inno Setup 7`，脚本探测不到，需传 `-Iscc`。
- **UTF-8 BOM**：`.iss`、`installer/shell/Setup.cs`、`scripts/*.ps1` 含中文时必须带 BOM，否则 Windows PowerShell 5.1 / ISCC / .NET Framework 编译器按 ANSI 读会乱码。`check-version.ps1` 用 `Get-Content -Raw` 只匹配 ASCII 版本号，不受影响。
- 安全删除钩子会包装 `Remove-Item -Recurse`；脚本清 dist  intermediates 用 .NET `Directory.Delete`。
- 旧便携 exe 可能被正在运行的实例占用；脚本跳过覆盖并提示，不结束用户进程。
- 安装程序未签名，首次运行会触发 SmartScreen。
- GitHub 远端提交用 REST API，本地 git HEAD 常落后于远端，**不要直接 `git push`**；PAT 只在进程内传递、不落盘、用后吊销。源码包上传易被代理 502 打断，`sync_release.py` 按 asset digest 幂等判断，失败直接重跑即可。
