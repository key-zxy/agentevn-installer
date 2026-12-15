# 项目通用规则

## 先查项目规范（Spec）

- 所有路径相对项目根。已部署规范位于 agentenv/specs/，每个模块的入口是 agentenv/specs/<id>/spec.md。它记录预期行为、限制和验收场景。
- 设计、实现、修复或评审前，先读任务对应的 Spec，再用验收场景核对结果。公共能力示例：agentenv/specs/common-spec-example/spec.md。无需遍历无关规范。
- 找不到明确引用的文件时，报告缺失路径并核对部署的岗位；不要自行假设约束或静默改写规范。
