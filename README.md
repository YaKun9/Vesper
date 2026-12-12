<h1 align="center">
  <img src="docs/images/vesper.jpg" alt="Vesper" width="100%" />
</h1>

<p align="center">
  <strong>管理多台 Linux 主机的 SSH 工作台，内置 SFTP 和可选的 AI 排障助手</strong><br />
  Windows · macOS · Linux
</p>

<p align="center">
  <strong>简体中文</strong> · <a href="README.en.md">English</a> &nbsp; | &nbsp;
  <a href="#快速开始">快速开始</a> · <a href="docs/guide.md">使用指南</a> · <a href="docs/development.md">构建与测试</a>
</p>

你让助手在 `edge-01` 上检查 Nginx，自己切到 `api-01` 对照日志。**助手仍在原来的会话里排查。** 当它提议重载服务时，你能先核对目标主机和完整命令，再决定是否执行。

![Vesper 深色工作区示例。终端显示 Nginx 配置检查通过，右侧助手正在等待批准重载 edge-01 上的服务。](docs/images/workspace-zh.png)

## 快速开始

安装 [.NET 11 SDK](https://dotnet.microsoft.com/download/dotnet/11.0)，从源码启动 Vesper。

```sh
git clone https://github.com/YaKun9/Vesper.git
cd Vesper
dotnet run --project src/Vesper
```

在「SSH 主机」面板点击 `+`，填写地址、端口和用户名，用密码或私钥连接。首次连接时，请通过可信渠道核对服务器指纹，确认一致后再点击「信任并连接」。

**使用 SSH 和 SFTP 无需配置 AI。**

## 工作区一览

- **[管理多台主机](docs/guide.md#分组和广播)**　按分组筛选、批量连接，在标签页之间切换。需要向所有已连接的会话发送相同输入时，可以开启广播键入。
- **[处理远程文件](docs/guide.md#远程文件)**　从终端底部的文件夹打开 SFTP，拖入文件上传，直接编辑文本或调整权限。也可以选中一份日志，单独交给助手分析。
- **[请助手排查故障](docs/guide.md#ai-排障)**　配置模型后，输入 `/service nginx` 查看服务状态和近期日志。助手可以自行执行内置只读检查，**运行自定义命令前必须得到你的批准**。

## 隐私与安全

Vesper 不收集遥测数据，也不会自动上传崩溃报告。登录密码、私钥口令和 API 密钥在本机加密保存。对于私钥文件，Vesper 只记录路径。

使用 AI 时，问题和排障所需的终端输出、命令结果或文件内容会直接发往你配置的模型服务。Vesper 会遮盖工具结果中能识别的敏感信息，仍可能有遗漏。请确认该服务有权接收主机数据。

---

<p align="center">
  <img src="src/Vesper/Assets/vesper-app-icon.png" alt="" width="52" /><br />
  <em>Vesper 取意「晚星」。你在深夜守着服务器，愿这颗晚星也陪着你。</em>
</p>

<p align="center">
  <a href="docs/development.md">.NET 11 · Avalonia · Native AOT</a> &nbsp; · &nbsp;
  <a href="https://github.com/YaKun9/Vesper/actions/workflows/ci.yml">CI</a> &nbsp; · &nbsp;
  <a href="LICENSE">MIT 许可证</a>
</p>
