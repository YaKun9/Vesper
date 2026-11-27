# SSH 主机指纹校验（Host Key Verification）与连接保活（KeepAlive）实施决定

- **状态**：已实施并验收（2026-11-27）
- **批准范围**：2026-11-27 维护者批准本版全部功能和验收场景，包括端点信任修订号、SSH/SFTP 指纹绑定、标签页确认、已知主机管理与保活设置。
- **目标范围**：在现有 `Vesper` 项目内补齐 SSH/SFTP 主机公钥指纹校验（首次信任 TOFU + 变更拦截）与连接保活（KeepAlive），同时严格遵守既有 `SshTransport` 边界、Native AOT 红线与 400 行类规模警戒线。

---

## 要解决的问题

1. **中间人攻击（MITM）安全缺口**：
   - `src/Vesper/Services/SshTransport.cs` 当前创建 `SshClient` 与 `SftpClient` 时均未订阅 `HostKeyReceived` 事件。锁定的 `SSH.NET 2026.0.1` 默认将 `HostKeyEventArgs.CanTrust` 设为 `true`，无条件信任任意服务端公钥，攻击者可拦截连接并窃取凭据或篡改会话输出。
   - Vesper 已具备本地 AES-256-GCM 凭据库、敏感信息脱敏与 AI 命令人工审批，缺失主机指纹校验是当前安全模型里最明显的基础短板。
2. **空闲会话易被中间网络设备回收**：
   - `SshClient` 与 `SftpClient` 未配置 `KeepAliveInterval`。在 NAT、办公网或云防火墙环境下，长时间无交互的空闲连接容易被中间设备静默回收。

---

## 最终决定

### 1. 已知主机持久化：`KnownHostsStore`（独立 JSON + CAS 并发校验）

- **存储位置**：`AppPaths.KnownHostsFile`（位于 `AppPaths.AppDataDirectory`，即与 `settings.json` 同级的 `known_hosts.json`）。
- **持久化契约**：
  - 使用 `System.Text.Json` 源生成（`KnownHostsJsonContext`），严禁无参反射序列化（守住 Native AOT 红线）。
  - **端点索引与公钥比对**：按规范化端点 `(Host.Trim().ToLowerInvariant(), Port)` 索引，每个端点最多保存一把已信任公钥，比对时直接以 `CryptographicOperations.FixedTimeEquals` 核对原始公钥字节（`PublicKeyBase64` 解码后的字节），**不以算法名作为索引键**。算法名（`HostKeyName`，如 `ssh-ed25519`、`rsa-sha2-512`）仅作为展示元数据保存，既避免同一把 RSA 公钥因签名算法协商变化而重复弹窗，也彻底堵住“换算法绕过高危变更警告”的漏洞。
  - **端点信任修订号**：每个端点独立维护 `TrustRevision`。从未保存过的端点读取为修订号 0、无受信公钥。首次信任、替换、撤销及撤销后重新信任，均在同一写锁内将该端点修订号加 1，与信任状态一起原子保存。更新 `LastSeenUtc` 等展示信息时仅在当前公钥和修订号仍匹配时更新该字段，修订号保持不变。
  - **记录字段**：端点始终保存 `Host`、`Port`、`TrustRevision`。有受信公钥时同时保存 `Algorithm`（展示用）、`PublicKeyBase64`、`FingerprintSha256`（标准 OpenSSH 格式 `SHA256:<base64-without-padding>`）、`FirstTrustedUtc`、`LastSeenUtc`。撤销时清空公钥及其关联字段，持久保留端点和递增后的修订号。
  - **每次握手前重读最新记录**：首次 SSH 握手和用户确认后的第二次 SSH 握手各自在开始前从磁盘读取最新 `known_hosts.json`（不依赖可能过期的进程内存缓存），避免另一实例或设置面板删除记录后仍按旧缓存放行。
  - **写锁内预期快照校验（CAS）**：写入沿用 `FileSettingsStore` 范式（进程内 `Lock` + 独立锁文件 `known_hosts.json.lock` + 临时文件 + `File.Move(..., overwrite: true)` 原子替换；非 Windows 平台新建时设置 `0600` 权限）。首次信任、替换和删除均在写锁内重读最新文件，基于该文件修改目标端点。提交信任或替换决定时，以确认面板读取时的修订号和原公钥字节（可为空）为预期值：
    - 两者均匹配时，提交新公钥和递增后的修订号。
    - 两个面板基于同一修订号批准同一公钥时，后提交者重读到的修订号恰好加 1 且当前公钥等于目标公钥，直接采用这次提交的修订号，无需再写盘。
    - 其余冲突一律中止本次决定。即使当前公钥已回到面板最初看到的值（包括空值），过期面板也不能改写信任状态。

