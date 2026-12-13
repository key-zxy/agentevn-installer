---
name: agentenv-builder
description: Build or update a project-scoped AgentEnv pack from user requirements or an existing repository. Use for “帮我搭 agentenv”、按岗位整理团队 AI 能力、把既有规则、Skill、MCP 或工具迁入 AgentEnv。构建环境源并预览，不自动部署到客户端。
---

# AgentEnv Builder

把需求或现有项目整理成可分发的 `<project>/agentenv/env-common` 和 `env-<role>`，而不是安装软件或改业务代码。交付的是环境源、迁移说明和验证结果。

## 1. 找到目标并选择做法

- 确认目标项目根目录。**从需求新建**时，从用户指定的岗位、客户端、能力开始；未指定的部分优先做最小可用包。不要为了凑目录虚构工具、MCP 服务或技术栈。
- **从存量项目迁移**时，先只读盘点项目级规则（如 `AGENTS.md` 和客户端规则）、岗位文档、已有 `agentenv/env-*`、项目 Skill、MCP 配置、工具说明和实际入口。不要扫描用户主目录的全局客户端配置，也不要把环境回执或部署产物当源文件。
- 为候选内容判断归属：**公共层**只放所有岗位需要的；**岗位层**放岗位专属内容；有额外依赖、并非人人需要或适用性未确认的能力放**可选区**，或者暂不纳入。记录每项来源和迁移理由。规则有冲突时，不要擅自选一方。
- 能判断的先做。只有目标项目不明、迁移涉及无法确认能否分发的内容、或现有环境有无法安全合并的改动时，才询问对应问题。未解决的条目单独列出，不阻断其他可安全完成的条目。

## 2. 只写环境源

| 内容 | 按层放置 |
| --- | --- |
| 环境清单 | `env-common/env.json` 或 `env-<role>/env.json` |
| 公共 / 岗位规则 | `env-common/prompt/agents.common.md` / `env-<role>/prompt/agents.role.md` |
| 规范 | `specs/<id>/spec.md` |
| 必装 / 可选 Skill | `skills/<id>/SKILL.md` / `optional-skills/<id>/SKILL.md` |
| 必装 / 可选 MCP | `mcp/<id>/mcp.json` / `optional-mcp/<id>/mcp.json` |
| 必装 / 可选 Tool | `tools/<id>/tool.json` / `optional-tools/<id>/tool.json` |
| 项目配置 / 岗位补充 | `prompt/config.yaml` / 岗位内的 `prompt/context.txt` |

- 每份 `env.json` 写 `schema: 1`、`id`、`label`、`version` 四个字段。公共 ID 固定 `common`；岗位 ID 建议与 `env-` 后缀一致。ID 为最多 64 个小写字母、数字、`-` 或 `_`，以字母或数字开头。版本为三段数字，公共和各岗位各自维护。更新已有包时保留稳定 ID，不降级；需要升版时只升改动的层，并说明选定版本。不要把能力列表写回清单。
- 同一能力类型在公共和所选岗位、必装和可选之间不能重名；独立岗位可以各自维护未共享的能力。不要搬运 `templates/`、`config.base.yaml` 或旧清单的 MCP/Tool 数组。项目已有 AgentEnv 环境时增量合并，保留无关的内容和用户本地改动。空能力目录不必创建。
- Skill 保留合法的 `name` / `description` 和必要的局部资源；Tool 描述用 `tool.json` 的 `title`、`description`、可选的相对 `entry`。只携带可分发的必要文件，绝不运行工具或待迁移脚本。拆出旧规则中的部署托管区块，避免把相同规则再导入一遍。
- MCP 描述用受支持的 `transport`：本地 `"stdio"` 配 `command` 和 `args`；在线 `"http"` 配 `url`。只使用已知且获准分享的地址；凭据只引用环境变量名（如 `bearerTokenEnv`，需 HTTPS），绝不复制 token、密码、浏览器会话、`.env`、私钥或个人机器路径。旧配置若用客户端专属认证、无法映射的参数、硬编码私密地址，不要无声删字段或发起连接；留作人工迁移。打包的 stdio 资源可引用 `${capabilityRoot}`，项目相对基准可用 `${projectRoot}`；确认目标客户端能够支持。
- 如果确实需要 `config.yaml`，公共模板优先，缺失才用岗位模板；岗位 `context.txt` 追加到 `context`，已有字段时用 `context: |` 块格式。不依赖 OpenSpec 或其他工作流框架。
- 默认只写 `agentenv/env-*/` 下的环境源；不删除原文件，不修改客户端配置或项目规则，不碰 `agentenv/.deployment-state/` 与本地生成目录。构建不等于部署，也不等于授权提交、上传或对外分发。生成到与存量环境不同的位置时，先说明目标路径。

## 3. 验证并交付

1. 核对清单、目录和入口：ID/版本合法，必装/可选无重复，声明的入口存在，不含凭据或用户专属路径。要求支持多个客户端时，分别预览，不把一种客户端的成功当作全部成功。
2. 如果有可信的 AgentEnv CLI，在目标项目根目录运行 `agentenv list --root .`，以及 `agentenv plan --root . --role <role-id> --client <client-id> --no-optional --json`。为每个涉及岗位检查必装计划；需要验可选时，再用实际的 `--skill`、`--tool`、`--mcp` ID 预览。路径不在同一项目时，可用 `--source <环境源>` 指定来源。只预览，不执行 `apply` / `install`。没有 CLI 时做结构校验并说明未跑预览，不自行联网安装。
3. 汇报已建岗位、公共/岗位/可选的归属、版本、未迁移项及原因，以及可复制的预览命令。已有用户要求部署时，将部署作为单独一步，仍以预览的实际写入路径和冲突说明为准。
