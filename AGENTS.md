# Vesper 协作约定

[README](README.md) 说明项目用途和运行方式。修改业务行为前，先查[已实施的决定](.agents/notes/implemented/)中与任务相关的记录，再核对当前代码。代码能说明现在怎么做，不代表每个实现细节都是长期要求。

新增或修改 TKCode.Arc 界面前，从[官方文档索引（llms.txt）](https://docs.tkcode.si/llms.txt)定位并查阅相关控件的 Markdown 文档，具体 API 按 [Directory.Packages.props](Directory.Packages.props) 锁定的版本核对。

生成 Git 提交信息时，遵循[提交信息规范](.github/copilot-instructions.md)。

编写或修改 C# 代码时，遵循 [.editorconfig](.editorconfig) 中的编码与排版约定。

## 提案不是授权

- 涉及产品边界、操作权限、持久化数据含义或跨模块职责的长期取舍，放在 [proposed/](.agents/notes/proposed/)。说明要解决的问题、主要备选及其代价，以及怎样判断做成了。普通修错和局部调整不单独写提案。
- 提案存在不等于获准实施。维护者明确批准后，在原文记下批准范围；未验收前仍留在 `proposed/`，只按批准范围执行。
- 实现并验收后，将原记录移入 `implemented/`，留下最终决定、理由和验收依据，不保留两份正文。
- 新任务与已确认的决定冲突时，指出具体冲突，请维护者决定是否改变方向。不要为让当次改动成立而自行改写原决定。

## Native AOT 红线

- 所有 JSON 序列化必须走 `System.Text.Json` 源生成（`JsonSerializerContext`），禁止无参 `JsonSerializer.Serialize` / `Deserialize`。
- 所有 `.axaml` 保持编译期绑定（全局已开启 `AvaloniaUseCompiledBindingsByDefault`），禁止在页面或控件中局部写 `x:CompileBindings="False"`。

## 模块边界与拆分

- `Renci.SshNet` 连接与流资源独占于 `SshTransport`（禁止引用 `Avalonia.*`、`ObservableObject`、`BadgeTone`）；`SshSessionService` 不直接持有底层 SSH/SFTP 连接对象，具体连接代际号、读缓冲同步消费与非阻塞关页释放顺序见[会话传输边界决定](.agents/notes/implemented/module-boundaries-and-session-split.md)。
- 单类达到约 400 行且准备新增独立职责时，先评估抽离协作者类再继续开发；禁止用无意义的 `partial class` 拆文件规避规模评审（源生成器必需的 `partial` 除外）。

