# Vesper user guide

[Back to README](../README.en.md) · [简体中文](guide.md) · English

[Connect to a host](#connect-to-a-host) · [Groups and broadcasting](#groups-and-broadcasting) · [Remote files](#remote-files) · [AI troubleshooting](#ai-troubleshooting) · [Slash commands](#slash-commands) · [Workspace and appearance](#workspace-and-appearance)

## Connect to a host

1. Select `+` in **SSH hosts**. Enter the host address, port, and username. Enter your login password or choose a local private key file. For an encrypted key, enter its passphrase as well.
2. Select **Connect** to save the host and sign in. Select **Save** to keep the settings for later.
3. On your first connection, obtain the server’s SHA-256 fingerprint from the administrator or another trusted source. Verify the address, port, and fingerprint before selecting **Trust and connect**.

Click a host row to switch to its terminal or open a disconnected tab. Click the plug icon on the row or **Connect** at the bottom of the terminal to sign in. To open another session on the same host, choose **Connect in new tab** from the host editor’s **Connect** menu.

### What if the fingerprint changes?

Vesper pauses the connection and displays both fingerprints. Ask the administrator why the key changed and verify the new fingerprint before choosing **Replace key and connect**. Cancel the connection if you can’t verify the key.

Go to **Settings → Terminal → Known hosts** to copy a fingerprint or revoke trust. Revoking trust keeps the host settings and prompts you to verify the fingerprint again the next time you connect.

### Keep-alives and automatic reconnection

Adjust the keep-alive interval in **Settings → Terminal → SSH connections**. The default is 30 seconds. Set it to `0` to disable keep-alives. Changes apply on the next connection.

**Reconnect automatically** is off by default. Enable it per host in the host editor. After a network interruption, Vesper retries an established connection up to three times, waiting 2, 4, and 8 seconds. A stable connection for 30 seconds resets the count. Select **Stop** or close the tab to stop retrying.

Vesper verifies the host again on reconnect. Pending command approvals expire, and Vesper discards unsent input.

## Groups and broadcasting

Enter or select a group in the host editor. Leave it blank for **Ungrouped**. Tags are independent of groups. Filter by group, then search by name, tag, address, or group.

Choose **Select hosts** next to the group filter. Check individual hosts or choose **Select all visible hosts**, then move, connect, or disconnect them from the bottom of the sidebar. Changing the search or group clears the selection. Verify each host’s fingerprint when prompted. Disconnecting affects all matching sessions for the selected hosts and leaves the tabs open.

> **The selection never limits broadcasting.** Click **Broadcast input** in the toolbar. While the button is highlighted, keystrokes and pasted text go to **every connected SSH session**. Even if you select only test hosts, connected production hosts receive the same input. Click again to turn it off. Connecting in bulk leaves broadcasting unchanged.

## Remote files

Once connected, select the folder icon at the bottom of the terminal to open **SFTP files**. The window stays with the connection that opened it, even when you switch tabs. Reopen the file window after reconnecting. The SSH terminal remains available on servers without SFTP.

![The SFTP window in the light theme with error.log selected in /var/log/nginx](images/files-en.png)

- **Browse and transfer files.** Enter an absolute remote directory path or double-click a directory. Select **Upload** or drag local files onto the list. Select a regular file and choose **Download** to save it locally. Both operations refuse to overwrite existing files. Choose a different filename to resolve a conflict.
- **Change permissions.** Select a file or directory, enter three octal digits such as `640`, and confirm **Apply permissions**. The file manager blocks direct edits to symbolic links and won’t overwrite special permission bits with a three-digit mode.
- **Edit text.** Select a UTF-8 file up to 1 MiB and choose **Open**. Check the host and path before saving. If the remote file has changed, copy your edits, reopen the file, and merge the changes.

> **Saving replaces the original file.** The server must support atomic POSIX rename. The temporary file and original must have the same owner and group. Replacement changes the inode and may lose ACLs, extended attributes, or hard link relationships. Use a different editor when these properties must be preserved. Avoid concurrent edits from other clients.

### Analyze a single log file

In the example above, select `/var/log/nginx/error.log` and choose **Analyze log with AI**. Verify the host, path, model, and service URL before confirming. A change to the service settings requires a new confirmation.

Vesper reads up to the **first 128 KiB** and masks recognized secrets before sending the excerpt to the model. Recent errors at the end of a large log may fall outside that range.

The result appears in the original session’s AI panel. This request includes no chat history and gives the model no access to remote tools.

## AI troubleshooting

You can use SSH and SFTP without setting up AI. When you use the assistant, your questions and any terminal output, command results, or files it reads may reach your chosen service. Vesper masks common secret patterns in tool output, but it may miss sensitive data. Choose a service authorized to process the host’s data.

### Configure a model

1. Open **Settings → AI service** and choose the protocol. Chat Completions and Responses take a versioned base URL such as `https://ai.example.com/v1`. Messages takes the service root, such as `https://ai.example.com`.
2. Enter your API key. Choose a model that supports tool calls. Type its ID or use the arrow in the model field to fetch the model list.
3. **Test connection** sends a short request with the current form values and may incur a small charge. Select **Save and apply** to activate the configuration.

### Investigate a service and review commands

Select the target host’s tab and send `/service nginx` in **AI Ops Agent**. The assistant can inspect recent terminal output, read remote files over SFTP, and run built-in read-only checks. It stays in the original session when you switch tabs. Its commands never broadcast.

Custom commands require your approval. Review the host, full command, purpose, and risk before selecting **Approve** or **Reject**. When the assistant proposes several commands together, decide on each one. Only approved commands run, and execution waits for all decisions.

To edit a command yourself, turn off broadcasting, check that the terminal is at an empty shell prompt, then choose **Insert in terminal**. This works for single-line commands without control characters. It sends text only to the original terminal, without pressing Enter or resolving the approval request. After running a command manually, reject the corresponding request to avoid running it twice.

## Slash commands

Type `/` in the AI input to browse commands. All commands except `/clear` send a request to the model.

| Command | Purpose |
| --- | --- |
| `/diagnose` | Investigate recent terminal errors. Add details after the command. |
| `/health` | Check system load, memory, disk usage, and failed services. |
| `/service <unit>` | Inspect a systemd service and its recent logs. |
| `/ports` | List listening ports, network interfaces, and routes. |
| `/disk` | Check available space and inode usage by mount point. |
| `/docker` | Inspect running and stopped containers for unexpected exits or restart loops. |
| `/clear` | Clear the current session’s chat locally and cancel its pending approvals. |

## Workspace and appearance

Drag or collapse the hosts, terminal, ops logs, and AI panels. Vesper remembers the arrangement. To restore the original layout, go to **Settings → Workspace → Reset layout**.

Use **Settings → Appearance** to switch between English and Simplified Chinese, choose a light or dark theme, and set the interface font and size (Inter, 14 by default). Adjust terminal colors, font, size, and scrollback separately in **Settings → Terminal**.
