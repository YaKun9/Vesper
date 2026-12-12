<div align="center">
  <img src="src/Vesper/Assets/vesper-app-icon.png" width="128" height="128" alt="Vesper Logo" />
  <h1>Vesper</h1>
  <p><strong>管理多台 Linux 主机的跨平台 SSH 工作台，内置可选的 AI 排障助手</strong></p>
  <p>Vesper 取意「晚星」。你在深夜守着服务器，愿这颗晚星也陪着你。</p>

  <p>
    <a href="https://github.com/YaKun9/Vesper/actions/workflows/ci.yml">
      <img src="https://github.com/YaKun9/Vesper/actions/workflows/ci.yml/badge.svg" alt="CI" />
    </a>
    <img src="https://img.shields.io/badge/.NET-11-512BD4?logo=dotnet&logoColor=white" alt=".NET 11" />
    <img src="https://img.shields.io/badge/Avalonia-12-8B44AC" alt="Avalonia 12" />
    <img src="https://img.shields.io/badge/Native_AOT-Enabled-0EA5E9" alt="Native AOT" />
  </p>
  <p><strong>简体中文</strong> · <a href="./README.en.md">English</a></p>
</div>

---

## 简介

用 Vesper 连接多台 Linux 主机，每个 SSH 会话都有自己的终端标签页。你可以在同一个日志面板查看各会话的连接事件和助手的操作记录。只用 SSH 时，无需配置 AI。

遇到故障时，可以请 AI Ops Agent 查看最近的终端输出、通过 SFTP 读取远端日志，或运行内置的只读检查。比如，你让助手在生产机上查日志，再切到测试机的标签页，**助手仍在生产机上排查**。它要运行自定义命令，必须先得到你的批准。

## 隐私与安全

- **无遥测**：Vesper 不收集使用统计，也不向项目方自动上传崩溃报告、终端输出或运维日志。
- **AI 数据发往哪里**：使用助手时，你的问题会直接发送到你配置的模型服务，不经过 Vesper 的服务器。助手读取的终端输出、命令结果和远端文件内容也可能随请求发送。Vesper 会遮盖这些工具结果中能识别的密钥、令牌等敏感信息。请使用获准处理目标主机数据的模型服务。
- **凭据保存在本机**：SSH 登录密码、私钥口令和 AI API 密钥保存在本地凭据库中，使用 AES-256-GCM 加密，不以明文写入配置文件。Vesper 只记录私钥文件的路径，不复制私钥文件。

## 主要功能

- **管理主机与连接**：按分组筛选主机，按名称、标签、分组或地址搜索，使用密码或私钥登录。首次连接时核对主机指纹；已知主机的公钥发生变化时，Vesper 会拦下连接并显示新旧指纹。
- **广播键入**：开启后，你在一个终端中的键盘输入会同步发往所有已连接的 SSH 会话，顶栏的广播按钮会高亮。AI 助手的命令不会随之广播。
- **审核 AI 命令**：先核对目标主机、风险提示和完整命令，再选择「批准执行」或「拒绝」。对于不含控制字符的单行命令，也可以选择「注入终端」，编辑后再手动执行。
- **调整工作区**：拖动或折叠主机列表、终端、运维日志和 AI 面板，Vesper 会记住布局。
- **桌面与终端外观**：支持 Windows、macOS 和 Linux。可切换简体中文或英文、浅色或深色主题，在「外观」中调整界面字体与字号（默认 Inter、14），也可单独设置终端配色、字体与字号。

## AI 快捷指令

在 **AI Ops Agent** 输入框键入 `/` 可查看指令。除 `/clear` 外，这些指令都会向助手发起排查请求。

| 指令 | 说明 |
| --- | --- |
| `/diagnose` | 根据最近的终端输出分析报错，可在指令后补充说明 |
| `/health` | 检查系统负载、内存和磁盘使用情况，列出故障服务 |
| `/service <unit>` | 查看指定 systemd 服务的状态和近期日志，如 `/service nginx` |
| `/ports` | 检查监听端口、网络接口和路由 |
| `/disk` | 检查各挂载点的磁盘空间和 inode 使用率 |
| `/docker` | 查看运行中和已退出的容器，排查异常退出或反复重启 |
| `/clear` | 清空当前会话的 AI 对话记录 |

## 快速开始

### 从源码运行

