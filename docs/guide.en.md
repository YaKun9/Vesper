# Vesper user guide

[Back to README](../README.en.md) · [简体中文](guide.md) · English

[Connect to a host](#connect-to-a-host) · [Groups and broadcasting](#groups-and-broadcasting) · [Remote files](#remote-files) · [AI troubleshooting](#ai-troubleshooting) · [Send screenshots](#send-screenshots) · [Slash commands](#slash-commands) · [Workspace and appearance](#workspace-and-appearance)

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

In the example above, select `/var/log/nginx/error.log` and choose **Analyze log with AI**. Check the conversation, host, path, model and service URL. Switching the linked conversation or model, editing the connection settings or disconnecting during confirmation or reading cancels the analysis.

Vesper reads up to the **first 128 KiB** and masks recognized secrets before sending the excerpt to the model. Recent errors at the end of a large log may fall outside that range.

The result appears in the original conversation. This request includes no chat history, attachments or tools. The log and response are excluded from saved history and context transfers.

## AI troubleshooting

You can use SSH and SFTP without setting up AI. When you use the assistant, your questions and any terminal output, command results, or files it reads may reach your chosen service. Vesper masks common secret patterns in tool output, but it may miss sensitive data. Choose a service authorized to process the host’s data.

### Add a service and models

1. Open **Settings → AI assistant → Add service**. Name the service and choose a protocol. Chat Completions and Responses take a versioned base URL such as `https://ai.example.com/v1`. Messages takes the service root, such as `https://ai.example.com`.
2. Enter the API key. Type a model ID or pick one from the directory, then click `+` to add it. Add multiple models per service and set aliases, favorites, order and capabilities. Refreshing the directory keeps manual entries.
3. **Test connection** sends one short request using the current form. You can verify image, tool and reasoning support separately. These checks use synthetic inputs and may incur charges. Save the service.
4. Select **Default for new chats** or leave it empty and choose a model in chat. The existing service and model are imported on upgrade.

### Troubleshoot separate issues on one host

Open a gateway terminal and ask about frequent 502 errors. Use the new conversation icon to investigate a database issue separately. Click the conversation title to switch between them. You can search, rename, pin, archive, delete or link a conversation to another terminal. **Chat only** lets you ask questions without an SSH connection.

- Click the model beside Send. Search by alias, service or model ID. Use the arrow keys and Enter to choose, or Esc to cancel. Models with configured reasoning levels show an effort selector. Changing the default only affects new conversations.
- Finish or stop the current turn and resolve outstanding approvals before switching models. Previous messages stay visible. The new model starts with an empty context. To continue an investigation, choose **Bring context**, select messages, verify the recipient and edit the excerpt. Choose **Attach to next message**. You can remove the excerpt before sending.
- **Close chat** unlinks a terminal and keeps the messages and draft. Closing a terminal revokes that connection’s permissions and approvals. Messages and drafts remain available. Grant access again after linking another terminal. Deleting a conversation leaves your terminal open.

### Save text history

Conversations are kept in memory by default. Enable **Settings → AI assistant → Save text for new chats** for encrypted local storage. To opt in for a single conversation, select it in **Manage local history** and enable **Save text history**. Titles and text may contain sensitive information.

After restarting, select a saved conversation to see recent messages and load earlier pages. Images appear as placeholders. Drafts, approval commands and running tools are never restored. Check the actual result of any unfinished operation before retrying. Vesper never resubmits it. Use **Bring context** to share selected material with a new model session.

When turning off the default you can keep or delete saved records. Turning off history for a single conversation removes its saved copy. Messages already loaded remain visible in the current window. Check the scope before deleting a conversation.

### Choose AI tool access

Select the target tab and click the current access level below the **AI Ops Agent** input. This setting affects only AI tools. You can still use the terminal and SFTP as usual. New conversations start in Standard mode. Each conversation has separate permissions, even on the same terminal. When you switch tabs, the assistant continues in the original session. Its commands never broadcast.

| Mode | What the assistant can do |
| --- | --- |
| Read only | Inspect recent terminal output, read limited remote file content over SFTP, and run built-in read-only checks. Custom shell commands are blocked. |
| Standard | Use the same read-only tools and request your approval for each custom shell command. |
| Full access | Run any shell command as the current SSH user without further approval. This can delete files, change configuration, or stop services. |

Send `/service nginx` to investigate the service and its logs. If the assistant proposes a reload in Standard mode, review the host, full command, purpose, and risk before selecting **Approve** or **Reject**. When several commands are proposed together, only approved ones run, after you decide on all of them.

To edit a command yourself, turn off broadcasting, check that the terminal is at an empty shell prompt, then choose **Insert in terminal**. This works for single-line commands without control characters. It sends text only to the original terminal, without pressing Enter or resolving the approval request. After running a command manually, reject the corresponding request to avoid running it twice.

**Full access applies only to this conversation, model and connection.** Connect to the host, finish the current turn and resolve pending approvals. Select **Full access**, review the host and risks, then select **Enable full access**. Misleading text in logs, files, or images could trigger actions.

Click the current access level to switch back to Standard or Read only. Lowering access stops further execution but cannot undo commands already sent to the host. Reconnecting, linking another terminal, switching models or changing the service address, protocol or key resets Full access to Standard. Clearing chat leaves Full access in effect.

### Send screenshots

Choose a model that accepts images. Paste a screenshot into the AI input (⌘V on macOS, Ctrl+V on Windows and Linux), drop local images there, or click `+` at the bottom left to choose one or more images. If the clipboard contains both an image and text, Vesper imports the image only. Add your question separately. Dropping files on the SFTP list uploads them to the host.

Select a thumbnail to zoom in. Hover over Send to see the model and service address. Send images alone, with text, or with a command such as `/service nginx`. Each tab keeps its own draft. If the connection or service changes, review the destination and send again. After a failure or cancellation, choose **Restore draft** in the original tab once its input is empty.

- Attach up to four still PNG, JPEG, or WebP images per message. Each source file can be up to 16 MiB and each image up to 16 million pixels.
- After processing, the limits are 4 MiB per image and 8 MiB per message. Drafts and chat history share a 24 MiB image budget per session and 64 MiB across sessions. Remove attachments or clear old chats to free space.

Vesper keeps images in memory with the local chat. After reconnecting or changing the model service, you can still view earlier images in chat. Vesper does not automatically resend them.

> **Redact passwords, tokens, and other secrets before sending.** Vesper removes file metadata. The model still receives the visible content. Follow-up questions, tool calls, and approval decisions may resend images from chat history and incur additional charges. Clearing chat stops future resends but cannot recall content the service has already received.

## Slash commands

Type `/` at the start of the input to search for commands. Use ↑ / ↓ to select a suggestion, Tab or a click to complete it, and Esc to close the menu. With `/ser` typed, Enter or Send only completes the name. Fill in `/service nginx` and submit it. Unknown commands stay in your draft.

All commands except `/clear` send a request to the model and accept extra notes at the end. The model decides which tools to call. After a disconnect, `/diagnose` can still use output left in the current terminal. The other five troubleshooting commands require an active connection.

| Command | Purpose |
| --- | --- |
| `/diagnose` | Investigate recent terminal errors. |
| `/health` | Check system load, memory, disk usage, and failed services. |
| `/service <unit>` | Inspect a systemd service and its logs. Try `/service nginx check startup errors`. |
| `/ports` | List listening ports, network interfaces, and routes. |
| `/disk` | Check available space and inode usage by mount point. |
| `/docker` | Inspect running and stopped containers for unexpected exits or restart loops. |
| `/clear` | Clear the current session’s local chat and cancel pending approvals. Remove unsent images first. |

### Custom commands

1. Open **Settings → AI assistant → Custom commands** and select **New**. Enter `check-api` as the name. Use lowercase letters a–z, digits, and hyphens. Omit the leading `/`.
2. Add a description and a prompt such as “Check the API service status and recent error logs. Cite the evidence for your findings.” Choose an icon, leave the command enabled, and select **Save and apply**.
3. Send `/check-api focus on timeouts`. Chat shows your original command. The model receives the prompt with your extra notes in a separate section. Tool permissions follow the current connection.

Templates are shared across hosts on this computer. You can rename, disable, or delete them. Built-in commands are read-only. Select a favorite, click **Pin**, use the arrows to change its position, then save.

**Templates are stored as plain text in `commands.json` in the application data directory. Keep credentials out.** Built-in names, aliases, and disabled command names stay reserved. Rename conflicting templates. If the file changes while you edit, copy your unsaved work before choosing **Reload**.

## Workspace and appearance

Drag or collapse the hosts, terminal, ops logs, and AI panels. Vesper remembers the arrangement. To restore the original layout, go to **Settings → Workspace → Reset layout**.

Use **Settings → Appearance** to switch between English and Simplified Chinese, choose a light or dark theme, and set the interface font and size (Inter, 14 by default). Adjust terminal colors, font, size, and scrollback separately in **Settings → Terminal**.
