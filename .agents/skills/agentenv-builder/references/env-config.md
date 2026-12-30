# AgentEnv v0.1.3 / schema 1 配置手册

配方是独立示例，不把占位地址、脚本或凭据原样投产。仅在需要时添加目录。模板被安装器读取的规则与行业建议分开记录。

| 位置 | 文件 |
| --- | --- |
| agentenv/env-common 与 env-岗位 | env.json，每层独立版本 |
| 每层 prompt | agents.common.md / agents.role.md、可选 config.yaml、岗位 context.txt |
| 每层 specs/ID | spec.md；部署至项目根下的 agentenv/specs/ID/spec.md；不支持 optional-specs |
| 每层 skills/ID 或 optional-skills/ID | SKILL.md；可选 skill.json、局部 resources |
| 每层 mcp/ID 或 optional-mcp/ID | mcp.json、本地服务入口和资源（如需） |
| 每层 tools/ID 或 optional-tools/ID | tool.json、CLI 文件和 README，可选 setup、依赖、探针 |
| env-common | installer.json、installer-logo.png（只改页眉，非 EXE 图标） |
| 仅项目本地 agentenv/agent-adapters/ID 或根 agent-adapters/ID | adapter.json，可选 icon.png；两处二选一 |

同种能力 ID 不得在公共、当前岗位、必装和可选中重复。环境 ID 1–64 字符，以小写字母/数字开头，可含小写字母、数字、连字符和下划线；Skill 名另遵守 [Agent Skills](https://agentskills.io/specification)。版本三段数字，不降级。env.json 不写能力数组。

<!-- fixture: agentenv/env-common/env.json -->
~~~json
{"schema":1,"id":"common","label":"公共环境","version":"1.0.0"}
~~~
<!-- fixture: agentenv/env-client/env.json -->
~~~json
{"schema":1,"id":"client","label":"客户端开发","version":"1.0.0"}
~~~
<!-- fixture: agentenv/env-common/installer.json -->
~~~json
{"title":"项目 AI 环境","roleHint.client":"部署客户端开发所需能力","domainDescription":"当前展示 {role} 的岗位能力。"}
~~~
文案可选键：title、roleTitle/roleDescription、clientTitle/clientDescription、commonTitle/commonDescription、domainTitle/domainDescription、optionalTitle/optionalDescription、roleHint.<岗位ID>；值为 1–320 字符字符串。规则文件样例见 [authoring.md](authoring.md)。

<!-- fixture: agentenv/env-common/prompt/config.yaml -->
~~~yaml
context: |
  资源目录契约见 agentenv/specs/catalog/spec.md。
~~~
<!-- fixture: agentenv/env-client/prompt/context.txt -->
~~~text
只调整本次需求涉及的资源入口。
~~~
config.yaml 公共优先，缺失才用岗位模板。岗位 context.txt 追加到 context，已有 context 用单一 YAML 块。不需要 OpenSpec。

## MCP：本地与在线

<!-- fixture: agentenv/env-client/mcp/catalog-local/mcp.json -->
~~~json
{"title":"项目资源查询","description":"通过本地 MCP 只读查询。","transport":"stdio","command":"node","args":["${capabilityRoot}/server.mjs"],"requiredEnv":[],"expectedTools":["list_project_assets"],"dependencies":[{"name":"Node.js","version":">=22.0.0","action":"require","detector":"node"}]}
~~~
command/args 可用 ${capabilityRoot} 和 ${projectRoot}。server.mjs 必须是实际实现 MCP 的上游或适配器，此处不伪造服务。requiredEnv 和 expectedTools 分别声明所需环境变量名及健康检查要验证的工具名，不赋予权限。

<!-- fixture: agentenv/env-client/optional-mcp/catalog-http/mcp.json -->
~~~json
{"title":"共享资源查询","description":"替换成批准的服务地址。","transport":"streamable-http","url":"https://mcp.example.invalid/mcp","bearerTokenEnv":"CATALOG_MCP_TOKEN","expectedTools":["list_project_assets"]}
~~~
在线也可写 http，不能混 command/args。地址不能带用户名、查询参数、片段；Bearer 必须 HTTPS，字段填变量名而不是 token。不把客户端原生 headers/env/mcpServers 塞进注册清单；按目标客户端预览支持范围。

## Tool、依赖、探针、初始化

<!-- fixture: agentenv/env-common/tools/catalog-cli/tool.json -->
~~~json
{"title":"目录检查说明","description":"调用已批准的项目 CLI。","entry":"README.md","dependencies":[{"name":"Git","action":"manual","detail":"通过组织允许的方式准备"}]}
~~~
entry 可省；写包内真实相对入口。payloadDirectories 可明确纳入包中真实的相对 bin/dist 目录；只用获准再分发的产物。不要携带 node_modules、runtime、虚拟环境或缓存。

<!-- fixture: agentenv/env-client/skills/check-catalog/skill.json -->
~~~json
{"dependencies":[{"name":"Python","version":">=3.10","action":"require","detector":"python"}]}
~~~
dependencies 用于 tool.json、mcp.json 或 skill.json；name/action 必填，version（精确版本或简单最低版）、detail、targetVersion 可选。require 不装，manual 手动，install / install-if-missing 只用于有 setup 的 Tool。无 detector 不宣称预检得出版本。

| detector | 附加字段 |
| --- | --- |
| node / npm / python | 读本机安装元数据，不需要文件字段 |
| json | installedVersionFile 指项目根相对的 JSON，读取 version；可选 installedPathPointer；可用 registrationFile + registrationKey 一起核对注册 |
| npm-lock | installedVersionFile 指项目根相对的 package-lock.json，核对实际依赖 |
| python-metadata | installedPathPointer 必填，installedVersionFile 填 distribution 名而非路径，读取活动槽的 dist-info/METADATA |

installedPathPointer 指向保存单层槽名的文本文件，不是能指向任意位置的路径。只读证据指向部署目标，不能把来源和目标混淆。

<!-- fixture: agentenv/env-client/optional-tools/catalog-probe/tool.json -->
~~~json
{"title":"登记检查","dependencies":[{"name":"登记文件","action":"require","probe":{"runner":"python","entry":"checks/catalog.py","timeoutMs":2000}}]}
~~~
probe 仅 Tool：python/.py 或 node/.cjs，入口在工具自己的 checks/，超时 250–8000 ms，默认 5000。显式批准后在项目根运行；stdout 一份 JSON，status 为 installed/missing/unknown；仅 installed 可提供 version，可加 detail。不是默认预检，不决定安装，不在远端源执行。

<!-- fixture: agentenv/env-client/optional-tools/catalog-ps/tool.json -->
~~~json
{"title":"PowerShell 项目初始化","dependencies":[{"name":"资源索引","action":"install"}],"setup":{"kind":"powershell","script":"setup.ps1","arguments":[],"writes":["agentenv/workspace/catalog.json"],"description":"生成项目本地索引。"}}
~~~
#### 技能导出

Python 工具可在 setup 中声明 `"exportsSkills": true`（部署器 0.1.12 起）。脚本只把资源写入环境变量 `AGENTENV_SKILLS_OUTPUT` 指向的临时目录，布局为 `<技能 ID>/SKILL.md` 及配套文件。脚本成功后部署器按所选客户端的 skillsDir 去重分发，保留同名目录。writes 只声明工具自身写入，不枚举客户端路径。不要读取部署回执。GUI 自动初始化仍需 install 或 install-if-missing 依赖。


<!-- fixture: agentenv/env-client/optional-tools/export-demo/tool.json -->
~~~json
{"title":"导出项目技能","dependencies":[{"name":"技能资源","action":"install"}],"setup":{"kind":"python","script":"setup.py","arguments":[],"writes":["agentenv/tools/export-demo/bin"],"exportsSkills":true}}
~~~

<!-- fixture: agentenv/env-client/optional-tools/export-demo/setup.py -->
~~~python
import os
from pathlib import Path

output = Path(os.environ["AGENTENV_SKILLS_OUTPUT"])
cache = Path(__file__).parent / "bin"
cache.mkdir(exist_ok=True)
entry = cache / "SKILL.md"
entry.write_text("---\nname: export-demo\ndescription: 核对环境版本\n---\n读取公共层 env.json 并报告版本。", encoding="utf-8")
skill = output / "export-demo"
skill.mkdir()
(skill / "SKILL.md").write_bytes(entry.read_bytes())
~~~

#### 普通 Python 初始化

<!-- fixture: agentenv/env-client/optional-tools/catalog-py/tool.json -->
~~~json
{"title":"Python 项目初始化","dependencies":[{"name":"Python","version":">=3.10","action":"require","detector":"python"},{"name":"检查器资源","action":"install"}],"setup":{"kind":"python","script":"setup.py","arguments":[],"writes":["agentenv/workspace/catalog.json"],"requiresFiles":["agentenv/config.yaml"],"description":"利用已安装 Python 生成索引。"}}
~~~
Python setup 可选 runtime 对象，字段为 version、url、sha256。仅在允许自动装时填写真实且已验证的 Python 3.10+ 三段版本、以 /python-版本-amd64.exe 结尾的 HTTPS 地址与 64 位十六进制 SHA256；不带凭据、查询或片段。省略就用本机 Python + pip。

<!-- fixture: agentenv/env-client/optional-tools/catalog-npm/tool.json -->
~~~json
{
  "title":"npm 项目初始化",
  "dependencies":[{"name":"Node.js","version":">=22.20.0","action":"require","detector":"node"},{"name":"项目 npm 依赖","version":"1.0.0","action":"install-if-missing","detector":"npm-lock","installedVersionFile":"agentenv/tools/catalog-npm/package-lock.json"}],
  "setup":{"kind":"npm","script":"package-lock.json","arguments":[],"writes":["agentenv/tools/catalog-npm/node_modules"],"registry":"https://registry.npmjs.org","verifyScript":"cli.js","description":"按锁文件安装依赖并验证 CLI 版本。"}
}
~~~
需要包内相配的 package.json、package-lock.json、verifyScript，验证脚本的 --version 只输出安装包的版本。npm 使用已有 Node/npm，不代装；锁定依赖、忽略依赖生命周期脚本，镜像和锁文件 resolved 都需审查。setup 的 script 是包内路径；arguments 与非空 writes 必填，writes/requiresFiles 是项目根相对路径，可另加 label、description、followUp。writes 不是沙箱。只在可信本地包执行，不隐藏全局改动或提权。

## 本地客户端适配与远端部署

<!-- fixture: agentenv/agent-adapters/example-agent/adapter.json -->
~~~json
{"schema":1,"id":"example-agent","label":"示例客户端","skillsDir":".example-agent/skills","mcpPath":".example-agent/mcp.json","mcpFormat":"json-stdio","rulesPath":".example-agent/AGENTS.md","alternateMcpPath":".example-agent/mcp.jsonc"}
~~~
先验证客户端确实读对应路径。格式：json-stdio、json-http、open-code-json、open-code-v2-json、codex-toml。TOML 用 config.toml，无 alternateMcpPath；只装 Skill 时同时省略所有 MCP 字段。rulesPath 可省，支持命名空间中的 AGENTS.md/CLAUDE.md/GEMINI.md/RULES.md。ID 与目录一致，最长 48，不能覆盖内置 ID/目标路径；不写 codec/order/preferred，不指向全局或业务目录。真实子 Agent 配置不等于本地适配器；没有通用 agents/ 部署约定，按目标客户端文档另行处理。

本地和远端都可用「含 env-common 的目录」或「含 agentenv 的项目目录」作为来源，不能同时出现平铺和嵌套两套。共享需完整 UNC 路径（服务器/共享名/子目录），目标始终是本地项目。远端包不注册 setup、不运行自定义探针、不加载随包 adapter.json。不要分发项目生成的 specs、tools、workspace、config.yaml 或部署回执。

~~~powershell
agentenv list --root .
agentenv plan --root . --role client --client codex --no-optional --json
agentenv plan --root . --role client --client codex --mcp catalog-http --tool catalog-ps --json
agentenv plan --root . --source X:\review\agentenv --role client --client codex --no-optional --json
~~~