### 2. 校验策略：按端点严格 TOFU + 任意未收录新钥高危阻断

每次查表按 `(normalizedHost, port)` 读取该端点的唯一记录，分为三种结果：

| 状态 | 判定条件 | 处理行为 |
| :--- | :--- | :--- |
| **Matched（已信任）** | 该端点的已信任公钥与服务端公钥字节完全一致 | 直接放行，不触发确认 |
| **Unknown（首次连接）** | 该端点无受信公钥（从未保存或已经撤销） | 中止当次握手并在标签页内展示首次信任确认面板（`host:port`、算法、`SHA256:...` 指纹），用户选择「信任并连接」或「取消」 |
| **Mismatch（未知新钥 / 指纹变更）** | 该端点有受信公钥，服务端公钥字节与其不同（即使算法名相同） | **默认阻断**。在标签页内以高危样式并列展示已信任指纹和新指纹，提示潜在 MITM 风险；默认/主按钮为「取消连接」，仅提供显式危险次按钮「替换旧指纹并连接」（覆盖该端点旧记录，适配重装系统/重建实例等合法场景） |

- 「全局设置 → 终端」的「SSH 连接」分组提供保活间隔和已知主机管理（查看、复制指纹、删除）。列表只展示有受信公钥的端点。删除请求携带规范化端点、选中行的修订号和原始公钥字节。写锁内重读后，仅当修订号和公钥均匹配时才撤销该钥并递增修订号；否则只刷新列表。

### 3. 并发、握手超时与二次校验契约：两阶段预检 + 严格公钥绑定

`SSH.NET` 的 `HostKeyReceived` 是握手线程上的**同步回调**，直接阻塞等人工确认会触发 15 秒连接超时 / 服务端 `LoginGraceTime` 断连，且无法响应取消令牌。因此强制采用**两阶段预检**机制：

1. **第一阶段（快速同步查表）**：
   - 握手前从 `KnownHostsStore` 读取最新记录；`HostKeyReceived` 仅做无阻塞同步比对，绝不等待 UI。
   - 命中 `Matched` → 记录本次主连接验证通过的公钥字节 `verifiedHostKey`，设 `e.CanTrust = true` 正常完成握手。
   - 命中 `Unknown` 或 `Mismatch` → 捕获本次服务端公钥快照（算法、原始字节、`SHA256` 指纹）及该端点的预期状态（修订号及可为空的原公钥字节），立即设 `e.CanTrust = false` 终止本次尝试，并在 `ConnectCoreAsync` 中识别该专属结果（`HostKeyVerificationRequired`）。
2. **第二阶段（脱离握手后标签页内异步确认 + 严格绑定重连）**：
   - `ConnectCoreAsync` 先释放第一阶段的临时 `SshClient` 与认证对象，完全脱离 socket 超时约束后，调用注入的异步决策回调 `Func<HostKeyPrompt, CancellationToken, Task<HostKeyDecision>>` 等待用户在**发起连接的标签页内**完成确认。
   - 该决策回调与本次握手的 `CancellationToken`（及连接代际号）绑定：用户点击「断开」或关闭标签页时立即撤销确认请求；**迟到的确认回调既不能写入 `KnownHostsStore`，也不能启动第二次握手**。
   - 用户取消 → 走取消/失败路径并写告警日志，不落盘。
   - 用户批准（信任或替换）→ 先经 `KnownHostsStore` 的写锁 CAS 提交（核对第一阶段捕获的预期快照）；CAS 失败则中止连接并记录冲突告警；提交成功后，在同一 `ConnectCoreAsync` 调用内执行下述复核。
   - **第二次 SSH 握手严格绑定**：在发起第二次握手前重读磁盘，以此次读取为撤销生效的边界。当前修订号须等于上一步提交或采用的修订号，且受信公钥须等于刚批准的公钥。任一条件失效，立即中止。记录仍匹配才发起握手，`HostKeyReceived` 再将服务端公钥与刚批准的字节逐一比对。匹配后将其记为 `verifiedHostKey`；不匹配则终止连接。两处失败均不再次请求确认，网络握手在文件锁外执行。
