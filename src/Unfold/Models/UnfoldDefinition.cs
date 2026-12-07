using System.Collections.Generic;

namespace Unfold.Models;

public sealed record UnfoldDefinition(
    string Term,
    string Topic,
    string Summary,
    IReadOnlyList<string> RelatedTerms,
    string? QuickExample,
    string? OfficialDocsLabel,
    string? OfficialDocsUrl,
    string? FollowUpPrompt,
    string ProviderUsed,
    bool FromCache = false,
    bool NeedsWebSearch = false,
    bool UsedWebSearch = false,
    bool FoundWebInfo = false
);
