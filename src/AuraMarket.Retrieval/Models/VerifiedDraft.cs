namespace AuraMarket.Retrieval.Models;

/// <summary>
/// Sentence that survived deterministic citation and coverage verification.
/// </summary>
public sealed record VerifiedSentence(string Text, IReadOnlyList<int> CitationRefs);

/// <summary>
/// Citation whose ref maps to a guarded active chunk and whose normalized excerpt appears verbatim in that chunk.
/// </summary>
public sealed record VerifiedCitation(int Ref, RetrievedChunk Chunk, string Excerpt);

/// <summary>
/// Output of <see cref="Verification.CitationVerifier"/> after deterministic citation and sentence-coverage filtering.
/// </summary>
public sealed record VerifiedDraft(
    IReadOnlyList<VerifiedSentence> Sentences,
    IReadOnlyList<VerifiedCitation> Citations);