3. **`SftpClient` 与 Rekey 的严格同钥绑定**：
   - **`SftpClient`**：紧接着建立 `SftpClient` 时同样订阅 `HostKeyReceived`，**只接受本次主 `SshClient` 实际验证通过的那一份公钥字节 `verifiedHostKey`**。若不符，保留主 SSH 终端、停用 SFTP 文件读取并明确记录「SFTP 主机指纹与主连接不符」告警，**绝不二次弹窗**。
   - **活动连接 Rekey**：主 `SshClient` 与 `SftpClient` 在整个活动生命周期内保持 `HostKeyReceived` 订阅；后续密钥重交换（Rekey）再次触发回调时，继续严格比对 `verifiedHostKey`，不符则拒绝。主 SSH 通过首次主机验证后也监听 SSH.NET 的 `ErrorOccurred`。若 Rekey 在公钥回调前已因 `KeyExchangeFailed` 中止，按连接代际和客户端实例断开当前会话并清除审批；仍在建立的连接保留首个错误，禁止移交。

### 4. 连接保活（KeepAlive）

- **目标界定**：`SSH.NET 2026.0.1` 的 `SendKeepAliveMessage()` 定时发送单向 `SSH_MSG_IGNORE`（对端无需回复），因此本期 KeepAlive 的目标是**减少空闲连接被 NAT/防火墙等中间设备静默回收**，**不承诺**据此在固定秒数内检测静默丢包断线。
- **配置与行为**：
  - 在 `AppSettings` 新增 `SshKeepAliveSeconds`（默认 `30`，允许范围 `0`–`600`，`0` 表示禁用），在全局设置中可配置并持久化。
  - `SshTransport.ConnectCoreAsync` 建立 `SshClient` 与 `SftpClient` 后，当配置值 `> 0` 时两条连接均设置 `KeepAliveInterval = TimeSpan.FromSeconds(seconds)`；为 `0` 时禁用（不发送保活消息）。
  - 当主连接实际读到 EOF 或网络异常时，继续由既有 `ReadLoopAsync` → `DisconnectCore()` 链路作废 AI 上下文与待审批项，不引入第二套断连状态机。

### 5. UI 呈现、模块边界与代码拆分

严守 `AGENTS.md` 与 `module-boundaries-and-session-split.md` 边界：

- **标签页内嵌确认（禁止主窗口模态阻塞）**：
  - 不采用 `ShowDialog(DialogOwner)` 阻塞主窗口，避免等待核对期间无法点击「断开」、切换其他标签页或关闭当前标签页。
  - 指纹确认以独立控件内嵌在发起连接的 `TerminalSessionView` 中（交互模式对齐现有会话内 AI 命令审批卡片），确认请求与本次握手 `CancellationToken` 及连接代际号绑定。
- **新增独立协作者，不继续往超 400 行类堆逻辑**：
  - `src/Vesper/Services/KnownHostsStore.cs`：已知主机模型（`KnownHostEntry`、`HostKeyPrompt`、`HostKeyDecision`、`HostKeyCheckResult`）、SHA-256 指纹计算、原子读写与 CAS 校验、`KnownHostsJsonContext`；零 `Avalonia.*` / 本地化 UI 依赖。
  - `src/Vesper/Views/HostKeyVerificationView.axaml`（及 `.axaml.cs`）：标签页内嵌指纹确认视图，保持编译期绑定（禁止 `x:CompileBindings="False"`），所有文案接入 `zh-CN.xlf` 与 `en-US.xlf`。
- **`SshTransport` 边界不变**：
  - `SshTransport` 仍零 `Avalonia.*`、`ObservableObject`、`BadgeTone` 与本地化文案引用；仅通过构造注入 `KnownHostsStore` 与 `Func<HostKeyPrompt, CancellationToken, Task<HostKeyDecision>>` 协作。
  - 锁序不变：异步确认等待与网络握手一律在 `_lifecycleLock` 之外执行。

