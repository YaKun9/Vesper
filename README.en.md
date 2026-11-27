<div align="center">
  <img src="src/Vesper/Assets/vesper-app-icon.png" width="128" height="128" alt="Vesper Logo" />
  <h1>Vesper</h1>
  <p><strong>A cross-platform SSH desktop workspace for managing multiple Linux hosts, with a built-in, human-in-the-loop AI Ops Agent</strong></p>

  <p>
    <a href="https://github.com/YaKun9/Vesper/actions/workflows/ci.yml">
      <img src="https://github.com/YaKun9/Vesper/actions/workflows/ci.yml/badge.svg" alt="CI" />
    </a>
    <img src="https://img.shields.io/badge/.NET-11-512BD4?logo=dotnet&logoColor=white" alt=".NET 11" />
    <img src="https://img.shields.io/badge/Avalonia-12-8B44AC" alt="Avalonia 12" />
    <img src="https://img.shields.io/badge/Native_AOT-Enabled-0EA5E9" alt="Native AOT" />
  </p>
  <p><a href="./README.md">简体中文</a> · <strong>English</strong></p>
</div>

---

## Introduction

**Vesper** is a desktop SSH workspace for developers and operators who maintain multiple Linux hosts. Built on **.NET 11, Avalonia 12, and TKCode.Arc**, with **Native AOT** enabled by default, it brings tabbed SSH terminals, host management, live operations logs, and an AI troubleshooting assistant into one lightweight workspace.

Unlike a standalone chat assistant, Vesper's AI Ops Agent is bound to the SSH session where a task starts. **Switching tabs does not change the target host.** The agent can run predefined read-only probes and inspect files, but **you must review and explicitly approve any custom or potentially state-changing shell command before it runs**.

## Privacy and security

- **No telemetry or automatic reporting to the Vesper project.** The desktop app collects no usage statistics and does not automatically send crash reports, terminal output, or operations logs to the project. SSH works without AI. When you start an AI task, your question and the context it uses go directly to your configured model endpoint, not through a Vesper server.
- **Credentials are encrypted locally.** SSH passwords and AI API keys are stored in a local AES-256-GCM vault, never as plaintext in the configuration file. For private-key authentication, Vesper saves the path to the key file rather than copying the key itself.

## Key features

- **Multi-host SSH workspace**: Organize hosts with tags, search by keyword, and open concurrent sessions using password or private-key authentication. The top bar is highlighted when global **broadcast input** is enabled.
- **Customizable docking layout**: Move or collapse the host list, terminal area, operations log, and AI Ops Agent panels. The workspace uses `TKCode.Arc.Dock` and remembers your layout.
- **Session-bound AI Ops Agent**:
  - Connect to an OpenAI-compatible API. You can change the endpoint, model, and API key in Settings.
  - The agent can read recent terminal output from the active session (redacted by `SensitiveDataRedactor` before transmission), run predefined read-only probes, and read remote configuration files or logs over SFTP.
  - **Human approval**: Review the target host, risk level, and full command. Approve or reject the command, or insert it into the terminal to run it yourself.
- **Local credential vault**: Non-sensitive preferences are saved in a local configuration file. SSH passwords and AI API keys are stored separately using `AES-GCM` encryption.
- **Native desktop experience**: Use light, dark, or system themes; switch between Simplified Chinese and English; and customize the terminal's monospace font and size on macOS, Windows, or Linux.

## AI slash commands

Type `/` in the **AI Ops Agent** input field to see the available commands.

| Command | What it does |
| --- | --- |
| `/diagnose` | Diagnose errors using recent terminal output |
| `/health` | Check the current host's overall health |
| `/service <unit>` | Inspect a systemd service and its logs, for example `/service nginx` |
| `/ports` | Inspect listening ports and network connections |
| `/disk` | Check disks, partitions, and free space |
| `/docker` | List Docker containers and their status |
| `/clear` | Clear the AI conversation for the current session |

## Quick start

### Requirements

- [.NET 11 SDK](https://dotnet.microsoft.com/) (see [global.json](global.json) for version requirements)

### Run and build

```sh
# Clone the repository
git clone https://github.com/YaKun9/Vesper.git
cd Vesper

# Run the desktop app
dotnet run --project src/Vesper

# Build the solution
dotnet build Vesper.slnx

# Publish a Native AOT binary
dotnet publish src/Vesper -c Release
```

### Troubleshoot in three steps

1. **Connect to a host**: Select `+` in the **SSH hosts** panel. Enter the address, port, username, and either a password or a private key path, then select **Connect**. You can use Vesper as a standalone SSH terminal without configuring AI.
2. **Configure the AI service**: Open **Settings → AI service**, enter the endpoint, model name, and API key for your OpenAI-compatible service, then select **Save and apply**.
3. **Start troubleshooting**: Switch to the target host's tab and send `/health` or describe a problem in the **AI Ops Agent** panel. If the agent proposes a custom command, review the host and the full command before approving or rejecting it.

> **Data privacy**: During AI troubleshooting, redacted terminal output, read-only probe results, or remote file contents may be sent to your configured AI service. Choose a service authorized to process data from the target host.

## Project structure

```text
src/Vesper/
├── Assets/         # App icons and platform resources
├── Localization/   # Simplified Chinese and English XLIFF resources
├── Models/         # Host profiles, log entries, and chat messages
├── Services/       # SSH sessions, AI tools, slash commands, and redaction rules
├── Settings/       # Local preferences, credential vault, and terminal font settings
├── ViewModels/     # UI logic for the workspace, host editor, and settings
└── Views/          # Main window, dockable panels, terminals, and settings window
```

## Technology stack

- **Runtime and compilation**: .NET 11 · Native AOT · `System.Text.Json` source generation
- **Desktop UI**: [Avalonia UI 12](https://avaloniaui.net/) · [TKCode.Arc](https://docs.tkcode.si/) (Dock / Terminal / Markdown / Highlighting / Lucide)
- **SSH and AI**: [SSH.NET](https://github.com/sshnet/SSH.NET) · Microsoft.Agents.AI · Microsoft.Extensions.AI (OpenAI-compatible APIs)
