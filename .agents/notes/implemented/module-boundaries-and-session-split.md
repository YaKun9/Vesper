# 会话传输边界与 `SshTransport` 首期拆分规范

- **状态**：已实施并验收（2026-11-27）
- **批准范围**：在现有 `Vesper` 项目内抽出 `SshTransport`（`src/Vesper/Services/SshTransport.cs`），保留 `SshSessionService` 对外公开契约；终端核心、AI 会话/审批与 UI 绑定仍归 `SshSessionService`，不改动 `SettingsStore`、`CredentialVault` 等其他模块。

## 要解决的问题

`src/Vesper/Services/SshSessionService.cs` 原先超过 940 行，把 **SSH/SFTP 网络传输生命周期**、**终端核心渲染**、**AI 会话与审批状态** 以及 **Avalonia Dock/UI ViewModel** 全部耦合在同一个类里。

其中最危险的耦合在于：**同一个标签页对象可以反复重连，UI 标签页没有换，底层的 `SshClient`/`SftpClient`/`ShellStream` 却已经换了**。传输连接、读循环、释放顺序与 UI 绑定全部挤在同一个文件里，导致：
- 任何连接逻辑调整都必须直接穿插在 UI 属性、多语言文案和 AI 审批状态之间，锁序与并发竞态极难守住；
- 后续扩展 SFTP 浏览、重连策略或新终端能力时，没有明确边界会继续把逻辑塞进 `SshSessionService`。

## 最终决定

为了不让规范与未改动模块（如已使用本地化异常文案的 `SettingsStore`、`CredentialVault`，以及暂不拆分的终端与 AI 状态）打架，首期只落地并固化一条边界 + 一条演进警戒线：

### 1. 已落地边界：`SSH.NET` 传输独占于 `SshTransport`

- **`SshTransport`**（`src/Vesper/Services/SshTransport.cs`）：
  - 独占 `Renci.SshNet` 资源（`SshClient`、`SftpClient`、`ShellStream`、`PrivateKeyFile`、`AuthenticationMethod`）、连接/断开生命周期锁、读循环、远端流写入、远端窗口缩放、远端命令执行与 SFTP 字节读取。
  - **严禁**引用 `Avalonia.*`（含 `Dispatcher.UIThread`）、**严禁**继承 `ObservableObject`、**严禁**依赖 `BadgeTone` 等 UI 展示类型。
- **`SshSessionService`**（现有会话入口，保留对外公开契约）：
  - 继续承担 UI/Dock 绑定（`IDockItem`、`ObservableObject`）、终端核心（`TerminalCore`、`InputEncoder`、`FrameUpdated`）与 AI 会话/审批状态（`AgentSession`、`PendingApproval`、`ChatMessages`）。
  - **不再直接持有或引用** `Renci.SshNet` 下的 `SshClient`、`SftpClient`、`ShellStream`、`PrivateKeyFile` 等底层连接对象。

### 2. `SshTransport` 与 `SshSessionService` 的四条并发与生命周期契约

1. **连接身份、实时状态读取与 PTY 定向写入**：
   - `SshTransport` 独占真实连接状态与单调递增的连接代际号（`long connectionId`）；`SshSessionService` 上的 `IsConnected` / `IsConnecting` 仅作 UI 展示映射。
   - **UI 状态通知**：跨线程投递到 UI 线程的回调在执行时，直接从 `SshTransport` 读取**当下真实连接状态与连接身份**再更新绑定，不重放排队时捕获的旧布尔值。
   - **PTY 副作用与定向写入**：`TerminalEffectsBridge` 排队的 PTY 应答必须绑定产生该应答时的 `connectionId`，由 `SshTransport` 按传入的 `connectionId` 在内部匹配目标流写入（已换代则丢弃）；标题与通知等 UI 副作用同样按 `connectionId` 丢弃旧连接残留。
2. **旧连接结束或替换时立即作废 AI 上下文与审批**：
   - 主动断开、发起重连、关闭标签页，以及当前连接的读循环退出时，由 `SshSessionService` 立即取消正在运行的 AI 回合、清空 `PendingApproval` 与 `AgentSession`；不得把失效逻辑仅寄托在可能被丢弃的延迟 UI 通知上。
3. **读缓冲区同步消费**：
   - `ReadLoopAsync` 复用的 8192 字节缓冲区必须通过同步回调交由 `SshSessionService` 在读循环线程内即时写入 `_core.Write(ReadOnlySpan<byte>)` 并捕获不可变 `FrameSnapshot`，**严禁**把指向复用缓冲区的内存或切片排队给 UI 线程稍后读取。
