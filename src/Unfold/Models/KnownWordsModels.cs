using System;

namespace Unfold.Models;

public sealed record KnownWordEntry(
    string NormalizedTerm,
    string DisplayTerm,
    string Topic,
    DateTimeOffset MarkedKnownAtUtc
);

public sealed record CachedDefinitionEntry(
    string CacheKey,
    UnfoldDefinition Definition,
    DateTimeOffset SavedAtUtc
);
