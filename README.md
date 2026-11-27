<div align="center">
  <img src="src/Vesper/Assets/vesper-app-icon.png" width="128" height="128" alt="Vesper Logo" />
  <h1>Vesper</h1>
  <p><strong>面向多机 Linux 运维的跨平台 SSH 桌面工作台，内置人在回路（Human-in-the-Loop）AI Ops Agent</strong></p>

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

**Vesper** 是为同时维护多台 Linux 主机的开发者与运维人员打造的桌面端 SSH 工作台。它基于 **.NET 11 + Avalonia 12 + TKCode.Arc** 构建，默认开启 **Native AOT**，将多标签 SSH 终端、主机管理、实时运维日志与可控的 AI 排障助手整合在同一个轻量工作区中。

与普通“对话式套壳”不同，Vesper 的 AI Ops Agent 始终绑定到具体会话主机：**切换标签页不会改变已发起排障任务的目标主机**；除预置的只读探针与只读文件查看外，**所有自定义或可能变更状态的 Shell 命令都必须由你核对并显式批准后才能执行**。

## 隐私与安全

- **零遥测，不向项目方自动上报**：Vesper 桌面端不收集使用统计，也不向项目方自动上传崩溃报告、终端输出或运维日志。使用 SSH 无需配置 AI。发起 AI 排障时，你的问题和相关上下文直接发送至你配置的模型服务，不经 Vesper 服务器中转。
- **凭据在本机加密保存**：SSH 密码和 AI API 密钥使用 AES-256-GCM 加密，保存在本地凭据库中，不以明文写入配置文件。使用私钥认证时，Vesper 只保存私钥文件的路径，不复制私钥内容。

## 核心特性

- **多主机 SSH 工作台**：支持主机分组标签、关键词搜索、密码与私钥认证、多标签并发会话与全局**广播键入**（顶栏警示高亮防止误开）。
- **可定制停靠布局**：基于 `TKCode.Arc.Dock` 的多窗格布局（主机列表 / 终端文档区 / 运维日志 / AI Ops Agent），支持自由拖拽、折叠与自动记忆布局。
- **会话隔离的 AI Ops Agent**：
  - 兼容任意 OpenAI 兼容 API（Endpoint / Model / API Key 可在设置中随时切换）。
  - 自动读取当前会话的终端尾部输出（发送前经 `SensitiveDataRedactor` 脱敏）、运行预置只读探针、通过 SFTP 只读拉取远端配置或日志。
  - **人在回路审批**：AI 提出自定义 Shell 命令时，明确展示目标主机、风险等级与完整命令，支持「批准执行」「拒绝」或仅「回填到终端」由人工确认。
- **本地加密凭据库**：非敏感偏好保存至本地配置文件，SSH 密码与 AI API Key 独立经 `AES-GCM` 加密存储，不落盘明文。
- **跨平台原生体验**：支持浅色 / 深色 / 跟随系统主题、简体中文与 English 实时切换、自定义终端等宽字体与字号，原生支持 macOS / Windows / Linux。

## 内置 AI 快捷指令

在右侧 **AI Ops Agent** 输入框键入 `/` 即可唤起补全菜单：

| 指令 | 说明 |
| --- | --- |
| `/diagnose` | 结合当前终端最近输出诊断报错原因 |
| `/health` | 对当前主机执行基础健康巡检 |
| `/service <unit>` | 排查指定 systemd 服务状态与日志（如 `/service nginx`） |
| `/ports` | 检查当前主机的监听端口与网络连接 |
| `/disk` | 检查磁盘与分区空间占用 |
| `/docker` | 检查 Docker 容器与运行状态 |
| `/clear` | 清空当前会话的 AI 对话记录 |

## 快速开始

### 环境要求

- [.NET 11 SDK](https://dotnet.microsoft.com/)（版本约束见 [global.json](global.json)）

### 运行与构建

```sh
# 克隆仓库
git clone https://github.com/YaKun9/Vesper.git
cd Vesper

# 运行桌面端
dotnet run --project src/Vesper

# 完整构建
dotnet build Vesper.slnx

# 发布 Native AOT 单文件二进制
dotnet publish src/Vesper -c Release
```

### 3 步走通一次排障

1. **连接主机**：在左侧「SSH 主机」点击 `+`，填写主机地址、端口、用户名以及密码或私钥路径，点击「连接」。不配置 AI 也可以直接作为独立 SSH 终端使用。
2. **配置 AI 服务**：点击右上角「设置」，在「AI 服务」中填入 OpenAI 兼容服务的 Endpoint、模型名称与 API Key，点击「保存并应用」。
3. **发起排障与审批**：切到目标主机标签页，在右侧「AI Ops Agent」发送 `/health` 或直接描述问题。若 AI 提出自定义命令，核对目标主机与完整命令后选择「批准执行」或「拒绝」。

> **数据隐私提示**：发起 AI 排障时，当前会话的脱敏终端输出、只读探针结果或远端文件内容会发送至你配置的 AI 服务，请选择允许处理目标主机数据的模型服务。

## 项目结构

```text
src/Vesper/
├── Assets/         # 应用图标矢量源文件（SVG）与各平台图标资源（PNG / ICO / ICNS）
├── Localization/   # 简体中文与英文 XLIFF 本地化资源
├── Models/         # 主机配置、日志条目与对话消息模型
├── Services/       # SSH 会话管理、AI Ops Agent、斜杠指令与敏感信息脱敏
├── Settings/       # 本地偏好持久化、AES-GCM 加密凭据库与终端字体解析
├── ViewModels/     # 主工作区、主机编辑与全局设置视图模型
└── Views/          # 主窗口、可停靠工作区、终端视图与设置弹窗
```

## 技术栈

- **运行时与编译**：.NET 11 · Native AOT · `System.Text.Json` 源生成
- **桌面界面**：[Avalonia UI 12](https://avaloniaui.net/) · [TKCode.Arc](https://docs.tkcode.si/)（Dock / Terminal / Markdown / Highlighting / Lucide）
- **SSH 与 AI**：[SSH.NET](https://github.com/sshnet/SSH.NET) · Microsoft.Agents.AI · Microsoft.Extensions.AI（OpenAI 兼容）
