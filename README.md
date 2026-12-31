<h1 align="center">
  <img src="docs/images/vesper.jpg" alt="Vesper" width="100%" />
</h1>

<p align="center">
  <strong>管理多台 Linux 主机的 SSH 工作台，内置 SFTP 和可选的 AI 排障助手</strong>
</p>

<p align="center">
  <img src="src/Vesper/Assets/vesper-app-icon.png" alt="" width="28" align="middle" />
  <em>Vesper 取意「晚星」。你在深夜守着服务器，愿这颗晚星也陪着你。</em>
</p>

<p align="center">
  <a href="https://github.com/YaKun9/Vesper/actions/workflows/ci.yml"><img src="https://github.com/YaKun9/Vesper/actions/workflows/ci.yml/badge.svg" alt="CI" /></a>
  <a href="https://dotnet.microsoft.com/download/dotnet/11.0"><img src="https://img.shields.io/badge/.NET-11-512BD4?logo=dotnet&amp;logoColor=white" alt=".NET 11" /></a>
  <a href="https://avaloniaui.net/"><img src="https://img.shields.io/badge/Avalonia-12-8B44AC" alt="Avalonia 12" /></a>
  <a href="docs/development.md#发布-native-aot-版本"><img src="https://img.shields.io/badge/Native_AOT-Enabled-0EA5E9" alt="已启用 Native AOT" /></a>
  <a href="docs/development.md#发布-native-aot-版本"><img src="https://img.shields.io/badge/Platform-Windows%20%7C%20macOS%20%7C%20Linux-3F729B" alt="支持 Windows、macOS 和 Linux" /></a>
  <a href="LICENSE"><img src="https://img.shields.io/badge/License-MITNC--1.1-22A06B" alt="MITNC-1.1 许可证" /></a>
</p>

<p align="center">
  <strong>简体中文</strong> · <a href="README.en.md">English</a> &nbsp; | &nbsp;
  <a href="#快速开始">快速开始</a> · <a href="docs/guide.md">使用指南</a> · <a href="docs/development.md">开发指南</a>
</p>

![Vesper 深色工作区示例。终端显示 Nginx 配置检查通过，右侧助手正在等待批准重载 edge-01 上的服务。](docs/images/workspace-zh.png)

在 `edge-01` 的终端侧栏发送 `/service nginx`，再切到 `api-01` 查看应用日志。**助手仍在 `edge-01` 上做只读检查。** 需要重载 Nginx 时，回到原对话提出请求。默认使用「标准访问」，每条自定义 Shell 命令都要经你批准才会执行。

## 快速开始

安装 [.NET 11 SDK](https://dotnet.microsoft.com/download/dotnet/11.0)，从源码启动 Vesper。

```sh
git clone https://github.com/YaKun9/Vesper.git
cd Vesper
dotnet run --project src/Vesper
```

在「SSH 主机」面板点击 `+`，填写地址、端口和用户名，输入密码或选择私钥文件，点击「连接」。首次连接时，请通过可信渠道核对服务器的 SHA-256 指纹，确认一致后再点击「信任并连接」。

**使用 SSH 和 SFTP 无需配置 AI。** 要体验上面的 Nginx 排查，在「设置 → AI 助手 → 添加服务」中[配置服务和模型](docs/guide.md#添加服务和模型)，然后在对话中选择支持工具调用的模型。

## 工作区一览

- **[管理多台主机](docs/guide.md#分组和广播)**　按分组筛选、批量连接，在标签页之间切换。开启广播键入后，所有已连接的终端都会收到相同输入，包括未勾选的主机。
- **[处理远程文件](docs/guide.md#远程文件)**　从终端底部的文件夹打开 SFTP，拖入文件上传，直接编辑文本或调整权限。也可以选中一份日志，单独交给助手分析。
- **[在终端侧栏排障](docs/guide.md#ai-排障)**　同一终端可开多个对话，分别选择模型和访问权限。可以粘贴报错截图，或把常用问题保存为[自定义指令](docs/guide.md#自定义指令)。
- **[在 AI 工作区联合排障](docs/guide.md#ai-工作区)**　在同一对话中选择网关和应用服务器，分别授权，让助手对照两边的日志排查 502。你可以随时打开终端接管。准备迁移时，用 `/migrate` 做只读演练，不搬运数据或切换流量。
- **[使用技能和 MCP](docs/guide.md#技能和-mcp)**　导入本地技能，复用团队的排查步骤。连接 MCP 服务后，可为当前对话选择监控查询等工具。

## 隐私与安全

Vesper 不收集遥测数据，也不会自动上传崩溃报告。登录密码、私钥口令和 API 密钥在本机加密保存。对于私钥文件，Vesper 只记录路径。

默认不保存对话历史。开启[保存文字历史](docs/guide.md#保存文字历史)后，文字记录在本机加密保存，图片只保留占位说明。

使用 AI 时，你的问题、[图片](docs/guide.md#发送截图)和排障所需的主机数据会发往所选模型服务。工具结果的脱敏可能有遗漏。每次调用 MCP 工具都需要单独批准，参数会发给对应的 MCP 服务，结果会返回模型。
