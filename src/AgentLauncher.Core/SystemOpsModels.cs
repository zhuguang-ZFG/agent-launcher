namespace AgentLauncher.Core;

public sealed record HostMappingEntry(
    string IpAddress,
    string Hostname,
    string Comment = "");