安装 [.NET 11 SDK](https://dotnet.microsoft.com/download/dotnet/11.0)（版本要求见 [global.json](global.json)），然后运行：

```sh
git clone https://github.com/YaKun9/Vesper.git
cd Vesper
dotnet run --project src/Vesper
```

构建整个解决方案可运行 `dotnet build Vesper.slnx`。发布 Native AOT 版本还需要目标平台的原生编译工具链。以 Linux x64 为例：

```sh
dotnet publish src/Vesper/Vesper.csproj -c Release -r linux-x64
```

仓库的[发布工作流](.github/workflows/release.yml)面向 Linux x64、Windows x64 和 macOS Arm64。

### 连接第一台主机

1. 在「SSH 主机」面板点击 `+`（新增主机），填写地址、端口和用户名。输入登录密码，或选择私钥文件；私钥受口令保护时，另填私钥口令。
2. 点击「连接」。首次连接时，通过可信渠道核对服务器的 SHA-256 指纹，再点击「信任并连接」。现在就可以使用终端了。

单击侧栏中的主机行可切换到该主机的终端。没有对应标签时，会打开一个未连接的标签。点击主机行右侧的插头图标或终端底部的「连接」即可连接。

### 分组管理与断线恢复

- 在主机编辑器填写分组名称，留空为「未分组」。分组和标签互相独立。旧配置中的主机保留标签，默认未分组。
- 点击分组右侧的「多选主机」图标，勾选主机或全选当前筛选结果，在侧栏底部移组、连接或断开。更改搜索条件或切换分组会清空选择。连接时每台主机单独核验指纹。批量断开会关闭所选主机的所有匹配连接，保留标签页。批量操作不会开启广播。
- 按主机开启「断线自动重连」，默认关闭。已连接的会话遇到网络中断后，依次等待 2、4、8 秒，最多重试三次。稳定连接 30 秒后恢复重试次数。点「停止」或关页可以停止重试。重新连接仍须通过主机校验，不会恢复旧审批或重发输入。

### 管理远程文件

连接后点击终端底部状态栏的文件夹图标。窗口固定在打开它的这次连接上。切换标签不会更换目标，断线重连后请重新打开窗口。服务器不支持 SFTP 时，仍可使用 SSH 终端。

- 输入绝对路径或双击目录浏览。可选择本地文件或拖入列表上传。选中普通文件可下载。上传和下载均拒绝覆盖已有文件，请使用新文件名。
- 打开不超过 1 MiB 的 UTF-8 文本编辑。保存前请核对主机与路径。应用会复查原文件内容和属性，在同目录写入临时文件后使用 POSIX 重命名替换。服务器须支持该扩展，且新旧文件的所有者和组须一致。保存会更换文件节点，不保留扩展属性、ACL 或硬链接关系。请避免与其他客户端同时修改。
- 选中文件或目录，输入三位八进制权限（例如 `640`）后确认。文件管理器不直接编辑符号链接，也不会用三位权限覆盖带特殊权限位的文件或目录。
- 选中日志并点击「AI 分析日志」。核对主机、路径、模型与服务地址后再确认。发送前若服务设置有变化，需要重新确认。应用读取文件开头最多 128 KiB，遮盖能识别的敏感信息并发送给已配置的模型。先确认该服务有权接收日志。分析结果显示在原会话中，本次分析不使用历史对话或远端工具。

### 用 AI 排查服务故障（可选）

1. 打开「设置 → AI 服务」，选择 Chat Completions、Responses 或 Messages，填写服务地址和 API 密钥。OpenAI 两种协议使用含版本的基础地址，Messages 使用服务根地址。在模型框中手填模型 ID，或点击右侧下拉箭头获取列表，选择支持工具调用的模型。「测试连接」使用当前表单发送简短请求；点击「保存并应用」后配置生效。
2. 选中目标主机的标签页，在 **AI Ops Agent** 面板描述问题。例如，发送 `/service nginx`，让助手检查 Nginx 服务的状态和近期日志。

### 运行回归测试

测试使用 Python 3.12、临时数据目录、仅监听本机回环地址的 SSH/SFTP 服务和模拟模型。无需真实主机或模型密钥。激活 Python 虚拟环境后执行以下命令。

```sh
python -m pip install -r tests/requirements.txt
dotnet test Vesper.slnx -c Release
```

可通过 `VESPER_TEST_PYTHON` 指定已安装测试依赖的 Python 解释器路径。Linux 部署时请保留发布目录中的 `Assets/vesper-fonts.conf`，应用会在未设置自定义 Fontconfig 路径时自动使用它。

## 源码目录

```text
src/Vesper/
├── Assets/         # 应用图标及各平台资源
├── Extensions/     # 字符串与 UI 调度扩展方法
├── Localization/   # 简体中文与英文 XLIFF 本地化资源
├── Models/         # 主机配置、日志条目与对话消息模型
├── Services/       # SSH 连接与会话、主机指纹校验、AI 工具和运维日志
├── Settings/       # 本地设置、加密凭据库、终端字体与配色
├── Utilities/      # 应用数据和日志路径
├── ViewModels/     # 主工作区、主机编辑与全局设置视图模型
└── Views/          # 主窗口、可停靠工作区、终端视图与设置弹窗
```

## 技术栈

- **运行时与编译**：.NET 11、Native AOT、`System.Text.Json` 源生成。
- **桌面界面**：[Avalonia UI 12](https://avaloniaui.net/) 和 [TKCode.Arc](https://docs.tkcode.si/)。
- **SSH 与 AI**：[SSH.NET](https://github.com/sshnet/SSH.NET)、`Microsoft.Agents.AI` 和 `Microsoft.Extensions.AI`。

## 许可证

Vesper 采用 [MIT 许可证](LICENSE)。
