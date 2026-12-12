# Vesper「午夜钢蓝 × 晚星金」主题（v4）

**2026-12-12 · 已实施，维护者已确认验收通过**

**批准范围**：维护者于 2026-12-12 批准第 5 节的两个配色文件和四份图标资源。深色 `Surface` 与 `FollowApp` 背景统一为 `#0E1525`，设置卡片通过 1px 描边与底槽分隔。

应用图标、浅色与深色主题、终端的「跟随应用主题」共用一套配色。狐狸身上的钢蓝标识选中和焦点，夜蓝与月白构成工作面，暖金只点亮图标中的一颗星。工作台里的琥珀色留给广播、重连、审批和警告。

下图展示工作区用色，选中底色为 `AccentSubtle` 叠加在 `Surface` 上的结果。

```mermaid
flowchart LR
    L["浅色 · Background<br/>#EEF3F9"] --> LS["Surface · 终端<br/>#FFFFFF"]
    LS --> LH["host-row.active<br/>#E6EDF2"]
    LH --> LA["Accent · 激活条<br/>#3F729B"]
    D["深色 · Background<br/>#090E1A"] --> DS["Surface · 终端<br/>#0E1525"]
    DS --> DH["host-row.active<br/>#18293E"]
    DH --> DA["Accent · 激活条<br/>#80A7C7"]
    style L fill:#EEF3F9,stroke:#CBD5E1,color:#0E1525
    style LS fill:#FFFFFF,stroke:#CBD5E1,color:#0E1525
    style LH fill:#E6EDF2,stroke:#3F729B,color:#0E1525
    style LA fill:#3F729B,stroke:#3F729B,color:#FFFFFF
    style D fill:#090E1A,stroke:#30455C,color:#EEF3F9
    style DS fill:#0E1525,stroke:#30455C,color:#EEF3F9
    style DH fill:#18293E,stroke:#80A7C7,color:#EEF3F9
    style DA fill:#80A7C7,stroke:#80A7C7,color:#0E1525
```

## 1. 设计取舍

迭代前，[狐狸图标](../../../src/Vesper/Assets/vesper-app-icon.svg)为白底亮钴蓝，[应用主题](../../../src/Vesper/Settings/VesperTheme.cs)的种子为 `#5E6AD2`，[浅色终端](../../../src/Vesper/Settings/TerminalColorSchemes.cs)光标为 `#264EE8`。用户从 Dock 进入工作台、选中主机、开始输入时，会依次看到三种不同的蓝。

| 方案 | 收益与代价 | 决定 |
| --- | --- | --- |
| 只换图标 | 修改少，但工作台仍是紫蓝，光标仍是亮钴蓝 | 不采用 |
| 深蓝狐狸叠深底，AI 空态加金色 | 图标暗部 `#12233B` 对底板 `#090E1A` 仅 1.22∶1，缩小时狐狸轮廓容易消失。金色 `#F2B249` 对白底仅 1.87∶1，且容易与广播、待审批混淆 | 不采用 |
| **统一钢蓝，按用途分配明暗** | 对齐图标、工作面和终端。需要修改矢量源、同步导出三份图标资源，并复核双主题的透明叠色 | **已采用** |

直接更新现有主题。保留现有浅色、深色和跟随系统的外观机制，不新增主题选择器、持久化字段、兼容分支或外部依赖。

## 2. 图标定色

以本轮认可的深底钢蓝狐狸预览为配色参考。几何以仓库中的 `vesper-app-icon.svg` 为准，保留现有路径、比例、微笑、四角星位置、圆角外透明区和留白。只调整填色、渐变及原有描边、阴影的颜色，不嵌入位图。

| 原图部位 | 目标色与处理 |
| --- | --- |
| `tile` | 从上到下 `#0E1525 → #090E1A`。原浅色外描边换成 `#223247`，保持宽度。投影用 `#090E1A`，保留原透明度 |
| `ear`、`fur`、`tail` | 保留各自的渐变方向。耳朵和卷尾从 `#669AC2` 过渡到 `#3F729B`。头部与身体共用的 `fur` 在 0%、56%、100% 处依次用 `#669AC2`、`#4B80AA`、`#3F729B`，保证外缘可见 |
| `fold`、独立填色的前爪 | 褶皱改用 `#1E3A5F` 并保留原透明度曲线。前爪原 `#264EE8` 改为 `#3F729B`，深色阴影只留在身体内部 |
| 耳内、双颊、尾尖、眼鼻 | 三处白色填充统一为月白 `#EEF3F9`，眼鼻改为 `#090E1A` |
| 晚星 | 原 `#FBA918` 改为 `#F2B249`。只留一颗，不加光晕 |