4. **非阻塞关页与有序释放**：
   - 同步 `Dispose()`（如 `SessionManager.CleanupSession` 关闭标签页）只负责发起取消/关闭并登记异步关闭任务后**立即返回**，严禁在 UI 线程同步阻塞等待 I/O 退出。
   - `DisposeAsync()` 返回等待该同一个关闭任务的 `ValueTask`；该关闭任务等传输层的连接任务与读循环全部退出后，再在 `_coreLock` 内释放 `_inputEncoder` 与 `_core`。

### 3. 演进警戒线（不溯及既往、不设死板硬上限）

- **400 行评审警戒线**：当单类达到或超过约 400 行且准备**新增独立职责**时，应先停下来评估是否抽离协作者类，而不是继续往原类堆砌。
- **禁止假拆分**：严禁通过将同一坨耦合代码机械切分成多个 `partial class` 文件来规避规模评审（源生成器必需的 `partial` 除外）。

## 主要备选及其代价

| 方案 | 做法 | 代价 / 取舍 |
| :--- | :--- | :--- |
| **备选 A：拆分为多个 `.csproj` 程序集** | 按核心/SSH/UI 物理分项目 | 隔离最硬，但引入多项目 AOT 裁剪、构建配置与 `InternalsVisibleTo` 维护成本；且无法替代连接代际号等并发契约设计 |
| **备选 B：首期一次性拆完传输 + 终端 + AI + 设置** | 同步按四层红线重整全仓 | 改动面过大，回归风险高，且被迫同时重写原本稳定的 `SettingsStore`/`CredentialVault` |
| **采纳方案：首期单项目内只拆 `SshTransport`** | 保持单项目结构，先拆掉耦合最重、并发风险最高的 SSH.NET 传输层，保留现有会话入口 | 零项目拆分开销与 AOT 负担，范围可控；规范与代码完全自洽，后续有需要再逐块演进 |

## 验收依据与结果

1. **静态边界与构建检查（已通过）**：
   - `src/Vesper/Services/SshTransport.cs`（397 行）仅引用 `System.Text`、`Renci.SshNet`、`Vesper.Models`，零 `Avalonia.*`、`ObservableObject`、`BadgeTone` 或本地化文案引用。
   - `src/Vesper/Services/SshSessionService.cs`（745 行）已彻底移除 `Renci.SshNet` 引用，保留对外公开契约。
   - `dotnet format Vesper.slnx --severity info --verify-no-changes` 与 `dotnet build Vesper.slnx --no-incremental -c Release` 均为 **0 错误、0 警告、0 消息**。
2. **并发与行为契约核验（已通过）**：
   - **连接身份、实时状态与 PTY 写入**：`SshTransport.State` 提供当下 `(Id, IsConnecting, IsConnected)`，UI 回调均实时读取；`WriteToPty` 通过 `_outputConnectionId` 交由 `_transport.Write(id, data)` 按代际号匹配目标流。
   - **旧审批双向失效**：主动断开、重连、关页与读循环结束统一走 `DisconnectCore()` → 同步调用 `EndConnectionAgentContext()` 取消旧回合、清空 `_pendingApproval` 与 `_agentSession`（且 setter 校验取消态防回写）；迟到的旧连接通知被 `OnTransportChanged` 按 `id != state.Id` 拦截。
   - **凭据热更新与资源释放**：`ConnectAsync` 每次传入 `Profile.Clone()`，握手完成或失败后在 `finally` 释放全部 `AuthenticationMethod` 与 `PrivateKeyFile`。
   - **SFTP 降级与取消**：先建 `ShellStream` 再连 `SftpClient`；SFTP 失败仅在 `!ct.IsCancellationRequested` 时降级告警，用户取消中止整个连接。
   - **AI 工具返回值契约**：`ExecuteRemoteCommandAsync` 与 `ReadRemoteFileAsync` 保留 `SensitiveDataRedactor.Redact` 脱敏，远端文件保留 128 KiB 字节上限与 `StreamReader` BOM 识别。
   - **非阻塞关页与无死锁**：`Dispose()` 调 `_transport.CloseAsync()` 后立即返回，后台 `_drain` 负责网络断开与等待 `readTask`，`ReleaseCoreAfterIoAsync` 等待 `_connectTask` 与 `_drain` 退出后再释放 `_inputEncoder` 与 `_core`；`_lifecycleLock`、`_agentLock`、`_coreLock` 无反向嵌套。
