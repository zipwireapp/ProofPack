namespace Zipwire.ProofPack;

/// <summary>
/// What to do when a Merkle leaf cannot be exported as an SD-JWT disclosure: a leaf that is private, is not exactly one JSON
/// property written compactly, has a claim name that is reserved or already used, or has no salt (see
/// <see cref="MerkleLeafJsonParts"/>).
/// </summary>
public enum UnexportableLeafPolicy
{
    /// <summary>
    /// Refuse the whole export and say which leaves are the problem. This is the default: nothing is ever left out silently.
    /// </summary>
    Refuse = 0,

    /// <summary>
    /// Export every leaf that can be exported and keep each of the others as a hash-only leaf, so the tree's root still
    /// verifies but that leaf can never be revealed. The export result lists them.
    /// </summary>
    KeepHashOnly = 1,
}