外缘钢蓝对底板最亮端约 **3.55∶1**，星星约 **9.75∶1**。以 16、32、64、128px 实际缩图判断耳朵、尾巴和脸颊能否分开。顶栏 15px 与空标签页 32px 继续用现有单色 `VesperTheme.Glyph` 和 `PathIcon`，避免把完整底板塞进工作区。

## 3. 工作台双色板

沿用 [AppSetup.UseArcApp](../../../src/Vesper/AppSetup.cs) 对 `VesperTheme.Configure` 的调用。在现有 `vesper-slate` 预设的 `ForLight` / `ForDark` 中调整中性色。只为 `theme.Accent` 指定一次 `#3F729B`，由[项目锁定](../../../Directory.Packages.props)的 TKCode.Arc 1.3.3 派生交互色。下表最后两行是 `ArcPalette.Resolve` 的派生结果，验收时核对，代码中不重复设置。

| Token | 浅色 | 深色 | 使用位置 |
| --- | --- | --- | --- |
| `Background` | `#EEF3F9` | `#090E1A` | 窗口底槽、Dock 缝隙、设置公共底色 |
| `Surface` | `#FFFFFF` | `#0E1525` | 工作面、终端、设置卡片和日志面板 |
| `SurfaceMuted` | `#F4F7FB` | `#142031` | 侧栏、表头、悬停、AI 通知 |
| `SurfaceRaised` | `#FFFFFF` | `#192434` | AI 输入框与浮层 |
| `BorderSubtle` | `#DCE3EE` | `#223247` | 卡片分隔、面板边缘、输入框静息边框 |
| `Border` | `#CBD5E1` | `#30455C` | 输入框、次级按钮 |
| `BorderStrong` | `#94A3B8` | `#48617A` | 悬浮边界与强调分隔 |
| `Foreground` | `#0E1525` | `#EEF3F9` | 正文、标题、终端默认文字 |
| `TextSecondary` | `#475569` | `#9AB0C1` | 地址、时间戳、文件属性与审批说明 |
| `TextMuted` | `#5D6D84` | `#7F8FA5` | 弱提示和离线点 |
| `Accent` | `#3F729B` | `#80A7C7` | 当前主机蓝条、焦点、Agent 日志、文件夹图标 |
| `AccentSubtle`（ARGB） | `#213F729B` | `#363F729B` | 选中底、AI 空态底与用户消息气泡 |

深色主面与底槽都接近夜色，靠已有细边框分区，不额外加宽缝隙。浅色保留纯白工作面，把月白留给外围。渐变只用于完整图标，窗口、标签、工具栏和消息气泡都保持平面色。

### 界面落点

| 场景 | 应看到的结果 |
| --- | --- |
| 顶栏、终端标签与主机 | 顶栏狐狸跟随 `Foreground`。面板已展开用 `SurfaceMuted`，当前面板用 `AccentSubtle`，广播开启仍用 `Warning`。标签维持 Arc 原生选中与焦点。激活主机保留淡底和 2px 实色条，标签文字无框 |
| AI 空态、对话和输入 | 40×40 柔底中只放钢蓝 Server 图标。用户消息用淡底与正文色，助手回答留在工作面。输入框静息为 `SurfaceRaised + BorderSubtle`，聚焦边框为 `Accent`，不出现品牌金 |
| 日志与状态 | Agent 标识用钢蓝。成功、连接中或重试、错误分别沿用 `Success`、`Warning`、`Danger`。保留 `LogsPane.Background=Surface`，警告头用 `TextSecondary`，配 2px 警告条与 `WarningSubtle` 底，自动隐藏展开也一致 |
| 设置与远程文件 | 设置根 Grid、已知主机子页共用底色，卡片为 `Surface`。文件夹图标用钢蓝，拖入边框和选中行沿用原绑定，拖入时仍能辨认已选行、权限和时间 |
| 审批与主机指纹 | 普通审批和首次核验保留警告色，高危审批与公钥冲突用危险色。遵守[指纹核验决定](../implemented/ssh-host-key-verification-and-keepalive.md)，冲突时「取消」保持 `Primary`，「替换旧指纹并连接」保持 `Danger`。不重绘原生反色按钮 |

