# Build and test

[Back to README](../README.en.md) · [User guide](guide.en.md) · [简体中文](development.md) · English

## Run locally

Install the [.NET 11 SDK](https://dotnet.microsoft.com/download/dotnet/11.0). Check [global.json](../global.json) for the SDK version and [Directory.Packages.props](../Directory.Packages.props) for package versions. Run all commands from the repository root.

```sh
dotnet run --project src/Vesper
```

The app starts in [Program.cs](../src/Vesper/Program.cs). For feature changes, start with the relevant module.

- **Interface** — [MainView.axaml](../src/Vesper/Views/MainView.axaml) defines the workspace using Avalonia and TKCode.Arc. [Localization](../src/Vesper/Localization/) contains the English and Chinese UI strings.
- **Connections** — [SshSessionService](../src/Vesper/Services/SshSessionService.cs) manages a single session. [SshTransport](../src/Vesper/Services/SshTransport.cs) uses SSH.NET to manage the SSH and SFTP connections.
- **Assistant** — [AiModelService](../src/Vesper/Services/AiModelService.cs) creates clients for each model protocol. [OpsAgentService](../src/Vesper/Services/OpsAgentService.cs) handles tool calls and command approvals.

## Check your changes

Run `dotnet build Vesper.slnx -c Release` to compile the app and tests. To reproduce the [CI checks](../.github/workflows/ci.yml), activate a Python 3.12 virtual environment first.

```sh
python -m pip install -r tests/requirements.txt
dotnet restore Vesper.slnx
dotnet format Vesper.slnx --severity info --verify-no-changes --no-restore
dotnet build Vesper.slnx -c Release --no-restore
dotnet test Vesper.slnx -c Release --no-build --no-restore
```

The [tests](../tests/Vesper.Tests/) use temporary app data, a local SSH/SFTP server bound to the loopback interface, and a simulated model. You don’t need a remote host or API key. The test fixture calls `python` on Windows and `python3` on macOS and Linux. To select a specific interpreter with the test dependencies installed, set `VESPER_TEST_PYTHON` to its absolute path.

For a focused change, filter by test class. For example, this runs the remote file editing and transfer tests.

```sh
dotnet test Vesper.slnx -c Release --filter FullyQualifiedName~SftpWorkspaceTests
```

## Publish a Native AOT build

The [app project](../src/Vesper/Vesper.csproj) enables Native AOT. Install the [native build tools](https://learn.microsoft.com/en-us/dotnet/core/deploying/native-aot/#prerequisites) on the target operating system, then run the command for that platform.

| Platform | Publish command | Workflow archive |
| --- | --- | --- |
| Windows x64 | `dotnet publish src/Vesper/Vesper.csproj -c Release -r win-x64 -o publish/win-x64` | ZIP |
| macOS on Apple silicon | `dotnet publish src/Vesper/Vesper.csproj -c Release -r osx-arm64 -o publish/osx-arm64` | tar.gz |
| Linux x64 | `dotnet publish src/Vesper/Vesper.csproj -c Release -r linux-x64 -o publish/linux-x64` | tar.gz |

Distribute the entire output directory, including native libraries. On Linux, keep `Assets/vesper-fonts.conf` in place. [Font initialization](../src/Vesper/LinuxFonts.cs) respects existing `FONTCONFIG_FILE` and `FONTCONFIG_PATH` settings.

The [release workflow](../.github/workflows/release.yml) packages all three builds and [checks that the main window appears](../.github/scripts/linux-startup.sh) on Linux. A manual run produces build artifacts. Pushing a `v*` tag also creates a GitHub release.

## Maintain the docs

Keep the README focused on what Vesper does and how to connect for the first time. Document workflows, limits, and risks in the [user guide](guide.en.md) and build instructions here. Update the Chinese and English versions together. Follow the [project guidelines](../AGENTS.md) for design decisions and verification records.
