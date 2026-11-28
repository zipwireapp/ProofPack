#nullable enable
using System.Collections.Generic;

namespace Zipwire.ProofPack;

/// <summary>
/// A Merkle leaf that could not be exported as an SD-JWT disclosure, and why.
/// </summary>
public sealed class UnexportableLeaf
{
    /// <summary>
    /// Creates a record of an unexportable leaf.
    /// </summary>
    /// <param name="leafIndex">The leaf's position in the tree, counting the header leaf as 0.</param>
    /// <param name="reason">Why the leaf cannot be exported.</param>
    public UnexportableLeaf(int leafIndex, string reason)
    {
        this.LeafIndex = leafIndex;
        this.Reason = reason;
    }

    /// <summary>
    /// The leaf's position in the tree, counting the header leaf as 0.
    /// </summary>
    public int LeafIndex { get; }

    /// <summary>
    /// Why the leaf cannot be exported.
    /// </summary>
    public string Reason { get; }
}

/// <summary>
/// The result of exporting an attested Merkle exchange document as an SD-JWT payload.
/// </summary>
public sealed class SdJwtTreeExport
{
    /// <summary>
    /// Creates an export result.
    /// </summary>
    /// <param name="payload">The payload and its disclosures, ready for <see cref="SdJwtIssuer"/>.</param>
    /// <param name="unexportableLeaves">The leaves that were kept as hash-only leaves.</param>
    public SdJwtTreeExport(SdJwtPayload payload, IReadOnlyList<UnexportableLeaf> unexportableLeaves)
    {
        this.Payload = payload;
        this.UnexportableLeaves = unexportableLeaves;
    }

    /// <summary>
    /// The payload and its disclosures, ready for <see cref="SdJwtIssuer"/>.
    /// </summary>
    public SdJwtPayload Payload { get; }

    /// <summary>
    /// The leaves that were kept as hash-only leaves: present in the tree so its root verifies, but never revealable. Empty
    /// when every data leaf was exported.
    /// </summary>
    public IReadOnlyList<UnexportableLeaf> UnexportableLeaves { get; }
}
