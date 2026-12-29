# AgentEnv Installer

**把团队的 AI 工作环境装进一个 `agentenv/` 文件夹。** 按岗位分发规则、Skill、MCP 和工具，组员选岗位、选已有的 AI 客户端，就能在当前项目里用起来。无需修改业务代码，也不用重新编译安装器。

[下载 Windows x64 安装器](https://github.com/key-zxy/agentevn-installer/releases/latest) · [标准示例](examples/agentenv/) · [安装器开发与构建](docs/development.md)

![AgentEnv 环境包结构：公共层加所选岗位层，经 GUI 或 CLI 部署到项目与客户端配置](docs/agentenv-flow.svg)

## 1. 先跑通一个示例

1. 从 [Releases](https://github.com/key-zxy/agentevn-installer/releases/latest) 下载 **`agentenv-example-…-windows-x64.zip`**，解压到一个空测试目录，保留里面的 `agentenv/`。
2. **选环境**：双击 `agentenv/agentenv-installer.exe`，选「岗位环境模板」。来源默认本地，可以展开切换；客户端会预填，可展开更换或多选。可选能力按需展开。
3. **确认安装**：点击「检查并继续」，确认目标和变更摘要后开始部署。能力清单、依赖和配置差异按需展开；未经明确勾选不会覆盖冲突文件。部署结束后直接显示结果。示例里的 MCP 地址和命令是占位，不能实际连接或运行。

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

**② 写两份规则。** 公共规则写全组都要遵守的约定，例如「改文件前先看项目 README」。岗位规则只写该岗位的工作方式，例如「活动需求先列出触发条件、奖励和验收标准」。部署时会把公共与所选岗位的规则合并进项目 `AGENTS.md` 及适用的客户端规则文件的托管区块，已有的普通内容保留。让规则明确指向项目根下的 `agentenv/specs/<模块 ID>/spec.md`，并说明何时必读；不要指向打包用的 `env-*/specs/`。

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

它也可以从零按需求构建，或盘点存量项目后增量迁移；不会覆盖原来的规则和客户端配置。发布页可下载完整 Skill ZIP，里面包含配置模板、能力编写标准和「复用 → 扩展 → 自研」选型规则。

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

> AgentEnv 配置已有客户端，不替你安装 AI 客户端，也不会在部署时启动或连接 MCP。Tool 的入口不会自动运行；可信本地包声明的初始化是单独的步骤。客户端名称和图标仅用于识别各自产品，归各自权利人所有。


### 验证 MCP

安装完成后点击 **验证 MCP**，或在项目根目录执行 `agentenv mcp-check --json`。
CLI 默认使用本地安装记录中的岗位与可选 MCP；也可以指定 `--role`，重复指定 `--mcp`，
或以 `--no-optional-mcp` 仅验证必装 MCP。使用独立环境来源时再次指定 `--source`。
请只对可信环境执行此检查：它会启动清单中的本地命令或连接远端地址，但不会执行任何业务工具，
也不会改写客户端配置。它验证环境清单对应的服务，不代表每个客户端都已成功注册。
可在各服务的 `mcp.json` 声明 `"expectedTools": ["tool_name"]`，让检查验证工具名。
健康检查失败与安装结果分开；CLI 返回退出码 1 并保留逐项报告。

同名手工 MCP 默认保留。确认页可逐项勾选替换，重新检查后再部署；原始客户端配置会先备份。CLI 在 plan 和 apply 同时传入相同的 --override-mcp CLIENT/ID，并用计划 ID 确认。

### 工具初始化

可信本地 Tool 可在 tool.json 声明 setup：arguments 和 writes 分别描述参数与预计写入范围，可用 description 描述初始化行为。GUI 在确认页先列出本次待安装的依赖，点开始部署后才执行相应初始化，不需要额外勾选。初始化失败可以单独重试。使用外部环境源时不注册、不执行初始化。

- powershell：script 指包内 .ps1；遵守 Windows 脚本执行策略。部署器要求退出码为 0 且收到本次调用的完成标记。若未收到标记，请在结果页查看 PowerShell 路径、脚本、退出码和错误输出，检查 Windows PowerShell 5.1 后重试。脚本需自行验证安装产物，失败时抛出异常或返回非零退出码。
- python：script 指包内 .py；需要 Python 3.10+ 和 pip。配置 runtime 时才支持下载指定 Python 安装包，需提供 version、HTTPS url 和 sha256。
- npm：script 指包内 package-lock.json，需一起提供 package.json、npm-lock 检测字段、HTTPS registry 和 verifyScript；需要本机已有符合要求的 Node.js 和 npm。

writes 是影响说明，不是权限隔离。只对信任的本地环境执行部署和初始化。
CLI 在部署后先用 agentenv setup-tool --tool ID 预览，再带预览返回的 --setup-id 执行。初始化失败不回滚已完成的环境部署。

### 能力依赖与初始化说明

在 Tool 的 tool.json、MCP 的 mcp.json 或 Skill 同目录的可选 skill.json 里声明 dependencies 数组。统一字段：name（必填）、version（可选）、action（必填）、detail（可选）。动作：

- require：仅要求，不自动安装。
- manual：需要手动准备。
- install-if-missing / install：仅用于声明 setup 的 Tool，分别表示按需安装或执行初始化安装。

未声明 detector 时只展示要求。内置 detector 可读取本机版本：node、npm 和 python 检查本机安装信息；json、npm-lock 和 python-metadata 则按所声明的版本文件或项目安装记录检查。预检不会执行包内脚本。能力页用卡片右侧箭头展开，显示「当前 → 目标」与安装状态；第 6 页只列实际计划改动和待安装项。setup.description 用于说明初始化会做什么。

## 自定义依赖检测（本地工具探针）

保留原有依赖字段。需要项目自己的检查时，在工具的 tool.json 中加 probe，把脚本放在该工具目录的 checks/ 下：

~~~json
{
  "dependencies": [
    {
      "name": "示例组件",
      "version": ">=1.2.0",
      "action": "require",
      "probe": {
        "runner": "python",
        "entry": "checks/example.py",
        "timeoutMs": 5000
      }
    }
  ]
}
~~~

- 支持 runner 为 python（.py）或 node（.cjs），从本机 PATH 等常规位置查找已安装的解释器，不会为探针安装运行环境。默认超时 5 秒，可配置 250–8000 毫秒。
- 探针入口以标准输入运行，工作目录是项目根，环境变量 AGENTENV_PROJECT_ROOT 和 AGENTENV_PROBE_PATH 分别提供项目根和原始脚本路径。不要用 __file__ 或 __dirname 定位脚本所在目录。
- 标准输出只写一个 UTF-8 JSON 对象。例如 {"status":"installed","version":"1.2.0"}、{"status":"missing"} 或 {"status":"unknown","detail":"未找到可读的版本记录"}。detail 可省略；只有 installed 可带 version。异常退出、超时、输出超限和协议错误均显示「无法检测」，不会当作「未安装」。
- 部署器计算 satisfies：普通版本按精确匹配，>= 使用数字版本比较；无法比较时返回 null。探针只提供诊断结果，不会自行安装、跳过或改变部署计划。部署初始化仍走 setup。
- 普通计划不执行脚本；本地环境可在确认页点「运行自定义检测」，确认路径后执行。外部环境（包括共享网盘）不执行。脚本以当前账号运行，并不隔离；只批准信任且遵守只读约定的脚本。

CLI 先查看，再用返回的 probeId 确认。修改工具清单或脚本后必须重新确认：

~~~powershell
agentenv check-tool --role dev --tool example --json
agentenv check-tool --role dev --tool example --probe-id <probeId> --json
~~~

## Nested Spec layout

A Spec lives at `env-<role>/specs/<capability>/spec.md`. Optional domain folders may precede the capability, for example `env-client/specs/lua/ui/spec.md` becomes `agentenv/specs/lua/ui/spec.md`. Flat layouts still work; the full relative path is the identity. For example, `lua/ui` and `design/ui` can coexist, but duplicate full paths across environment layers are rejected. Any folders under a capability that already has a `spec.md` are its supporting files, not separate capabilities.

When moving a managed Spec to a domain, review the deployment plan: it adds the new path and removes the old unmodified managed file. Locally modified or unmanaged old files are preserved for manual review. Update any project navigation and unarchived change paths in the environment bundle before deploying.

Run the regression after building: `py -3 tests/nested-specs.py dist/win-x64/agentenv.exe`.


### 可选的 Spec 导览

公共环境可在 env-common/specs/index.html 提供一个离线 HTML 首页。部署器将其作为受管资源同步到 agentenv/specs/index.html，不计入 Spec 能力清单；已有本地修改沿用部署冲突策略。角色目录不覆盖这份公共首页。
