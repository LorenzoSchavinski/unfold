using System;
using System.Collections.Generic;

namespace Unfold.Models;

public sealed record DeepChatContext(
    string Term,
    string Topic,
    string InitialSummary,
    string SurroundingContext,
    string SourceAppTitle,
    string FollowUpPrompt,
    string OutputLanguage);

public sealed record DeepChatTurn(
    bool IsUser,
    string Text);

public sealed record DeepChatReplyResult(
    string ReplyText,
    string ProviderName,
    string ModelUsed,
    string EffortUsed,
    string SpeedTierUsed,
    long ProviderMs,
    TokenUsage? Usage);

public sealed record SavedChatThread(
    string ChatKey,
    DeepChatContext Context,
    IReadOnlyList<DeepChatTurn> Turns,
    DateTimeOffset UpdatedAtUtc);