### 终端只联动 FollowApp

| 配色 | 默认前景 | 背景 | 光标 | ANSI 0 |
| --- | --- | --- | --- | --- |
| `_appLight` | `0x0E1525` | `0xFFFFFF` | `0x3F729B` | `0x24292F`，保留 |
| `_appDark` | `0xEEF3F9` | `0x0E1525` | `0x80A7C7` | `0x788290`，保留 |

只改两处 `Create` 的默认前景、背景和光标实参。深色旧光标与 ANSI 4 同为 `0x79C0FF`，禁止全局替换。两套 ANSI 数组、扩展色表、欢迎横幅的 ANSI 控制序列和七套命名配色保持原样。

沿用 [AppSettings.TrackTheme()](../../../src/Vesper/Settings/AppSettings.cs) 的判断。仅在跟随应用且实际深浅发生变化时，主题切换通过 `NotifyTerminalColorsChanged()` 通知 [SshSessionService.ApplyColorScheme()](../../../src/Vesper/Services/SshSessionService.cs) 和 [GlobalSettingsWindow.UpdateTerminalPreview()](../../../src/Vesper/Views/GlobalSettingsWindow.axaml.cs) 同步刷新。两处都经 `ResolveTerminalColors()` 获取配色。

## 4. 对比度预估与验收门槛

以下为设计阶段的 sRGB 相对亮度计算，半透明底按 8 位通道合成后取整。普通文字至少 4.5∶1，状态图形至少 3∶1，按未舍入结果判定。实际渲染的取色结果见第 7 节。

| 前景与实际底色 | 浅色 | 深色 |
| --- | ---: | ---: |
| 正文 / 主工作面（同终端默认前景） | 18.22∶1 | 16.33∶1 |
| Accent / 主工作面（同终端光标） | 5.13∶1 | 7.17∶1 |
| 聚焦边框 / AI 输入框 | 5.13∶1 | 6.16∶1 |
| TextMuted / 四种常规底色中的最低值 | 4.72∶1 | 4.75∶1 |
| 激活条、AI 图标 / 选中底 | 4.34∶1 | 5.80∶1 |
| 离线点 / 选中底 | 4.46∶1 | 4.47∶1 |
| 主机详情 TextSecondary / 选中底 | 6.41∶1 | 6.56∶1 |
| 警告日志标题 / WarningSubtle 叠 Surface | 6.52∶1 | 5.92∶1 |
| 终端 ANSI 0 / FollowApp 背景 | 14.65∶1 | 4.68∶1 |

- **选中主机。** 浅色选中底上的钢蓝只有 4.34∶1，适用于图标和指示条。离线点颜色也低于文字门槛，主机名和详情继续用 `Foreground` 和 `TextSecondary`。
- **自动隐藏的 AI 面板。** 展开后，普通审批底叠在 `SurfaceRaised` 上约为 `#3E3C2E`。[审批理由小标题](../../../src/Vesper/Views/MainView.axaml)使用原次级文字 `#94A3B8` 只有 4.33∶1，改为 `#9AB0C1` 后约 4.95∶1。
- **远程文件。** [DropTarget 与 FileList](../../../src/Vesper/Views/RemoteFilesWindow.axaml) 在拖入和选中同时发生时，可能叠两层 `AccentSubtle`。按 `Surface` 底估算，文件属性文字为 5.48∶1 / 5.35∶1。验收以窗口实际底色取样为准。

## 5. 已批准的实施范围

| 文件 | 唯一改动 |
| --- | --- |
| [VesperTheme.cs](../../../src/Vesper/Settings/VesperTheme.cs) | 更新 Accent 种子与双色板，保留预设名、单色路径和初始化方式 |
| [TerminalColorSchemes.cs](../../../src/Vesper/Settings/TerminalColorSchemes.cs) | 按第 3 节调整 FollowApp |
| [vesper-app-icon.svg](../../../src/Vesper/Assets/vesper-app-icon.svg) | 按第 2 节重配色，作为唯一导出源 |
| [vesper-app-icon.png](../../../src/Vesper/Assets/vesper-app-icon.png) | 同步导出 1024×1024 RGBA，供窗口、运行时 Dock 与两份 README 使用 |
| [vesper.ico](../../../src/Vesper/Assets/vesper.ico) | 同步 16、24、32、48、64、128、256px，供 Windows 应用图标使用 |
| [vesper.icns](../../../src/Vesper/Assets/vesper.icns) | 同步现有 10 个图像槽，保持资源一致 |

