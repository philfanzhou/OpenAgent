namespace OpenAgent.Capabilities.Security;

public enum AgentAuthorizationMode
{
    AllowAll,
    Platform,
    Claims = Platform // Existing deployments use this configuration value.
}
