namespace AgentLauncher.Core;

public sealed record RedactionOptions(bool RedactApiKeys = true, bool RedactBearerTokens = true, bool RedactPrivatePaths = true, bool RedactEmailsAndPhones = true)
{
    public RedactionOptions() : this(true, true, true, true) { }
}

public sealed record RedactionResult(string RedactedText, int ReplacementCount, IReadOnlyList<string> MatchedCategories);
