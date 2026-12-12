"""只在回环地址提供临时 SSH、隔离 SFTP 和固定的模型响应。没有真实命令解释器。"""

import asyncio
import json
import sys
import threading
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path

import asyncssh


class Chat(BaseHTTPRequestHandler):
    def do_POST(self):
        request = json.loads(self.rfile.read(int(self.headers["Content-Length"])))
        # 第一轮请求审批，续接时只回复文本。既不调用模型，也不访问外部网络。
        if not request.get("tools"):
            Path("log-request.json").write_text(json.dumps(request, ensure_ascii=False), encoding="utf-8")
            delta = {"role": "assistant", "content": "analysis done"}
            finish = "stop"
        elif any(m["role"] == "tool" for m in request["messages"]):
            delta = {"role": "assistant", "content": "done"}
            finish = "stop"
        else:
            call = {
                "name": "exec_shell_command",
                "arguments": json.dumps({"command": "printf vesper-test", "reason": "fixture"})
            }
            delta = {"role": "assistant", "tool_calls": [
                {"type": "function", "index": 0, "id": "call_1", "function": call}
            ]}
            finish = "tool_calls"

        self.send_response(200)
        self.send_header("Content-Type", "text/event-stream")
        self.end_headers()
        for body, reason in [(delta, None), ({}, finish)]:
            packet = {"id": "chatcmpl-test", "object": "chat.completion.chunk", "created": 1,
                      "model": "local", "choices": [{"index": 0, "delta": body, "finish_reason": reason}]}
            self.wfile.write(f"data: {json.dumps(packet)}\n\n".encode())
        self.wfile.write(b"data: [DONE]\n\n")


class Server(asyncssh.SSHServer):
    connections = set()

    def connection_made(self, conn):
        self.conn = conn
        self.connections.add(conn)

    def connection_lost(self, exc):
        self.connections.discard(self.conn)

    def begin_auth(self, username):
        return False


async def record(process):
    if process.command is not None:
        with open("exec.txt", "a", encoding="utf-8") as commands:
            commands.write(process.command + "\n")
        process.exit(0)
        return
    while data := await process.stdin.read(4096):
        with open("pty.bin", "ab") as terminal:
            terminal.write(data)
    process.exit(0)


async def main():
    chat = ThreadingHTTPServer(("127.0.0.1", 0), Chat)
    threading.Thread(target=chat.serve_forever, daemon=True).start()
    key = asyncssh.generate_private_key("ssh-ed25519")
    async with await asyncssh.listen(
        "127.0.0.1", 0, server_factory=Server, server_host_keys=[key], encoding=None,
        process_factory=record, line_editor=False,
        sftp_factory=lambda channel: asyncssh.SFTPServer(channel, chroot=str(Path("files").resolve()))
    ) as ssh:
        print(ssh.get_port(), chat.server_port, key.get_fingerprint(), flush=True)
        while await asyncio.to_thread(sys.stdin.readline) == "drop\n":
            for connection in list(Server.connections):
                connection.abort()
            print("dropped", flush=True)
    chat.shutdown()


asyncio.run(main())
