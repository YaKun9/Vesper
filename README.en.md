<div align="center">
  <img src="src/Vesper/Assets/vesper-app-icon.png" width="128" height="128" alt="Vesper Logo" />
  <h1>Vesper</h1>
  <p><strong>A cross-platform SSH client for Linux servers, with tabbed terminals and an optional AI troubleshooting assistant.</strong></p>
  <p>Vesper takes its name from the evening star: a quiet companion for those who keep servers running through the night.</p>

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

Open SSH sessions in separate tabs and follow connection events in a shared log. You can use Vesper as a standalone SSH client on Windows, macOS, or Linux without configuring an AI service.

When a service fails, ask the **AI Ops Agent** to inspect its status and recent logs. The agent keeps working in the SSH session where you asked the question, even if you switch tabs. It can read recent terminal output, inspect remote files over SFTP, and run built-in read-only checks on its own. **It needs your approval before it can run any custom shell command.**

## Privacy and security

- **No telemetry.** Vesper does not collect usage statistics or automatically send crash reports, terminal output, or logs to the project.
- **Your chosen AI service receives the troubleshooting data.** Your questions and any terminal output, command results, or file contents the agent uses go directly to the endpoint you configure. Vesper masks common secret patterns in tool output, but other sensitive data can still reach the model. Choose a service you trust with the host’s data.
- **Saved credentials are encrypted locally.** Vesper stores SSH login passwords, private key passphrases, and AI API keys in an AES-256-GCM vault. It stores the path to your private key, not a copy of the key file.

## Key features

- **Multi-host sessions.** Find saved hosts by name, address, or tag. Turn on **Broadcast input** to send keystrokes to every connected SSH session. The toolbar button stays highlighted while broadcasting is on. Agent commands still run only on their target host.
- **Host verification.** Vesper remembers SSH host keys you trust and prompts you when a key changes. You can review and remove trusted keys in Settings.
- **Dockable panels.** Arrange the host list, terminals, logs, and AI panel side by side, or collapse panels you do not need. Vesper remembers the layout.
- **Command review.** Check the target host, any risk warning, the full command, and the agent’s reason before you approve or reject it. For single-line commands without control characters, **Insert in terminal** lets you edit the command without running it.
- **Desktop and terminal settings.** Switch between English and Simplified Chinese, choose a light or dark theme, and set the interface font and size in Appearance (Inter, 14 by default). Terminal colors, font, and size are configured separately.

## AI slash commands

Type `/` in **AI Ops Agent** to see the available commands. All except `/clear` send a request to the assistant; `/clear` resets the session’s conversation locally.

| Command | What it does |
| --- | --- |
| `/diagnose` | Investigate errors in recent terminal output |
| `/health` | Summarize system load, memory, disk usage, and failed services |
| `/service <unit>` | Check a systemd service and its recent logs (e.g., `/service nginx`) |
| `/ports` | Show listening ports, network interfaces, and routes |
| `/disk` | Check disk space and inode usage by mount point |
| `/docker` | Check running and stopped Docker containers |
| `/clear` | Clear the AI conversation for the current session |

## Quick start

### Run from source

Install the [.NET 11 SDK](https://dotnet.microsoft.com/download/dotnet/11.0) specified in [global.json](global.json), then run:

```sh
git clone https://github.com/YaKun9/Vesper.git
cd Vesper
dotnet run --project src/Vesper
```

To build without launching the app, run `dotnet build Vesper.slnx`.

To publish a Native AOT build, install the native compiler toolchain for the target platform. For example, on x64 Linux:

```sh
dotnet publish src/Vesper/Vesper.csproj -c Release -r linux-x64
```

Use `win-x64` on x64 Windows or `osx-arm64` on Apple silicon Macs.

### Connect to your first host

1. In **SSH hosts**, select **Add host** (`+`). Enter the address, port, and username. Enter your SSH login password or select a private key file and enter its passphrase if the key is encrypted. Select **Connect**.
2. On the first connection, compare the fingerprint shown in the terminal tab with one obtained through a trusted channel. If they match, select **Trust and connect**. If a known host presents a different key later, Vesper blocks the connection unless you explicitly accept the replacement.

### Try the AI assistant

1. Open **Settings → AI service**. Choose Chat Completions, Responses, or Messages. Enter the versioned base URL for either OpenAI protocol or the service root for Messages, and enter your API key. Type a tool-capable model ID or use the arrow in the model field to fetch and select one. **Test connection** sends a short request using the form values. Select **Save and apply** to activate them.
2. Select the host’s tab and send `/health` in **AI Ops Agent**, or describe the problem in your own words. Before approving a proposed command, check the host and read the full command.

## Project structure

```text
src/Vesper/
├── Assets/         # App icons and platform resources
├── Extensions/     # String and UI dispatcher extensions
├── Localization/   # Simplified Chinese and English XLIFF resources
├── Models/         # Host profiles, log entries, and chat messages
├── Services/       # SSH sessions, AI tools, slash commands, and redaction rules
├── Settings/       # Local preferences, credential vault, and terminal appearance
├── Utilities/      # Application data paths
├── ViewModels/     # UI logic for the workspace, host editor, and settings
└── Views/          # Main window, dockable panels, terminals, and settings window
```

## Technology stack

- **Runtime and compilation**: .NET 11 · Native AOT publishing · `System.Text.Json` source generation
- **Desktop UI**: [Avalonia UI 12](https://avaloniaui.net/) · [TKCode.Arc](https://docs.tkcode.si/) (Dock / Terminal / Markdown / Highlighting / Lucide)
- **SSH and AI**: [SSH.NET](https://github.com/sshnet/SSH.NET) · Microsoft.Agents.AI · Microsoft.Extensions.AI (OpenAI and Anthropic protocols)

## License

Vesper is licensed under the [MIT License](LICENSE).
