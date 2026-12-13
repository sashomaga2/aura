namespace AuraMarket.Retrieval.Models;

/// <summary>
/// Unverified citation reference emitted by an <see cref="Abstractions.IChatProvider"/>.
/// </summary>
public sealed record DraftCitation(int Ref, string Excerpt);

/// <summary>
/// Unverified answer draft and candidate citations emitted by an <see cref="Abstractions.IChatProvider"/>.
/// </summary>
public sealed record ChatDraft(string Answer, IReadOnlyList<DraftCitation> Citations);
