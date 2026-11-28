#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using Evoq.Blockchain.Merkle;

namespace Zipwire.ProofPack;

/// <summary>
/// Exports an attested Merkle exchange document as an SD-JWT: each data leaf becomes a disclosure, and a visible
/// <c>proofpack</c> claim carries the redacted tree and the attestation so a ProofPack-aware verifier can prove the revealed
/// claims belong to the attested tree.
/// </summary>
/// <remarks>
/// The tree, its leaf hashes and its root are not changed, so an existing attestation stays valid. Each disclosure carries its
/// leaf's name and value as the original raw JSON text and the leaf's own salt, so a verifier can rebuild the leaf byte for
/// byte and find its hash in the tree (see <see cref="MerkleLeafJsonParts"/>).
/// </remarks>
public static class SdJwtTreeExporter
{
    /// <summary>
    /// The name of the visible claim that carries the redacted tree and the attestation.
    /// </summary>
    public const string ProofPackClaimName = "proofpack";

    private const string SdClaimName = "_sd";
    private const string SdAlgClaimName = "_sd_alg";
    private const string ArrayElementKey = "...";

    private static readonly string[] ReservedClaimNames = { SdClaimName, SdAlgClaimName, ProofPackClaimName, ArrayElementKey };

    // RFC 9901 §9.7: claims that decide a token's authenticity or validity must not be selectively disclosable. A leaf with one of
    // these names is kept hash-only rather than concealed behind a disclosure, and the issuer can still add a visible one itself.
    private static readonly string[] ValidityCriticalClaimNames = { "iss", "aud", "exp", "nbf", "cnf" };

    /// <summary>
    /// Exports a document.
    /// </summary>
    /// <param name="document">The attested Merkle exchange document, with its tree's data.</param>
    /// <param name="policy">What to do with a leaf that cannot be exported; <see cref="UnexportableLeafPolicy.Refuse"/> by default.</param>
    /// <param name="additionalClaims">Visible claims to add, such as <c>iss</c>. They must not use <c>_sd</c>, <c>_sd_alg</c> or <c>proofpack</c>.</param>
    /// <returns>The payload, its disclosures, and any leaves kept as hash-only leaves.</returns>
    /// <exception cref="SdJwtException">The tree's root does not match its leaves, a leaf cannot be exported and the policy is
    /// <see cref="UnexportableLeafPolicy.Refuse"/>, or an additional claim uses a reserved name.</exception>
    public static SdJwtTreeExport Export(
        AttestedMerkleExchangeDoc document,
        UnexportableLeafPolicy policy = UnexportableLeafPolicy.Refuse,
        JsonObject? additionalClaims = null)
    {
        if (document == null)
        {
            throw new ArgumentNullException(nameof(document));
        }

        RequireUnreservedNames(additionalClaims);

        var tree = document.MerkleTree;

        if (!tree.VerifySha256Root())
        {
            throw new SdJwtException(
                "Unable to export the Merkle tree as an SD-JWT. Its root does not match its leaves (using SHA-256), so a token made from it could not prove anything.");
        }

        var usedNames = new HashSet<string>(additionalClaims?.Select(property => property.Key) ?? Array.Empty<string>(), StringComparer.Ordinal);
        var disclosures = new List<SdJwtDisclosure>();
        var unexportable = new List<UnexportableLeaf>();

        for (var index = 0; index < tree.Leaves.Count; index++)
        {
            var leaf = tree.Leaves[index];

            // The header leaf describes the tree; it is not a claim, and it stays in the redacted tree as it is
            if (leaf.IsMetadata)
            {
                continue;
            }

            var problem = TryExport(leaf, usedNames, out var disclosure);

            if (problem != null)
            {
                unexportable.Add(new UnexportableLeaf(index, problem));

                continue;
            }

            usedNames.Add(disclosure!.ClaimName!);
            disclosures.Add(disclosure);
        }

        if (unexportable.Count > 0 && policy == UnexportableLeafPolicy.Refuse)
        {
            throw new SdJwtException(RefusalMessage(unexportable));
        }

        return new SdJwtTreeExport(BuildPayload(document, additionalClaims, disclosures), unexportable);
    }

    //

