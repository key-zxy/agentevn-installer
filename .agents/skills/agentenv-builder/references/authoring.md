# Skill / MCP / CLI / Spec / AGENTS 的标准写法

以下用同一项「项目资源目录检查」演示五种分工。并不是每项能力都要同时有五件。AgentEnv 的字段限制和安装行为见 [配置模板](env-config.md)。

## Skill：供 Agent 复用的一项操作

依据 [Agent Skills 规范](https://agentskills.io/specification)：目录名与 name 一致；description 说清触发场景和边界。步骤、失败处理、交付写主文件；大段资料放 references，按需读。可执行辅助脚本需要验证。不要写万能触发词、整本手册、口令或自授权限。

<!-- fixture: agentenv/env-client/skills/check-catalog/SKILL.md -->
~~~markdown
---
name: check-catalog
description: 核对 Git 项目资源是否已纳入版本控制。用于资源登记或打包前只读复核；不修改项目。
---
# 核对资源登记

1. 确认工作副本使用 Git，明确要检查的项目相对目录。不是 Git 就指出不适用。
2. 在项目根运行 git ls-files -- assets/，将结果与用户提供的清单比较。
3. 输出待复核的相对路径、原因和建议。无法读取就报错，不把空输出当作通过。
4. 不移动、暂存、提交或上传文件。
~~~

## MCP：可发现的窄接口

参考 [官方工具规范](https://modelcontextprotocol.io/specification/2025-11-25/server/tools)，用官方 SDK 和目标客户端实测协议版本，不把草案特性视为已经兼容。每个工具一个动作，Schema 明确输入、输出和约束。下面是服务端工具契约，不是 AgentEnv mcp.json：

~~~json
{
  "name":"list_project_assets","description":"只读返回指定目录中已跟踪的项目资产。",
  "inputSchema":{"type":"object","properties":{"directory":{"type":"string","minLength":1,"maxLength":160}},"required":["directory"],"additionalProperties":false},
  "outputSchema":{"type":"object","properties":{"paths":{"type":"array","items":{"type":"string"}}},"required":["paths"],"additionalProperties":false},
  "annotations":{"readOnlyHint":true}
}
~~~
实现必须在服务端验证项目边界、授权、输出上限及输入错误；stdio 日志去 stderr，远端校验认证。验收正常、缺参、越界、无权限和客户端发现。禁止万能 shell、明文凭据、误把注解当权限、把结果内容当指令。

## CLI：兼顾人用与程序调用

参照 [CLI Guidelines](https://clig.dev/)：默认复用可验证的 Git 命令 git ls-files -- assets/。只有确需统一协议才封装成 catalog list --root . --directory assets --json。实现 --help/--version 和非交互调用；stdout 只出 JSON（例如 {"paths":["assets/icon.png"]}），错误走 stderr，非零退出码明确。写入要独立 preview/apply，使用同一范围，失败可重试。禁止让脚本解析 TTY 表格、吞错、无限输出、隐式确认或把读命令做成写命令。Tool 目录只分发已授权入口。

## Spec：测试能证明的行为

借鉴 [OpenSpec 写作指南](https://github.com/Fission-AI/OpenSpec/blob/main/docs/writing-specs.md) 的需求和场景，写行为不写实现细节；AgentEnv 分发 Markdown，不要求 OpenSpec。禁止「更好、更快」无指标要求、只重复需求的场景、把上线/写入藏在规范里。

<!-- fixture: agentenv/env-common/specs/catalog/spec.md -->
~~~markdown
# 项目资源检查

## 目的
在不修改项目的前提下，核对资源登记。

## 需求
### Requirement: 只读列出已跟踪资源
检查必须只返回指定目录下被版本控制跟踪的项目相对路径。

#### Scenario: 包含跟踪和未跟踪资源
- GIVEN assets 下有已跟踪的 icon.png 与未跟踪的 draft.png
- WHEN 查询 assets
- THEN 只返回 assets/icon.png，两个文件保持原样

#### Scenario: 目录超出项目根
- GIVEN 查询目标在项目根外
- WHEN 请求资源清单
- THEN 操作被拒绝，外部目录不被读取
~~~

## AGENTS：长期、可核验的本地约定

参考 [AGENTS.md](https://agents.md/)，写项目事实、架构边界、已确认的执行和验收命令、禁改区。公共源放公共层，岗位只补差异；不复制已托管标记、部门未确认的习惯或已有 Skill 全文，不让文档冒充对外操作授权。

<!-- fixture: agentenv/env-common/prompt/agents.common.md -->
~~~markdown
## 项目通用规则

### 项目规范（Spec）

- 以下路径均相对项目根目录。已部署的规范在 [agentenv/specs/](agentenv/specs/)，每个模块的入口是 agentenv/specs/<id>/spec.md。Spec 记录应保持的行为、约束和验收场景，不是执行脚本。
- 设计、实现、修复或评审模块前，先按模块定位并读相关 Spec，再用其验收场景核对方案、代码或测试。资源检查模块必读 [资源检查规范](agentenv/specs/catalog/spec.md)。只读相关条目，不扫全库。
- 有明确引用但文件缺失时，说明缺失路径，检查是否部署了正确岗位，不要把缺失当作没有约束。需求和现有规范不一致时指出差异，不要为了让实现通过而悄悄改规范。
- 未经明确要求，不移动素材或提交版本库；验证用 Git 项目中的 git ls-files -- assets/。命令不适用时说明原因。
~~~

<!-- fixture: agentenv/env-client/prompt/agents.role.md -->
~~~markdown
## 客户端开发补充

- 资源调用层和扫描实现保持分离，不在 UI 层直接遍历文件。
- 交付前列出改动、验证过的场景和仍未验证的路径。
~~~

公共规则说明入口和读取时机；岗位规则只追加「模块／任务 → 必读 Spec」映射，确认这些文件确实随该岗位部署。链接和路径统一从项目根解释，不从客户端规则文件所在的子目录解释。禁止把日常引用写成 env-common/specs、env-岗位/specs 或旧的 openspec/specs；它们不是部署后入口。
