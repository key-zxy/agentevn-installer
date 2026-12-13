# AgentEnv Installer

按岗位为已有的 Agent 客户端一键配置项目环境。支持 Windows x64 原生图形向导与 CLI，不需要预装 .NET、Node.js、Python、包管理器或其他项目工作流工具。安装器本身不联网安装组件，不启动 MCP、脚本或 Agent；团队自行选用的能力仍可能有自己的运行要求。

## 下载（Windows x64）

在 [Releases](https://github.com/key-zxy/agentevn-installer/releases) 选择适合你的下载：

- 图形版：已经有项目环境包，就把 agentenv-installer.exe 放进项目的 agentenv/，双击打开。
- 命令行版：解压 agentenv-cli-v0.1.0-windows-x64.zip，把 agentenv.exe 所在目录加到用户 PATH，即可在不同项目中调用。
- 第一次试用：下载 agentenv-example-v0.1.0-windows-x64.zip，解压到一个空项目目录后打开 agentenv/agentenv-installer.exe，先预览。示例不会提供实际可用的 MCP 服务。

客户端名称和图标仅用于识别各自的产品，归各自权利人所有；AgentEnv 不代表这些项目或厂商。

## 运行

发行目录中的 `agentenv.exe` 是命令行入口，`agentenv-installer.exe` 是双击入口。图形 EXE 内置 CLI；独立 CLI 可以单独分发。将需要的入口放在项目根目录或项目根下的 `agentenv/`，则能从自身位置识别就近的本地环境包。CLI 也支持 `--root` 显式指定部署目标。

```text
MyProject/
  agentenv/
    agentenv-installer.exe       # 单文件图形版
    env-common/
      env.json
      prompt/agents.common.md
      specs/<id>/spec.md
      tools/<id>/tool.json
    env-reviewer/
      env.json
      prompt/agents.role.md
      skills/<id>/SKILL.md
      optional-skills/<id>/SKILL.md
      mcp/<id>/mcp.json
      optional-tools/<id>/tool.json
      optional-mcp/<id>/mcp.json
```

公共清单示例：`{"schema":1,"id":"common","label":"公共","version":"1.0.0"}`。岗位清单示例：`{"schema":1,"id":"reviewer","label":"评审","version":"1.0.0"}`。清单的 version 是该层的环境版本，公共和岗位分别维护。内容没有就不用建目录。配置可按能力类型组织（Spec、Skill、MCP、Tool），不绑定具体业务平台。部署生成的项目内文件放到 `agentenv/` 和各客户端的项目配置路径，托管回执放在 `agentenv/.deployment-state/`。业务代码不在部署范围内。不要把状态目录当可任意删除的缓存。

```powershell
.\agentenv.exe list --root .
.\agentenv.exe plan --role reviewer --client codex --root . --json
.\agentenv.exe apply --role reviewer --client codex --root . --plan-id <ID>
.\agentenv.exe install --yes --role reviewer --client codex --root .
.\agentenv.exe doctor --root . --json
```

多客户端与可选能力可重复传入相应参数；`--no-optional` 表示不选择可选技能，不会强行删已有文件。默认保留冲突；需要覆盖时在确认前查看差异，在 `apply` 逐项传 `--override <相对路径>`。计划摘要覆盖源内容和目标快照，变化后须重新预览。退出码：0 成功，1 失败，2 部分部署（保留或跳过冲突）。`--source` 可指定另一个可信本地环境包，或使用已登录的 SMB 共享；图形版使用 Windows 登录窗口。工具不会保存凭据，也不会写回环境源。图形向导的差异预览通过内置 CLI 获取。

## 源码与构建

- `src/AgentEnv.Core`：环境识别、配置计划、冲突保护、覆盖前备份、事务写入、客户端适配。无 WPF 引用。
- `src/AgentEnv.Cli`：参数和 JSON 协议，执行部署核心。机器接口使用 `protocolVersion: 1`。
- `src/AgentEnv.Gui`：WPF 界面，预览、应用、体检通过内置 CLI 进程调用；只读的页面元数据复用 Core。
- tests/smoke.ps1：从发布后的 CLI 和单文件 GUI 验证端到端流程，不修改真实工作目录。
- tests/AgentEnv.Core.Tests：无需测试框架，直接运行 dotnet run --project tests/AgentEnv.Core.Tests -c Release。验证普通回滚、外部并发修改、单文件被锁后的持续回滚。

Core 内部按职责组织：EnvironmentCatalog 负责发现环境和读取能力，DeploymentPlanning 负责生成变更计划，DeploymentTransaction 负责预校验、提交和回滚；CLI 和 GUI 的协议不变。GUI 在后台校验来源并缓存岗位能力，切换岗位直接使用缓存；最终部署仍交由 CLI 重新检查。

部署报错时，回滚只尝试还原仍与本次写入一致的文件。外部改动保留；遇到单文件恢复失败会继续处理其余文件，并报告原始错误和需手工处理的路径。该机制不承诺进程被强杀或断电后的自动恢复。

构建需要 Windows x64 与 .NET 10 SDK。运行 `powershell -ExecutionPolicy RemoteSigned -File .\build.ps1`。构建生成自包含单文件 EXE，不需要运行时安装；两个 EXE 都可独立使用。默认固定 10.0.15 运行时补丁，构建机器可用 `-RuntimeVersion` 更改。首次构建需能访问微软运行时包源；构建依赖不会变为用户安装依赖。 构建成功后只清理本次的临时发布目录；若失败，保留目录供排查。

## 环境模板

examples/agentenv/ 下的 env-common/ 和 env-template/ 是纯占位模板，涵盖 Spec、必装 Skill、可选 Skill、MCP、Tool 和规则文件。把它们复制到目标项目的 `agentenv/` 中，保留 `env-common`，把 `env-template` 改名为 `env-<岗位>`，并同步修改岗位清单。请替换或删除示例后再分发；安装会注册 mcp/ 下的占位项，但不会启动或连接 MCP。

### 可选 Tool / MCP 与 prompt

公共层和岗位层均支持 optional-skills/、optional-tools/、optional-mcp/；可选 Tool/MCP 必须有 tool.json/mcp.json，同类 ID 不能与必装项或另一层重名。CLI 分别用 --skill、--tool、--mcp，多项可重复；用 --no-optional 清空，或按组用 --no-optional-skills、--no-optional-tools、--no-optional-mcp。未显式指定时沿用同岗位已记录的选择。可选工具只同步文件，不运行；可选 MCP 只配置所选客户端，不启动或连接。取消选中时，手工修改或非托管的内容按冲突保护规则保留。

必装 MCP 与 Tool 分别从 mcp/<id>/mcp.json 和 tools/<id>/tool.json 发现，不在 env.json 重复登记。旧包请把规则、上下文和配置模板迁到 prompt/，配置模板统一叫 config.yaml，工具说明放进各自的 tool.json。

examples/agentenv/ 是标准示例，两个模板的 MCP 示例都没有真实服务。
