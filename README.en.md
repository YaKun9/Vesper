<h1 align="center">
  <img src="docs/images/vesper.jpg" alt="Vesper" width="100%" />
</h1>

<p align="center">
  <strong>An SSH workspace for Linux hosts, with built-in SFTP and an optional AI assistant</strong>
</p>

<p align="center">
  <img src="src/Vesper/Assets/vesper-app-icon.png" alt="" width="28" align="middle" />
  <em>Vesper means “evening star.” A little company for late nights at the terminal.</em>
</p>

<p align="center">
  <a href="https://github.com/YaKun9/Vesper/actions/workflows/ci.yml"><img src="https://github.com/YaKun9/Vesper/actions/workflows/ci.yml/badge.svg" alt="CI" /></a>
  <a href="https://dotnet.microsoft.com/download/dotnet/11.0"><img src="https://img.shields.io/badge/.NET-11-512BD4?logo=dotnet&amp;logoColor=white" alt=".NET 11" /></a>
  <a href="https://avaloniaui.net/"><img src="https://img.shields.io/badge/Avalonia-12-8B44AC" alt="Avalonia 12" /></a>
  <a href="docs/development.en.md#publish-a-native-aot-build"><img src="https://img.shields.io/badge/Native_AOT-Enabled-0EA5E9" alt="Native AOT enabled" /></a>
  <a href="docs/development.en.md#publish-a-native-aot-build"><img src="https://img.shields.io/badge/Platform-Windows%20%7C%20macOS%20%7C%20Linux-3F729B" alt="Windows, macOS and Linux" /></a>
  <a href="LICENSE"><img src="https://img.shields.io/badge/License-MITNC--1.1-22A06B" alt="MITNC-1.1 License" /></a>
</p>

<p align="center">
  <a href="README.md">简体中文</a> · <strong>English</strong> &nbsp; | &nbsp;
  <a href="#quick-start">Quick start</a> · <a href="docs/guide.en.md">User guide</a> · <a href="docs/development.en.md">Developer guide</a>
</p>

![Vesper in dark mode with sample hosts. Nginx passes its configuration check in the terminal. The assistant is waiting for approval to reload the service on edge-01.](docs/images/workspace-en.png)

Send `/service nginx` in the terminal sidebar on `edge-01`, then switch to `api-01` to read the application logs. **The assistant continues its read-only checks on `edge-01`.** To reload Nginx, ask in a follow-up message in the original chat. The default Standard mode requires your approval for each custom shell command.

## Quick start

Install the [.NET 11 SDK](https://dotnet.microsoft.com/download/dotnet/11.0) and run Vesper from source.

```sh
git clone https://github.com/YaKun9/Vesper.git
cd Vesper
dotnet run --project src/Vesper
```

Select `+` in **SSH hosts**. Enter the address, port, and username, supply a password or private key file, and select **Connect**. On the first connection, verify the server’s SHA-256 fingerprint through a trusted channel before selecting **Trust and connect**.

**SSH and SFTP work without an AI service.** To try the Nginx check above, open **Settings → AI assistant → Add service** and [configure a service and models](docs/guide.en.md#add-a-service-and-models). In the chat, select a model that supports tool calls.

## Inside the workspace

- **[Manage multiple hosts](docs/guide.en.md#groups-and-broadcasting)** — Filter hosts by group, connect in batches, and switch between tabs. Broadcast input sends the same keystrokes to every connected terminal, including those on unselected hosts.
- **[Work with remote files](docs/guide.en.md#remote-files)** — Open SFTP from the folder icon below the terminal. Drop files to upload them, edit text, change permissions, or select a single log for AI analysis.
- **[Troubleshoot in the terminal sidebar](docs/guide.en.md#ai-troubleshooting)** — Start separate conversations on one terminal, each with its own model and access level. Paste an error screenshot or save a frequent question as a [custom command](docs/guide.en.md#custom-commands).
- **[Investigate across hosts in the AI workspace](docs/guide.en.md#ai-workspace)** — Select a gateway and an application server in one chat, set access for each, and ask the assistant to compare logs for 502 errors. Take over in a terminal at any time. Use `/migrate` to rehearse a migration between two hosts without moving data or switching traffic.
- **[Use skills and MCP](docs/guide.en.md#skills-and-mcp)** — Import local skills to reuse your team’s troubleshooting procedures. Connect an MCP server and select tools such as monitoring queries for the current chat.

## Privacy and security

Vesper collects no telemetry and never uploads crash reports automatically. It encrypts saved passwords, private key passphrases, and API keys locally. For private key files, it stores only the path.

Chat history is off by default. When you [save text history](docs/guide.en.md#save-text-history), Vesper encrypts it locally and saves only placeholders for images.

Your questions, [images](docs/guide.en.md#send-screenshots), and relevant host data go to the selected model service. Vesper can miss secrets when masking tool results. Each MCP tool call requires separate approval. The MCP server receives the approved arguments and the model receives the result.
