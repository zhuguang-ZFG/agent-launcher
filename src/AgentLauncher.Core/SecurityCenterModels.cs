namespace AgentLauncher.Core;

public sealed record DefenderStatus(string RunningMode, bool? ServiceEnabled, bool? AntivirusEnabled,
    bool? RealTimeProtectionEnabled, string SignatureVersion, string SignatureUpdatedAt);
public sealed record SecurityProductInfo(string Name, int ProductState);
public sealed record FirewallProfileInfo(string Name, string Enabled, string InboundAction, string OutboundAction);
public sealed record SecurityDetectionInfo(string DetectionId, string ThreatId, string DetectedAt,
    string Status, bool? ActionSucceeded, string[] Resources);
public sealed record SecurityFirewallRule(string Name, string DisplayName, string Program,
    string Direction, string Action, string Profile, string Enabled);
public sealed record SecurityCenterSnapshot(DateTimeOffset ObservedAt, DefenderStatus? Defender,
    FirewallProfileInfo[] FirewallProfiles, SecurityProductInfo[] Products,
    SecurityDetectionInfo[] Detections, SecurityFirewallRule[] ManagedRules, string[] Errors);

public enum SecurityScanKind { Quick, Custom }
public enum SecurityScanOutcome { Completed, NeedsAttention, FinishedAfterCancelRequest }
public sealed record SecurityScanRecord(Guid Id, SecurityScanKind Kind, string Target,
    DateTimeOffset StartedAt, DateTimeOffset FinishedAt, int ExitCode, SecurityScanOutcome Outcome,
    string Output, string Summary);

public enum SecurityFirewallChange { EnableProfile, AddApplicationRule, RemoveApplicationRule }
public sealed record SecurityFirewallPlan(Guid Id, DateTimeOffset CreatedAt, SecurityFirewallChange Change,
    string TargetName, string ExpectedStateJson, SecurityFirewallRule? Rule, string Summary);
public sealed record SecurityFirewallReceipt(SecurityFirewallPlan Plan, DateTimeOffset At, string Phase,
    string? ResultStateJson, string Message);
