# AI 工具权限模式与会话授权

**状态**　2026-12-12，维护者批准按连接临时授权。P01–P06 已通过，基线为 `f516abe`。

## 1. 权限范围

```mermaid
flowchart TD
    UI["AgentAccessSelector.OnModeClicked"] -->|只读、标准| T["SshSessionService.TrySetAgentAccess"]
    UI -->|完全访问| S["SessionManager.CaptureFullAccess"]
    S -->|用户确认| G["TryGrantFullAccess · 复核标签、代际、服务、授权版本"]
    T --> C["SshSessionService.ChangeAccess"]
    G --> C
    C --> A["AgentAuthorization · 仅属于原会话"]
    A --> R["OpsAgentService.RunTurnAsync"]
    R --> F["GetAgent · 按权限构造工具集合"]
    F -->|全部模式| D["受限读取、固定探针与健康检查"]
    F -->|标准| P["ApprovalRequiredAIFunction · PendingApprovalItem"]
    P -->|收齐决定| U["ResolveApprovalAsync · 一次续接"]
    F -->|完全访问| E["ExecShellCommandAsync"]
    U -->|已批准| E
    E --> V["SshTransport.ExecuteRemoteCommandAsync · 提交前检查原授权"]
    V -->|通过| X["原连接提交一次"]
    V -->|撤销或失效| N["停止提交"]
```

| 模式 | 受限读取和固定检查 | 自定义 Shell 命令 |
| --- | --- | --- |
| 只读访问 | 保留原有范围、限读和脱敏 | 不向模型提供执行工具。旧请求也不能执行 |
| 标准访问，默认 | 同上 | 每条人工审批，整组决定完成后只执行获批项 |
| 完全访问 | 同上 | 以当前 SSH 账户自动执行，随原连接失效 |

[指令](slash-command-system.md)、普通文本和[图片](../proposed/ai-image-attachments.md)共用策略。任何模型输入都不能改变权限。终端、广播和 SFTP 手动操作不受此设置控制。SFTP 单独分析日志始终需要确认，无历史、附件和工具。

## 2. 用户如何授予和撤销

按维护者确认的交互，输入栏直接显示当前权限名称，完全访问使用琥珀色文字。确认框显示主机名、免审范围、误操作风险和授权期限。左侧为带警告图标的「开启完全访问」，右侧为默认聚焦的「取消」。账户、端口、协议、模型和服务身份仍由程序在授权时复核。授权只在当前 SSH 连接上生效，不写入主机配置或偏好。

- 生成中、正在执行或等待审批时不能提升权限。降权立即换授权版本、撤销未完成审批并取消在途回合。已送达的命令不能撤销，结果不明时明确标记，不重发。
- 同一主机也按标签隔离。切页不移动权限。确认过程中切走再切回，旧确认失效。断开、自动重连、关页或切换模型服务时撤销完全访问。只读限制在同一标签重连时保留。
- 保存失败、原样保存、语言切换、停止生成与清空对话都不改变本次授权。清空会作废待审批项。注入仅允许标准模式的原连接，不发送回车或广播。

## 3. 实现边界

按连接授权避免全局开关波及其他主机，也避免永久记忆授权影响下一次连接。代价是重连必须重新确认。风险提示只能辅助判断，不能代替审批。

[OpsAgentService](../../../src/Vesper/Services/OpsAgentService.cs) 复用协议客户端，按权限构建不同工具集合。切换语言重建工具提示。Messages 在协议边界单独传递系统指令，避免指令丢失或混入用户正文。完全访问不构造虚假审批响应。

[AgentTurnContext](../../../src/Vesper/Services/AgentAuthorization.cs) 固定原会话、连接、模型和授权版本。[SshSessionService](../../../src/Vesper/Services/SshSessionService.cs) 在连接结束时同步失效，进入审批锁之前取得连接代际。[SshTransport](../../../src/Vesper/Services/SshTransport.cs) 在排队后、发出命令前再次验证原授权。遵守[连接锁顺序](module-boundaries-and-session-split.md)，不持业务锁等待网络。日志保留会话、时间、人工或自动来源、脱敏摘要、拒绝或撤销及结果。

## 4. 验收

隔离配置、回环 SSH/SFTP、模拟模型。依据包含 [AgentAccessTests](../../../tests/Vesper.Tests/AgentAccessTests.cs)、[DoubleApprovalTests](../../../tests/Vesper.Tests/DoubleApprovalTests.cs) 和 [RemoteLogAnalysisTests](../../../tests/Vesper.Tests/RemoteLogAnalysisTests.cs)。以下统计与 C09、I06 共用一次协议矩阵，不重复计数。

| 编号 | 结果与证据 |
| --- | --- |
| P01 | 通过。同一命令在只读、等待审批、拒绝时分别执行 0 次，批准与完全访问各执行 1 次。三种模式都能运行原有五项健康检查。 |
| P02 | 通过。未连接、未确认、切页后返回、换代都不能授予旧权限。两个 macOS arm64 Native AOT 进程共用隔离配置，先在完全访问时保存，重新打开后恢复标准并要求审批。配置不含授权字段。 |
| P03 | 通过。同主机双标签和不同主机并发。逐项核对普通消息、内置指令、用户模板与图片请求的原会话、工具和日志。 |
| P04 | 通过。撤销后重新授权，排队和生成中旧操作送达 0 次。已提交才撤销的操作送达 1 次且结果标为未知。多审批组中的拒绝、降权、双击、换代和注入未误执行。 |
| P05 | 通过。协议、端点、模型、密钥分别保存后撤销。原样保存、保存失败及切换语言不撤销。停止和清空保持授权。两次回环断网自动重连分别验证完全访问回到标准、只读保留。完全访问下独立日志分析仍单独确认。 |
| P06 | 通过。Release 和 macOS arm64 Native AOT 各验证三协议 63 组、105 个请求。只读提供 4 个工具，标准与完全访问各 5 个。自动或批准后共收到 12 条自定义命令、45 条固定检查。恶意文字不能授权。双语、深浅主题与 258 像素宽的内容区验证警示、默认取消焦点、审批与停止入口。更新后的确认框两按钮等宽，回环验证关闭、Esc 和取消均保留标准访问，只有点击开启才授予完全访问。 |

在 Release 已连接回环会话单测 `AgentTurnContext.EnsureCurrent`，关闭分层编译，10 轮各 50 万次，完全访问校验中位 13.8 ns，当前线程新增分配 0 B。该数值不包括网络和界面刷新。
