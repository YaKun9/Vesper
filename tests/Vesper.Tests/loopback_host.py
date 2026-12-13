"""只在回环地址提供临时 SSH、隔离 SFTP 和固定的模型响应。没有真实命令解释器。"""

import asyncio
import json
import sys
import threading
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path

import asyncssh


class Chat(BaseHTTPRequestHandler):
    def do_GET(self):
        if self.path != "/v1/models":
            self.send_error(404)
            return
        items = [{"object": "model", "id": f"local-{index}", "owned_by": "local", "created": 1}
                 for index in range(1000)]
        self.send_response(200)
        self.send_header("Content-Type", "application/json")
        self.end_headers()
        self.wfile.write(json.dumps({"object": "list", "data": items}).encode())

    def do_POST(self):
        request = json.loads(self.rfile.read(int(self.headers["Content-Length"])))
        model = request["model"]
        continuation = any(m["role"] == "tool" for m in request["messages"])
        if model == "gateway-error" or (model == "resume-error" and continuation):
            self.send_response(400)
            self.send_header("Content-Type", "application/json")
            self.end_headers()
            self.wfile.write(b'{"error":{"message":"TOKEN=synthetic-marker local-fixture-key","type":"invalid_request_error","code":"invalid_request"}}')
            return
        # 第一轮请求审批，续接时只回复文本。既不调用模型，也不访问外部网络。
        if not request.get("tools"):
            Path("log-request.json").write_text(json.dumps(request, ensure_ascii=False), encoding="utf-8")
            delta = {"role": "assistant", "content": "analysis done"}
            finish = "stop"
        elif continuation:
            if model == "a12-pair":
                tools = sorted((m for m in request["messages"] if m["role"] == "tool"), key=lambda m: m["tool_call_id"])
                result = ",".join(f'{m["tool_call_id"][-1]}={"STDOUT" in str(m["content"])}' for m in tools)
                with open("log-request.json", "a", encoding="ascii") as log:
                    log.write(result)
            if model in ("command-error", "file-error"):
                marker = "unsafe" if "synthetic-marker" in json.dumps(request["messages"]) else "safe"
                Path("log-request.json").write_text(marker, encoding="ascii")
            delta = {"role": "assistant", "content": "done"}
            finish = "stop"
        else:
            call = {
                "name": "exec_shell_command",
                "arguments": json.dumps({"command": "printf vesper-test", "reason": "fixture"})
            }
            if model == "access":
                call["arguments"] = json.dumps({"command": "printf TOKEN=synthetic-marker", "reason": "synthetic-marker"})
            elif model == "multiline":
                call["arguments"] = json.dumps({"command": "forbidden\n", "reason": "fixture"})
            elif model == "health":
                call = {"name": "run_health_check", "arguments": "{}"}
            elif model == "file-error":
                call = {"name": "read_remote_file", "arguments": json.dumps({"remotePath": "/fixture"})}
            delta = {"role": "assistant", "tool_calls": [
                {"type": "function", "index": 0, "id": "call_1", "function": call}
            ]}
            if model == "a12-pair":
                other = {"name": "exec_shell_command", "arguments": json.dumps({"command": "printf vesper-second", "reason": "fixture"})}
                delta["tool_calls"].append({"type": "function", "index": 1, "id": "call_2", "function": other})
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
    public_key = None

    def connection_made(self, conn):
        self.conn = conn
        self.connections.add(conn)

    def connection_lost(self, exc):
        self.connections.discard(self.conn)

    def begin_auth(self, username):
        return self.public_key is not None

    def public_key_auth_supported(self):
        return self.public_key is not None

    def validate_public_key(self, username, key):
        return key == self.public_key


async def record(process):
    if process.command is not None:
        with open("exec.txt", "a", encoding="utf-8") as commands:
            commands.write(process.command + "\n")
        process.exit(0)
        return
    while True:
        try:
            data = await process.stdin.read(4096)
        except asyncssh.TerminalSizeChanged:
            continue
        if not data:
            break
        with open("pty.bin", "ab") as terminal:
            terminal.write(data)
    process.exit(0)


class Files(asyncssh.SFTPServer):
    async def read(self, file_obj, offset, size):
        data = super().read(file_obj, offset, size)
        gate = Path("hold-read")
        if gate.exists():
            Path("reading").touch()
            while gate.exists():
                await asyncio.sleep(0.005)
        return data

    async def open(self, path, pflags, attrs):
        stream = super().open(path, pflags, attrs)
        # Hold the successful OPEN response after exclusive creation, before the client owns a handle.
        if b".vesper-" in path:
            gate = Path("hold-create")
            try:
                while gate.exists():
                    await asyncio.sleep(0.005)
            except BaseException:
                stream.close()
                raise
        return stream


async def open_files(channel):
    # Tests hold SFTP VERSION pending independently of the interactive SSH stream.
    gate = Path("hold-sftp")
    if gate.exists():
        Path("sftp-waiting").touch()
        while gate.exists():
            await asyncio.sleep(0.01)
    return Files(channel, chroot=str(Path("files").resolve()))


async def main():
    chat = ThreadingHTTPServer(("127.0.0.1", 0), Chat)
    threading.Thread(target=chat.serve_forever, daemon=True).start()
    key = asyncssh.generate_private_key("ssh-ed25519")
    if len(sys.argv) == 2:
        identity = asyncssh.generate_private_key(sys.argv[1])
        Server.public_key = identity.convert_to_public()
        identity.write_private_key("plain", format_name="pkcs8-pem")
        identity.write_private_key("encrypted", format_name="pkcs8-pem", passphrase="fixture")
    async with await asyncssh.listen(
        "127.0.0.1", 0, server_factory=Server, server_host_keys=[key], encoding=None,
        process_factory=record, line_editor=False,
        sftp_factory=open_files
    ) as ssh:
        print(ssh.get_port(), chat.server_port, key.get_fingerprint(), flush=True)
        while command := await asyncio.to_thread(sys.stdin.readline):
            for connection in list(Server.connections):
                if command == "disconnect\n":
                    # disconnect() closes all channels first. Exercise a direct SSH disconnect without CHANNEL_CLOSE.
                    connection._send_disconnect(asyncssh.DISC_BY_APPLICATION, "fixture", "en-US")
                    connection._force_close(None)
                else:
                    connection.abort()
            print("dropped", flush=True)
    chat.shutdown()


asyncio.run(main())
