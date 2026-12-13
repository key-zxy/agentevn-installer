# AgentEnv Installer

**把团队的 AI 工作环境装进一个 `agentenv/` 文件夹。** 按岗位分发规则、Skill、MCP 和工具，组员选岗位、选已有的 AI 客户端，就能在当前项目里用起来。无需修改业务代码，也不用重新编译安装器。

[下载 Windows x64 安装器](https://github.com/key-zxy/agentevn-installer/releases/latest) · [标准示例](examples/agentenv/) · [安装器开发与构建](docs/development.md)

![AgentEnv 环境包结构：公共层加所选岗位层，经 GUI 或 CLI 部署到项目与客户端配置](docs/agentenv-flow.svg)

## 1. 先跑通一个示例

1. 从 [Releases](https://github.com/key-zxy/agentevn-installer/releases/latest) 下载 **`agentenv-example-…-windows-x64.zip`**，解压到一个空测试目录，保留里面的 `agentenv/`。
2. 双击 `agentenv/agentenv-installer.exe`，选「岗位环境模板」和你的客户端，比如 Codex。
3. 看过公共能力、岗位能力，再勾可选项。先**检查计划**，确认写入路径后再部署。示例只用于展示结构，里面的 MCP 地址和命令都是占位，不能实际连接或运行。

已有团队环境包？只下载单文件 **`agentenv-installer.exe`**，放到项目的 `agentenv/` 下。独立 CLI 在另一个 ZIP；图形版不需要旁边再放 CLI。Windows x64 运行不需要预装 .NET、Node.js 或 Python。

## 2. 搭自己的 `agentenv/`

**先用一份公共规则和一份岗位规则跑通，再按需加能力。** 可以复制 [标准示例](examples/agentenv/) 改，也可以直接建立下面这个最小结构。

```text
MyProject/                          # 项目根目录
└── agentenv/
    ├── agentenv-installer.exe      # 图形版入口；用 CLI 时不必放
    ├── env-common/
    │   ├── env.json
    │   └── prompt/agents.common.md
    └── env-design/
        ├── env.json
        └── prompt/agents.role.md
```

**① 填两个清单。** 每个环境只写格式版本、ID、显示名和环境版本。公共层固定叫 `env-common`，ID 固定为 `common`；岗位目录用 `env-<岗位>`，新建时建议让目录后缀和清单 ID 一致。ID 用小写字母、数字、连字符或下划线，以字母或数字开头。发布后尽量保留 ID，用 `label` 改展示名，避免本地部署记录被识别为另一个岗位。

```json
{"schema": 1, "id": "common", "label": "团队公共环境", "version": "1.0.0"}
```

```json
{"schema": 1, "id": "design", "label": "策划", "version": "1.0.0"}
```

第一段保存为 `env-common/env.json`，第二段保存为 `env-design/env.json`。公共和各岗位**分别维护版本号**。加客户端岗位时，再建 `env-client/` 和自己的 `env.json`，不用改安装器。

**② 写两份规则。** 公共规则写全组都要遵守的约定，例如「改文件前先看项目 README」。岗位规则只写该岗位的工作方式，例如「活动需求先列出触发条件、奖励和验收标准」。部署时会把公共与所选岗位的规则合并进项目 `AGENTS.md` 及适用的客户端规则文件的托管区块，已有的普通内容保留。

**③ 按需添能力。** 下表的目录都放在 `env-common/` 或所选岗位的 `env-*/` 内；没有就不建。**目录决定必装还是可选，不在 `env.json` 里写 MCP 或 Tool 列表。**

| 想加什么 | 放在哪 | 部署后去哪 |
| --- | --- | --- |
| 项目规范 | `specs/<id>/spec.md` | `agentenv/specs/<id>/` |
| 必装 / 可选 Skill | `skills/<id>/SKILL.md` / `optional-skills/<id>/SKILL.md` | 所选客户端的项目 Skill 目录 |
| 必装 / 可选 MCP | `mcp/<id>/mcp.json` / `optional-mcp/<id>/mcp.json` | 写入所选客户端支持的项目 MCP 配置 |
| 必装 / 可选工具 | `tools/<id>/tool.json` / `optional-tools/<id>/tool.json` | 将工具目录同步到 `agentenv/tools/<id>/`，不执行入口 |
| 项目配置 / 岗位补充 | `prompt/config.yaml` / 岗位内的 `prompt/context.txt` | 需要时生成 `agentenv/config.yaml` |

- **必装**：选中岗位后自动纳入计划；**可选**：勾选才纳入，后续默认沿用该岗位的选择。同一能力类型的 ID 不要跨公共层、岗位层或必装区、可选区重名。
- **Skill**：在 `SKILL.md` 顶部写 `name` 和 `description` 的 YAML 元数据，正文写操作步骤。[看示例](examples/agentenv/env-template/skills/role-skill-example/SKILL.md)。
- **Tool**：`tool.json` 可写 `title`、`description`、`entry`；入口是相对工具目录的路径，不写也可以只分发说明和文件。[看示例](examples/agentenv/env-common/tools/common-tool-example/)。
- **MCP**：本地用 `transport: "stdio"`、`command`、`args`；在线用 `transport: "http"` 和 `url`。需要令牌时用 `bearerTokenEnv` 指定环境变量名，不在环境包里保存令牌。客户端对传输和凭据引用的支持不同，以预览提示为准。[看本地示例](examples/agentenv/env-common/mcp/common-mcp-example/mcp.json) · [看在线示例](examples/agentenv/env-template/mcp/role-mcp-example/mcp.json)。
- **配置**：`prompt/config.yaml` 优先用公共层，缺失时用岗位层；岗位 `context.txt` 会追加到 `context`。已有 `context` 时请用 YAML 块写法，例如 `context: |`。
- **安装器外观**：可在公共层用 `installer.json` 改安装器文案，用 `installer-logo.png` 提供页眉图标；这不会修改 EXE 的应用图标。

**④ 预览后再分发。** 只把 `env-common/` 和需要的岗位源目录随项目共享，按需附带图形安装器。先移除不打算使用的占位项，尤其是必装 MCP。部署后的 `agentenv/specs/`、`tools/`、`workspace/`、`config.yaml` 和 `.deployment-state/` 是项目本地产物，不要当作团队环境包回传。规则和适配器也可能写入项目根目录或客户端项目配置，请以预览为准。保留本地部署回执，安装器靠它识别哪些内容由自己管理。

## 让 Agent 帮你搭环境

使用 [agentenv-builder Skill](.agents/skills/agentenv-builder/SKILL.md)。在目标项目中，将整个 `agentenv-builder/` 复制到客户端的项目 Skill 目录（Codex 是 `.agents/skills/`），或直接把 `SKILL.md` 作为任务说明提供给 Agent。

> 用 agentenv-builder，根据这个项目的现状搭一套 AgentEnv。分客户端和策划两个岗位，共用规则放公共层，额外工具做成可选。先构建并预览，不部署。

它也可以从零按需求构建，或盘点存量项目后增量迁移；不会覆盖原来的规则和客户端配置。

## 3. 用 CLI 预览和部署

下载 CLI ZIP，解压后把 `agentenv.exe` 所在目录加进用户 PATH。以下命令在目标项目根目录运行；没加 PATH 时，用 EXE 的完整路径。示例使用上一节新建的 `design` 岗位：

```powershell
agentenv list --root .
$plan = agentenv plan --root . --role design --client codex --json | ConvertFrom-Json
$plan.preview.changes | Format-Table
agentenv apply --root . --role design --client codex --plan-id $plan.preview.planId
agentenv doctor --root . --source .
```

- `plan` 只读；`apply` 用同一组选项和计划 ID 执行。文件变化后请重新预览。默认保留本机冲突，明确要覆盖的文件才在 `apply` 加 `--override <相对路径>`。
- 复选：可重复传 `--client`、`--skill`、`--tool` 或 `--mcp`。`--no-optional` 清空全部可选项；也可用 `--no-optional-skills`、`--no-optional-tools`、`--no-optional-mcp` 分组清空。
- 自动化可用 `install --yes` 一次完成预览与执行，仍保留冲突；团队初次部署建议先用上面的两步。退出码：`0` 成功，`1` 失败，`2` 部分部署。
- 共享环境包可用 `--source` 指向可信本地目录或已登录的 SMB 共享；`--root` 始终是写入目标。GUI 可在「环境来源」读取共享路径。安装器不写回环境源，也不保存共享登录凭据。

> AgentEnv 配置已有客户端，不替你安装 AI 客户端、不运行 Tool、不启动或连接 MCP。客户端名称和图标仅用于识别各自产品，归各自权利人所有。
