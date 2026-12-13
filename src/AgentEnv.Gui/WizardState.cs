namespace AgentEnv;

internal enum Step { Role, Client, Common, Domain, Optional, Review, Result }

internal sealed class WizardState
{
    internal Step Step { get; set; }
    internal RoleDefinition? Role { get; set; }
    internal bool IsBusy { get; set; }
}