---

## 主要备选及其代价

| 方案 | 做法 | 代价 / 取舍 |
| :--- | :--- | :--- |
| **备选 A：直接读写 `~/.ssh/known_hosts`** | 解析并写回 OpenSSH 原生文件 | OpenSSH 支持哈希主机名（`\|1\|...`）、通配符、`@cert-authority`、`@revoked` 等语法，自写解析器维护与安全风险高，且有写坏用户本机 SSH 配置的风险 |
| **备选 B：在 `HostKeyReceived` 同步回调中阻塞等确认** | 收到回调时阻塞握手线程等 UI 返回 | 受限于 15 秒连接超时与服务端 `LoginGraceTime`，且取消/关页时难以安全中断同步回调 |
| **备选 C：使用 `ShowDialog` 模态弹窗确认** | 照搬现有设置/编辑窗口的模态弹窗模式 | 等待期间锁死主窗口，用户无法点击断开、切标签或关闭当前标签页，多标签并发连接体验差 |
| **采纳方案：独立 `known_hosts.json`（CAS）+ 两阶段预检 + 标签页内嵌确认** | 独立源生成 JSON 持久化；握手内只做快路径查表，需确认时先退握手再在标签页内异步确认并严格绑定重连 | 首次信任或换钥时多一次握手。用户核对期间已释放第一次连接，其他标签可以继续工作。 |

---

## 验收场景

1. **静态与边界检查**：
   - `dotnet format Vesper.slnx --severity info --verify-no-changes` 与 `dotnet build Vesper.slnx --no-incremental -c Release` 均 0 错误、0 警告。
   - `SshTransport.cs` 与 `KnownHostsStore.cs` 零 `Avalonia.*`、`ObservableObject`、`BadgeTone` 引用；新增 `.axaml` 保持编译期绑定；所有新增 JSON 序列化走源生成。
2. **核心行为核验**：
   - **首次连接未知端点**：标签页内出现首次信任确认面板，展示 `host:port`、算法与 `SHA256:...`；点「取消」不落盘且中止连接；点「信任并连接」后写入 `known_hosts.json` 并自动连上终端。
   - **重复连接与同公钥算法名变化**：再次连接同一端点直接连入不弹窗；同一原始公钥以不同签名算法名呈现时同样直接放行。
   - **已知端点跨算法换钥 / 指纹变更**：对已有记录的端点，即使服务端换用另一种算法的新公钥，仍触发高危变更提示并默认取消；点「替换旧指纹并连接」后仅保存新公钥并连上；后续再次呈现旧公钥时触发高危确认。
   - **双标签并发冲突（CAS）**：两个标签同时看到同一旧指纹 A，标签 1 先批准 A→B 后，标签 2 再提交旧面板的 A→C 决定时被 CAS 拦截失效，不会覆盖 B。
   - **旧面板不能恢复已撤销的公钥**：两个标签首次连接同一端点，均在修订号 0 看到公钥 A。标签 1 批准 A 后修订号为 1；随后从设置页删除 A，修订号为 2，受信公钥为空。此时在标签 2 的旧面板点击批准，预期修订号 0 与当前修订号 2 冲突：磁盘仍为修订号 2、公钥为空，标签 2 不启动第二次握手。重新发起连接时，应基于修订号 2 展示新的信任面板。
   - **从旧列表删除**：设置页展示 A，另一标签将 A 替换为 B，再从旧列表点击删除 A。刷新后列表仍显示 B；重新连接并呈现 B 时直接通过。
   - **批准后的二次握手**：批准并保存 B 后，另一实例先删除 B 或将其替换为 C，本标签随后重读记录，两种情况下均应中止，保留最新磁盘状态。重读时仍为 B、但握手时服务端呈现 C，也应中止。以上情况均不再次弹出确认。
   - **SSH 与 SFTP 异钥隔离**：端点仅信任 A，主 SSH 以 A 连入、SFTP 呈现 B 时，SFTP 被拒并记录指纹不符告警，仅保留终端且不触发二次弹窗；主连接后续 Rekey 同样核对本次公钥。
   - **等待确认期间断开或关页**：标签页内等待确认时，主窗口可正常切换标签、点击「断开」或关闭该标签页；取消后确认面板立即撤销，迟到的确认不能写盘或启动第二次握手。
   - **KeepAlive 与已知主机管理**：`SshKeepAliveSeconds` 默认 30 秒生效（SSH 与 SFTP 两条连接均按配置发送保活流量），设为 `0` 时禁用；全局设置可查看并删除已知主机条目，删除后下次连接重新触发校验。

