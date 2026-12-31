using System;
using System.Collections.Generic;

namespace AgentEnv;

// Protocol v1. The GUI only gets complete byte bodies for conflicts it can display.
internal sealed record WireChange(string Path, string Action, bool Conflict);
internal sealed record WirePreview(
    string Root, string PlanId, WireChange[] Changes, FileEdit[]? ConflictDetails,
    OnlineRegistration[] OnlineMcp, ManualIssue[] Manual, string[] Recoveries, McpOverride[] McpOverrides, ToolSetupPlan[] ToolSetups, InventoryItem[]? Inventory = null, CapabilityChange[]? CapabilityChanges = null, SkillDeploySummary? SkillSummary = null);
internal sealed record WireApply(string PlanId, bool Partial, string[] Kept, ManualIssue[] Manual, string[] Log, SkillDeploySummary? SkillSummary = null);
internal sealed record WireFailure(int ProtocolVersion, string Error);