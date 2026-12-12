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
  <a href="LICENSE"><img src="https://img.shields.io/badge/License-MIT-22A06B" alt="MIT License" /></a>
</p>

<p align="center">
  <a href="README.md">简体中文</a> · <strong>English</strong> &nbsp; | &nbsp;
  <a href="#quick-start">Quick start</a> · <a href="docs/guide.en.md">User guide</a> · <a href="docs/development.en.md">Developer guide</a>
</p>

![Vesper in dark mode with sample hosts. Nginx passes its configuration check in the terminal. The assistant is waiting for approval to reload the service on edge-01.](docs/images/workspace-en.png)

Ask the assistant to check Nginx on `edge-01`, then switch to `api-01` to compare logs. **The assistant stays on `edge-01`.** When it proposes reloading the service, you can review the host and the full command before deciding whether to run it.

## Quick start

Install the [.NET 11 SDK](https://dotnet.microsoft.com/download/dotnet/11.0) and run Vesper from source.

```sh
git clone https://github.com/YaKun9/Vesper.git
cd Vesper
dotnet run --project src/Vesper
```

Select `+` in **SSH hosts**, enter your connection details, choose a password or private key, and select **Connect**. On first use, verify the server fingerprint through a trusted channel before selecting **Trust and connect**.

**SSH and SFTP work without an AI service.**

## Inside the workspace

- **[Manage multiple hosts](docs/guide.en.md#groups-and-broadcasting)** — Filter hosts by group, connect in batches, and switch between tabs. Turn on broadcast input to send the same keystrokes to every connected session.
- **[Work with remote files](docs/guide.en.md#remote-files)** — Open SFTP from the folder icon below the terminal. Drop files to upload them, edit text, change permissions, or select a single log for AI analysis.
- **[Troubleshoot with AI](docs/guide.en.md#ai-troubleshooting)** — Configure a model, then type `/service nginx` in AI Ops Agent to check the service and its recent logs. The assistant can run built-in read-only checks on its own. **Custom commands require your approval.**

## Privacy and security

Vesper collects no telemetry and never uploads crash reports automatically. It encrypts saved passwords, private key passphrases, and API keys locally. For private key files, it stores only the path.

When you use AI, your questions and relevant terminal output, command results, or file contents go directly to the model service you configure. Vesper masks recognized secrets in tool results but can miss sensitive data. Choose a service authorized to receive your hosts’ data.