## 验收结果（2026-11-27，macOS arm64）

验收使用临时应用数据目录、Avalonia Headless 界面和仅监听回环地址的 AsyncSSH 服务。服务端分别控制每次握手的主机公钥、签名算法和活动连接的 Rekey，记录两条连接收到的保活消息。仓库内没有测试项目，验收程序在仓库外运行。

- 首次信任面板显示的 SHA-256 指纹与服务端独立计算值一致。取消后未创建信任文件；批准后同一次连接调用自动建立终端，并通过 SFTP 读取样本。再次连接直接通过。同一 RSA 公钥分别协商 SHA-256、SHA-512 签名算法均通过；换成另一算法的新公钥时，面板显示新旧指纹，取消保留原记录，显式替换后修订号递增。
- 双标签批准不同公钥时，后提交的过期决定被拒绝。批准后撤销，再点击另一旧面板时，磁盘仍保留撤销修订号，服务端未收到新的握手。三个独立写入进程同时更新同一文件，两个同端点同钥批准只递增一次，另一个端点的记录也保留。损坏记录触发读取错误，macOS 信任文件实际权限为 `0600`。
- 在存储与握手交界处，将撤销、换钥、撤销后重新信任同钥分别安排在提交与 `HostKeyVerification.PrepareRetry` 之间，三者均中止。另以真实网络握手验证：服务端在自动重试时改用另一把钥匙，会话中止且不会再次弹出面板。
- 标签页确认控件的编译绑定、取消、切换活动标签、断开和关页均已验证。断开或关页后执行旧确认不会写盘。设置页可复制指纹、删除当前公钥并刷新列表；从旧列表删除时保留已替换的新公钥。撤销后的新连接重新请求明确批准。
- SFTP 首次握手及活动连接 Rekey 返回异钥时，记录指纹不符告警并停用文件读取，主终端保持连接。主 SSH 同钥 Rekey 通过；异钥 Rekey 时 SSH.NET 报错后仍可能有挂起的终端读取，因此由传输层调用现有 `DisconnectCore()`，已核验会话断开并清除待审批项。
- 默认 30 秒时服务端在 SSH 与 SFTP 套接字上均收到 `SSH_MSG_IGNORE`。通过设置页保存 0 并重连后，观察 31 秒，两条连接均未收到保活消息。设置值 600 可保存并重新读取，加载超范围值 601 会失败。
- `dotnet format Vesper.slnx --severity info --verify-no-changes` 通过，`dotnet build Vesper.slnx --no-incremental -c Release` 为 0 错误、0 警告。已核对传输层依赖、编译期绑定、中英资源，并成功发布 osx-arm64 Native AOT 产物；原生工具链报告三条调试符号警告（一条重复对象、两条缺失模块缓存）。

### Rekey 失败与 SFTP 告警的补充验收（2026-11-27）

- 回环服务端在活动主 SSH 的 Rekey 中只提供客户端不支持的交换算法，触发 SSH.NET 在公钥回调前报告 `KeyExchangeFailed`。客户端断开，正在运行的 AI 回合收到取消，待审批项被清空；未发起新指纹确认，磁盘信任修订号保持原值。
- 暂停 SFTP 登录，在主 SSH 尚未移交时触发同一错误，再恢复 SFTP。连接任务报告原始协商错误，标签页未进入已连接状态。随后重新连接可正常读取 SFTP 文件。首次信任的两阶段流程和公钥回调内的异钥拒绝也通过复核。
- SFTP 首次握手和活动 Rekey 分别呈现异钥。在全局日志写入前设置同步屏障，分别发起关页和重连，再放行写入。四种组合下，原端点、标签页和连接代际对应的指纹告警在日志文件及运维事件列表中均各出现一条；重连后的 SFTP 可用。
