# env-template

复制为 `env-<岗位>` 后修改 `env.json` 的 `id`、`label` 与 `version`。不要沿用 `template` 作为实际岗位 ID。

包含 Spec、必装 Skill、可选 Skill、MCP 和 Tool 的占位文件，以及岗位规则模板。安装器会注册 mcp/ 下的必装项，但不会启动或连接。目录里的示例是不可用的占位符，分发前请替换或删除。项目工具只有说明，没有命令或脚本。正式分发前替换或删除不需要的示例。

- prompt/：岗位提示、规则和通用配置的源模板。
- optional-tools/、optional-mcp/：选择后才同步或注册；示例没有可用命令或服务。
