# 安装器开发与构建

如果你只是搭自己团队的环境包，不需要读本页，也不用编译，见 [使用指南](../README.md)。

## 源码结构

- `src/AgentEnv.Core/`：环境包发现、计划生成、部署事务、冲突保护和客户端适配，不依赖 WPF。内部按 `EnvironmentCatalog`、`DeploymentPlanning`、`DeploymentTransaction` 分工。
- `src/AgentEnv.Cli/`：命令行入口与 JSON 响应（`protocolVersion: 1`），调用 Core。
- `src/AgentEnv.Gui/`：Windows WPF 向导，在后台校验来源并缓存岗位能力；预览、部署和体检交给内置 CLI。
- `examples/agentenv/`：标准占位环境包，不依赖公司项目。
- `tests/`：用合成项目验证故障回滚及 CLI、GUI 入口。

## 本地构建和测试

构建机需要 Windows x64 和 .NET 10 SDK。首次构建需要下载微软运行时包；用户运行发布后的 EXE 不需要安装 SDK 或运行时。

```powershell
.\build.ps1
dotnet run --project tests/AgentEnv.Core.Tests -c Release
.\tests\smoke.ps1 -Binaries .\dist\win-x64
```

工件位于 `dist/win-x64/`。`agentenv.exe` 是自包含 CLI；`agentenv-installer.exe` 内置同一次构建的 CLI，可以单独分发。`-Dotnet` 可指定 SDK 路径；`-RuntimeVersion` 可覆盖默认的运行时补丁版本。构建成功后只清本次临时发布目录，失败则保留以便排查。

部署失败时，回滚只尝试还原仍与本次写入一致的文件；外部修改保留，单项恢复失败不会阻止其余项，错误会列出需人工处理的路径。当前不承诺断电或进程被强杀后的自动恢复。