    private static string? TryExport(MerkleLeaf leaf, HashSet<string> usedNames, out SdJwtDisclosure? disclosure)
    {
        disclosure = null;

        if (leaf.IsPrivate)
        {
            return "The leaf is private: its data is not in the tree, so there is nothing to disclose.";
        }

        if (!MerkleLeafJsonParts.TryRead(leaf, out var parts))
        {
            return "The leaf's data is not one JSON property written compactly, like {\"name\":value}, so it cannot be rebuilt byte for byte from a disclosure.";
        }

        var salt = leaf.Salt.ToByteArray();

        if (salt.Length == 0)
        {
            return "The leaf has no salt, and a disclosure needs one.";
        }

        try
        {
            disclosure = SdJwtDisclosure.CreateFromRaw(Base64UrlEncoder.Encoder.Encode(salt), parts!.RawName, parts.RawValue);
        }
        catch (Exception ex) when (ex is ArgumentException || ex is SdJwtException)
        {
            return $"The leaf cannot be written as a disclosure: {ex.Message}";
        }

        var name = disclosure.ClaimName!;

        if (ReservedClaimNames.Contains(name))
        {
            disclosure = null;

            return $"The claim name '{name}' is reserved by SD-JWT or by the exporter.";
        }

        if (ValidityCriticalClaimNames.Contains(name))
        {
            disclosure = null;

            return $"The claim name '{name}' is critical for checking a token's validity, so RFC 9901 §9.7 says it must not be selectively disclosable.";
        }

        if (usedNames.Contains(name))
        {
            disclosure = null;

            return $"The claim name '{name}' is already used by another leaf or claim, and two claims cannot share a name.";
        }

        return null;
    }

    private static string RefusalMessage(List<UnexportableLeaf> unexportable)
    {
        var list = string.Join("; ", unexportable.Select(leaf => $"leaf {leaf.LeafIndex}: {leaf.Reason}"));
        var noun = unexportable.Count == 1 ? "1 leaf cannot" : $"{unexportable.Count} leaves cannot";

        return $"Unable to export the Merkle tree as an SD-JWT. {noun} be exported as a disclosure ({list}). "
            + $"Fix the tree, or pass {nameof(UnexportableLeafPolicy)}.{nameof(UnexportableLeafPolicy.KeepHashOnly)} to export the rest and keep each such leaf as a hash-only leaf that can never be revealed.";
    }

    private static SdJwtPayload BuildPayload(AttestedMerkleExchangeDoc document, JsonObject? additionalClaims, List<SdJwtDisclosure> disclosures)
    {
        var claims = additionalClaims == null ? new JsonObject() : (JsonObject)JsonNode.Parse(additionalClaims.ToJsonString())!;

        // One predictable order for the whole token, which says nothing about the order of the tree's leaves
        var sorted = disclosures.OrderBy(disclosure => disclosure.ComputeDigest(), StringComparer.Ordinal).ToList();

        if (sorted.Count > 0)
        {
            claims[SdClaimName] = new JsonArray(sorted.Select(disclosure => (JsonNode?)JsonValue.Create(disclosure.ComputeDigest())).ToArray());
        }

        claims[SdAlgClaimName] = SdJwtHasher.Sha256;
        claims[ProofPackClaimName] = BuildProofPackClaim(document);

        return new SdJwtPayload(claims, sorted);
    }

    // The exchange document as it is written today, with every data leaf reduced to its hash. The header leaf stays visible.
    private static JsonNode BuildProofPackClaim(AttestedMerkleExchangeDoc document)
    {
        var redactedJson = document.MerkleTree.ToJson(MerkleTree.ComputeSha256Hash, leaf => !leaf.IsMetadata, new JsonSerializerOptions());

        var redacted = new AttestedMerkleExchangeDoc(MerkleTree.Parse(redactedJson), document.Attestation, document.Timestamp, document.Nonce)
        {
            IssuedTo = document.IssuedTo,
        };

        return JsonNode.Parse(JsonSerializer.Serialize(redacted, JwsSerializerOptions.GetDefault()))!;
    }

    private static void RequireUnreservedNames(JsonObject? additionalClaims)
    {
        if (additionalClaims == null)
        {
            return;
        }

        foreach (var name in new[] { SdClaimName, SdAlgClaimName, ProofPackClaimName })
        {
            if (additionalClaims.ContainsKey(name))
            {
                throw new SdJwtException($"Unable to export the Merkle tree as an SD-JWT. The additional claims contain '{name}', which the exporter writes itself.");
            }
        }
    }
}
