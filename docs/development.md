# 构建与测试

[返回首页](../README.md) · [使用指南](guide.md) · 简体中文 · [English](development.en.md)

## 本地运行

安装 [.NET 11 SDK](https://dotnet.microsoft.com/download/dotnet/11.0)。仓库在 [global.json](../global.json) 中指定 SDK 版本，在 [Directory.Packages.props](../Directory.Packages.props) 中管理依赖版本。以下命令均从仓库根目录执行。

```sh
dotnet run --project src/Vesper
```

应用从 [Program.cs](../src/Vesper/Program.cs) 启动。按要改动的功能找到对应入口。

- **界面**　[MainView.axaml](../src/Vesper/Views/MainView.axaml) 使用 Avalonia 和 TKCode.Arc 构建工作区。[Localization](../src/Vesper/Localization/) 存放中英文文案。
- **连接**　[SshSessionService](../src/Vesper/Services/SshSessionService.cs) 管理单个会话。[SshTransport](../src/Vesper/Services/SshTransport.cs) 通过 SSH.NET 管理 SSH 和 SFTP 连接。
- **助手**　[AiModelService](../src/Vesper/Services/AiModelService.cs) 为不同模型协议创建客户端。[OpsAgentService](../src/Vesper/Services/OpsAgentService.cs) 负责工具调用和命令审批。

## 检查改动

只编译应用和测试时，运行 `dotnet build Vesper.slnx -c Release` 即可。要复现 [CI](../.github/workflows/ci.yml) 的检查，先激活 Python 3.12 虚拟环境，再执行以下命令。

```sh
python -m pip install -r tests/requirements.txt
dotnet restore Vesper.slnx
dotnet format Vesper.slnx --severity info --verify-no-changes --no-restore
dotnet build Vesper.slnx -c Release --no-restore
dotnet test Vesper.slnx -c Release --no-build --no-restore
```

[测试](../tests/Vesper.Tests/)使用临时数据目录、本机回环 SSH/SFTP 服务和模拟模型，无需真实服务器或 API 密钥。测试工具在 Windows 上调用 `python`，在 macOS 和 Linux 上调用 `python3`。可用环境变量 `VESPER_TEST_PYTHON` 指定已安装测试依赖的解释器绝对路径。

只改动一个模块时，可以按测试类筛选。下列命令只运行远程文件工作区的测试。

```sh
dotnet test Vesper.slnx -c Release --filter FullyQualifiedName~SftpWorkspaceTests
```

## 发布 Native AOT 版本

[应用项目](../src/Vesper/Vesper.csproj)已启用 Native AOT。请在目标系统安装[原生编译工具链](https://learn.microsoft.com/zh-cn/dotnet/core/deploying/native-aot/#prerequisites)，然后运行对应平台的命令。

| 平台 | 发布命令 | 工作流归档格式 |
| --- | --- | --- |
| Windows x64 | `dotnet publish src/Vesper/Vesper.csproj -c Release -r win-x64 -o publish/win-x64` | ZIP |
| macOS Apple Silicon | `dotnet publish src/Vesper/Vesper.csproj -c Release -r osx-arm64 -o publish/osx-arm64` | tar.gz |
| Linux x64 | `dotnet publish src/Vesper/Vesper.csproj -c Release -r linux-x64 -o publish/linux-x64` | tar.gz |

分发时请保留整个发布目录，包括原生库。Linux 发布包还需保留 `Assets/vesper-fonts.conf`。[字体初始化](../src/Vesper/LinuxFonts.cs)会优先尊重已有的 `FONTCONFIG_FILE` 和 `FONTCONFIG_PATH` 设置。

[发布工作流](../.github/workflows/release.yml)会打包三个平台的产物，并在 Linux 上[检查主窗口能否显示](../.github/scripts/linux-startup.sh)。手动运行可获取构建产物，推送 `v*` 标签才会创建 GitHub Release。

## 维护文档

首页介绍产品用途和首次连接。操作步骤、限制与风险放在[使用指南](guide.md)，构建和测试说明放在本页。修改文档时同步更新中英文版本。设计决策和验收记录按[协作约定](../AGENTS.md)归档。