共 **6 个文件**。[Vesper.csproj](../../../src/Vesper/Vesper.csproj) 已嵌入 PNG 并指定 ICO，[MacPlatform.ApplyDockIcon](../../../src/Vesper/MacPlatform.cs) 读取同一 PNG。现有[发布流程](../../../.github/workflows/release.yml)未将 ICNS 打入应用包，本次不调整分发方式。

各窗口复用现有 Token，不改 AXAML、ViewModel、按钮文案、自动化名称、会话服务或设置格式。保留[界面与终端字号独立](../implemented/interface-typography.md)的决定。Native AOT、编译绑定和依赖版本保持不变。

## 6. 回归验收清单

1. **先确认构建版本。** 使用同一份新构建检查图标与界面。核对 SVG 路径与原版一致、透明区无白边，逐尺寸查看 PNG、ICO、ICNS，实看 macOS Dock、窗口图标及 Windows 应用图标。不能只看 1024px 原图。
2. **同时打开主窗口、设置、主机编辑与远程文件。** 浅 → 深 → 浅切换，复查四个设置分区与已知主机子页。已打开窗口、弹层及焦点即时更新，无旧紫蓝残留。设置预览和实际终端的默认色一致。
3. **复核终端隔离。** 启动与未连接清屏横幅一致。对 One Dark、Tokyo Night、Catppuccin Mocha、Dracula、Nord、Solarized Dark、GitHub Light 逐一切主题，对比前景、背景、光标和 256 色表，逐项不变。
4. **复核尺寸和交互。** 保持 Dock 内边距 3、间隙 4、标签高 26。默认 1280×800 同环境下终端行列数不减少。最小 800×520、侧栏 190px，中英文与 12–18 七档字号下点击蓝条仍触发行按钮，`IsHitTestVisible="False"` 保留，多选时隐藏蓝条，勾选不切换会话。
5. **取色复核。** 对照第 4 节检查常驻和自动隐藏的面板、AI 空态和对话、普通与高危审批、警告日志、广播与指纹冲突。远程文件重点覆盖 `DropTarget.drag-over` 与 `FileList` 已选行的双重叠色，实测小字和文件夹图标。使用回环服务与模拟数据。
6. **执行工程检查。** `dotnet build Vesper.slnx` 零警告、零错误，`dotnet format Vesper.slnx --severity info --verify-no-changes` 通过。覆盖 `GroupBindingTests`、`RemoteFilesWindowTests`、`SessionApprovalTests`，具备 `tests/requirements.txt` 环境时执行 `dotnet test Vesper.slnx -c Release`。已有测试不覆盖最终渲染色值，需保留上述取色与目视验收。

## 7. 验收依据（2026-12-12）

- `dotnet build Vesper.slnx` 0 警告、0 错误，格式检查通过。Release 回归 36 项全部通过，使用隔离的回环服务与模拟模型。
- Release 的 Avalonia Headless / Skia 渲染中，主窗口、设置、主机编辑与远程文件同时打开，浅 → 深 → 浅切换同步。终端与设置预览一致，七套命名配色的默认色及 256 色表不随主题变化。1280×800 下保持 87 列、30 行。800×520 与 190px 侧栏下，双语、双主题、七档字号的 28 组蓝条命中检查通过。
- 按渲染底色和前景色计算，深色设置卡片 `#0E1525` 与底槽 `#090E1A` 为 1.06∶1，1px 描边 `#223247` 对卡片为 1.40∶1。深色警告日志标题为 5.86∶1，自动隐藏的 AI 审批理由小标题为 4.95∶1。远程文件拖入叠选中时，实际底层为窗口 `Background`，合成底色为浅色 `#C3D5E2`、深色 `#1D344C`，属性文字分别为 5.03∶1、5.68∶1。
- 已核对原始 SVG 路径和透明度、PNG 透明圆角及投影、ICO 七档和 ICNS 十个图像槽。macOS Release 已启动并目视确认 Dock 图标。Windows 已核对构建产物中的七档图标数据，未在 Windows 桌面实测。
- 维护者查看新版界面后确认通过，保留深色工作面及终端背景 `#0E1525`。
