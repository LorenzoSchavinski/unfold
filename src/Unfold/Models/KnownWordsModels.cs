using System;
using System.Collections.Generic;

namespace Unfold.Models;

public sealed record KnownWordEntry(
    string NormalizedTerm,
    string DisplayTerm,
    string Topic,
    DateTimeOffset MarkedKnownAtUtc
);

public sealed record ContextAnchor(string TitleHash, string Before, string After);

public sealed record CachedDefinitionEntry(
    string CacheKey,
    UnfoldDefinition Definition,
    DateTimeOffset SavedAtUtc,
    IReadOnlyList<string>? ContextKeys = null,
    ContextAnchor? ContextAnchor = null
);
