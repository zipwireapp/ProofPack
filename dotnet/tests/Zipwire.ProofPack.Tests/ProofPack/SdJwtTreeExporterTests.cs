#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Evoq.Blockchain;
using Evoq.Blockchain.Merkle;

namespace Zipwire.ProofPack.Tests;

/// <summary>
/// Exporting an attested Merkle exchange document as an SD-JWT. Each data leaf becomes a disclosure that rebuilds to the leaf's
/// exact bytes; a visible <c>proofpack</c> claim mirrors the exchange document with a redacted tree. A leaf that cannot be
/// exported (private, not exactly one compact JSON property, reserved or repeated name, no salt) is refused by default, and kept
/// as a hash-only leaf when the caller opts in.
/// </summary>
[TestClass]
public class SdJwtTreeExporterTests
{
    private const string JsonContentType = "application/json; charset=utf-8";

    private static MerkleTree NewTree() => new(MerkleTreeVersionStrings.V3_0);

    private static MerkleTree CleanTree()
    {
        var tree = NewTree();
        tree.AddJsonLeaves(new Dictionary<string, object?> { ["name"] = "Sam Example", ["dateOfBirth"] = "1990-01-01", ["nationality"] = "GB" });
        tree.RecomputeSha256Root();

        return tree;
    }

    private static void AddRawLeaf(MerkleTree tree, string data, string contentType = JsonContentType) =>
        tree.AddLeaf(Hex.FromBytes(Encoding.UTF8.GetBytes(data)), contentType);

    private static AttestedMerkleExchangeDoc DocumentOf(MerkleTree tree)
    {
        var schema = new EasSchema("0x" + new string('a', 64), "PrivateData");
        var eas = new EasAttestation("base-sepolia", "0x" + new string('b', 64), "0x" + new string('1', 40), "0x" + new string('2', 40), schema);

        return new AttestedMerkleExchangeDoc(tree, new MerklePayloadAttestation(eas), new DateTime(2026, 11, 25, 12, 0, 0, DateTimeKind.Utc), "nonce-1")
        {
            IssuedTo = new Dictionary<string, string> { ["name"] = "Riley" },
        };
    }

    private static string[] DataLeafHashes(MerkleTree tree) => tree.Leaves.Where(l => !l.IsMetadata && !l.IsPrivate).Select(l => l.Hash.ToString().ToLowerInvariant()).ToArray();

    private static IEnumerable<string> ProofPackLeafHashes(SdJwtPayload payload) =>
        payload.Claims["proofpack"]!["merkleTree"]!["leaves"]!.AsArray().Select(leaf => leaf!["hash"]!.GetValue<string>().ToLowerInvariant());

    private static async Task<(SdJwt Issued, ES256JwsVerifier Verifier)> IssueAsync(SdJwtPayload payload)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var p = key.ExportParameters(false);
        var verifier = ES256JwsVerifier.FromJwk(Base64UrlEncoder.Encoder.Encode(p.Q.X!), Base64UrlEncoder.Encoder.Encode(p.Q.Y!));

        return (await new SdJwtIssuer(new ES256JwsSigner(key)).IssueAsync(payload, "proofpack+sd-jwt"), verifier);
    }

    private static string FixtureFolder(string name)
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);

        while (directory != null)
        {
            var candidate = Path.Combine(directory.FullName, "test-apps/shared/test-data", name);

            if (Directory.Exists(candidate))
            {
                return candidate;
            }

            directory = directory.Parent;
        }

        throw new DirectoryNotFoundException($"Unable to find test-apps/shared/test-data/{name}.");
    }

    //

    [TestMethod]
    public void UnexportableLeafPolicy__when_the_default_value_is_used__then_it_is_refuse()
    {
        Assert.AreEqual(UnexportableLeafPolicy.Refuse, default(UnexportableLeafPolicy), "Nothing must be left out silently unless the caller opts in.");
    }

    [TestMethod]
    public void Export__when_every_data_leaf_is_exportable__then_there_is_one_disclosure_per_data_leaf_and_none_is_reported()
    {
        var export = SdJwtTreeExporter.Export(DocumentOf(CleanTree()));

        Assert.AreEqual(3, export.Payload.Disclosures.Count, "name, dateOfBirth and nationality; the header leaf is not a claim.");
        Assert.AreEqual(0, export.UnexportableLeaves.Count, "Nothing was left out, and the header leaf is not reported either.");
        CollectionAssert.AreEquivalent(new[] { "name", "dateOfBirth", "nationality" }, export.Payload.Disclosures.Select(d => d.ClaimName!).ToArray(), "One claim per leaf, named for its property.");
    }

    [TestMethod]
    public void Export__when_called__then_every_disclosure_rebuilds_its_leaf_exactly_and_the_hash_is_in_the_proofpack_claim()
    {
        var tree = CleanTree();

        var export = SdJwtTreeExporter.Export(DocumentOf(tree));

        var hashesInClaim = ProofPackLeafHashes(export.Payload).ToHashSet();

        foreach (var disclosure in export.Payload.Disclosures)
        {
            var received = SdJwtDisclosure.Parse(disclosure.Encoded);
            var rebuilt = MerkleLeafJsonParts.Rebuild(received.RawClaimName!, received.RawValue);
            var hash = Convert.ToHexString(SHA256.HashData(rebuilt.Concat(Base64UrlEncoder.Encoder.DecodeBytes(received.Salt)).ToArray())).ToLowerInvariant();

            Assert.IsTrue(hashesInClaim.Contains("0x" + hash), $"{received.ClaimName}: SHA-256(rebuilt data || salt) must be one of the leaf hashes in the proofpack claim.");
            Assert.IsTrue(DataLeafHashes(tree).Contains("0x" + hash), $"{received.ClaimName}: and it must be the original leaf's own hash.");
        }
    }

    [TestMethod]
    public void Export__when_called__then_the_disclosure_salt_is_the_leafs_own_salt()
    {
        var tree = CleanTree();

        var export = SdJwtTreeExporter.Export(DocumentOf(tree));

        var leafSalts = tree.Leaves.Where(l => !l.IsMetadata).Select(l => Convert.ToHexString(l.Salt.ToByteArray())).ToHashSet();

        foreach (var disclosure in export.Payload.Disclosures)
        {
            Assert.IsTrue(leafSalts.Contains(Convert.ToHexString(Base64UrlEncoder.Encoder.DecodeBytes(disclosure.Salt))), $"{disclosure.ClaimName}: base64url of the leaf's 16 salt bytes.");
        }
    }

    [TestMethod]
    public void Export__when_called__then_sd_holds_each_disclosures_digest_and_sd_alg_is_sha_256()
    {
        // Random salts mean three digests come out already sorted one time in six; twelve exports make a lucky pass a one in two billion chance
        for (var attempt = 0; attempt < 12; attempt++)
        {
            var export = SdJwtTreeExporter.Export(DocumentOf(CleanTree()));

            var digests = export.Payload.Claims["_sd"]!.AsArray().Select(n => n!.GetValue<string>()).ToArray();

            CollectionAssert.AreEquivalent(export.Payload.Disclosures.Select(d => d.ComputeDigest()).ToArray(), digests, "Every disclosure's digest, and nothing else.");
            CollectionAssert.AreEqual(digests.OrderBy(d => d, StringComparer.Ordinal).ToArray(), digests, $"Export {attempt}: sorted, so the order says nothing about the tree's leaf order.");
            CollectionAssert.AreEqual(digests, export.Payload.Disclosures.Select(d => d.ComputeDigest()).ToArray(), $"Export {attempt}: disclosures are in the same order as the digests.");
            Assert.AreEqual("sha-256", export.Payload.Claims["_sd_alg"]!.GetValue<string>(), "The digest algorithm is named.");
        }
    }

    [TestMethod]
    public void Export__when_called__then_the_proofpack_claim_mirrors_the_exchange_document_with_hash_only_data_leaves()
    {
        var tree = CleanTree();

        var export = SdJwtTreeExporter.Export(DocumentOf(tree));
        var claim = export.Payload.Claims["proofpack"]!;
        var leaves = claim["merkleTree"]!["leaves"]!.AsArray();

        Assert.AreEqual(tree.Leaves.Count, leaves.Count, "Every leaf is listed, so the root can be recomputed.");
        Assert.IsTrue(leaves.Skip(1).All(l => l!.AsObject().ContainsKey("hash") && !l.AsObject().ContainsKey("data") && !l.AsObject().ContainsKey("salt")), "Data leaves show their hash and nothing else: no data and no salt.");
        Assert.AreEqual(tree.Root.ToString().ToLowerInvariant(), claim["merkleTree"]!["root"]!.GetValue<string>().ToLowerInvariant(), "The root is the original, unchanged.");
        Assert.AreEqual("base-sepolia", claim["attestation"]!["eas"]!["network"]!.GetValue<string>(), "The attestation locator is carried over as it is.");
        Assert.AreEqual("nonce-1", claim["nonce"]!.GetValue<string>(), "As are the document's own nonce.");
        Assert.AreEqual("Riley", claim["issuedTo"]!["name"]!.GetValue<string>(), "And issuedTo.");
        Assert.IsTrue(claim.AsObject().ContainsKey("timestamp"), "And timestamp.");
    }

    [TestMethod]
    public void Export__when_called__then_the_redacted_tree_in_the_proofpack_claim_still_verifies_its_root_with_the_existing_reader()
    {
        var export = SdJwtTreeExporter.Export(DocumentOf(CleanTree()));

        var redacted = MerkleTree.Parse(export.Payload.Claims["proofpack"]!["merkleTree"]!.ToJsonString());

        Assert.IsTrue(redacted.VerifySha256Root(), "The existing MerkleTree.Parse and root check read the hash-only tree as it is.");
    }

    [TestMethod]
    public void Export__when_called__then_the_original_document_and_its_tree_are_not_changed()
    {
        var tree = CleanTree();
        var document = DocumentOf(tree);
        var before = tree.ToJson();

        SdJwtTreeExporter.Export(document);

        Assert.AreEqual(before, tree.ToJson(), "The tree keeps its data; only the claim is redacted.");
        Assert.IsTrue(tree.Leaves.Where(l => !l.IsMetadata).All(l => !l.IsPrivate), "No leaf was made private in place.");
    }

    [TestMethod]
    public async Task Export__when_issued_and_every_disclosure_is_sent__then_the_verifier_gives_back_the_claims_and_the_proofpack_claim()
    {
        var export = SdJwtTreeExporter.Export(DocumentOf(CleanTree()), additionalClaims: new JsonObject { ["iss"] = "https://sam.example" });
        var (issued, verifier) = await IssueAsync(export.Payload);

        var result = await new SdJwtVerifier(verifier, "proofpack+sd-jwt").VerifyAsync(issued);

        Assert.IsTrue(result.IsValid, $"Message: {result.Message}");
        Assert.AreEqual("Sam Example", result.Claims!["name"]!.GetValue<string>(), "A revealed leaf is an ordinary claim.");
        Assert.AreEqual("GB", result.Claims["nationality"]!.GetValue<string>(), "All of them.");
        Assert.AreEqual("https://sam.example", result.Claims["iss"]!.GetValue<string>(), "The additional visible claim.");
        Assert.IsNotNull(result.Claims["proofpack"], "The proofpack claim is always visible.");
    }

    [TestMethod]
    public async Task Export__when_the_holder_reveals_one_claim__then_only_that_leaf_is_shown_and_proofpack_stays_visible()
    {
        var export = SdJwtTreeExporter.Export(DocumentOf(CleanTree()));
        var (issued, verifier) = await IssueAsync(export.Payload);

        var presentation = SdJwtPresenter.Present(issued, "name");
        var result = await new SdJwtVerifier(verifier, "proofpack+sd-jwt").VerifyAsync(presentation);

        Assert.IsTrue(result.IsValid, $"Message: {result.Message}");
        Assert.AreEqual("Sam Example", result.Claims!["name"]!.GetValue<string>(), "The chosen leaf.");
        Assert.IsFalse(result.Claims.ContainsKey("dateOfBirth"), "The others stay hidden.");
        Assert.IsTrue(result.Claims.ContainsKey("proofpack"), "The tree and attestation stay visible, so the one revealed leaf can be proven.");
    }

    [TestMethod]
    public void Export__when_the_leaves_hold_awkward_values_written_by_javascript__then_all_of_them_export_and_rebuild_exactly()
    {
        var tree = MerkleTree.Parse(File.ReadAllText(Path.Combine(FixtureFolder("merkle-leaf-values"), "js-tricky-values-tree.json")));

        var export = SdJwtTreeExporter.Export(DocumentOf(tree));

        Assert.AreEqual(20, export.Payload.Disclosures.Count, "Non-ASCII, emoji, escapes, numbers, nesting, null and empty values: all 20.");
        Assert.AreEqual(0, export.UnexportableLeaves.Count, "None of them is a strange leaf.");

        foreach (var disclosure in export.Payload.Disclosures)
        {
            var received = SdJwtDisclosure.Parse(disclosure.Encoded);
            var rebuilt = MerkleLeafJsonParts.Rebuild(received.RawClaimName!, received.RawValue);
            var hash = "0x" + Convert.ToHexString(SHA256.HashData(rebuilt.Concat(Base64UrlEncoder.Encoder.DecodeBytes(received.Salt)).ToArray())).ToLowerInvariant();

            Assert.IsTrue(DataLeafHashes(tree).Contains(hash), $"{received.ClaimName}: must rebuild to the leaf's hash.");
        }
    }

    [TestMethod]
    public void Export__when_additional_claims_use_a_reserved_name__then_it_is_refused()
    {
        foreach (var name in new[] { "_sd", "_sd_alg", "proofpack" })
        {
            Assert.ThrowsException<SdJwtException>(
                () => SdJwtTreeExporter.Export(DocumentOf(CleanTree()), additionalClaims: new JsonObject { [name] = "x" }), $"'{name}' is written by the exporter.");
        }
    }

    [TestMethod]
    public void Export__when_the_trees_root_does_not_match_its_leaves__then_it_is_refused_whatever_the_policy()
    {
        var tree = NewTree();
        tree.AddJsonLeaves(new Dictionary<string, object?> { ["name"] = "Sam Example" });

        // The root was never recomputed, so it does not match the leaves
        var exception = Assert.ThrowsException<SdJwtException>(() => SdJwtTreeExporter.Export(DocumentOf(tree), UnexportableLeafPolicy.KeepHashOnly), "A token that cannot prove its root is worthless.");

        StringAssert.Contains(exception.Message, "root", "The message should say why.");
    }

    //

    private static MerkleTree TreeWithOneStrangeLeaf(Action<MerkleTree> addStrangeLeaf)
    {
        var tree = NewTree();
        tree.AddJsonLeaves(new Dictionary<string, object?> { ["name"] = "Sam Example", ["nationality"] = "GB" });
        addStrangeLeaf(tree);
        tree.RecomputeSha256Root();

        return tree;
    }

    private static int IndexOfLeafWhere(MerkleTree tree, Func<MerkleLeaf, bool> match) => Enumerable.Range(0, tree.Leaves.Count).First(i => match(tree.Leaves[i]));

    public static IEnumerable<object[]> StrangeLeaves() => new[]
    {
        new object[] { "several properties", (Action<MerkleTree>)(t => AddRawLeaf(t, "{\"a\":1,\"b\":2}")), "one JSON property" },
        new object[] { "whitespace in the JSON", (Action<MerkleTree>)(t => AddRawLeaf(t, "{ \"a\": 1 }")), "one JSON property" },
        new object[] { "not JSON", (Action<MerkleTree>)(t => AddRawLeaf(t, "Sam Example", "text/plain")), "one JSON property" },
        new object[] { "not an object", (Action<MerkleTree>)(t => AddRawLeaf(t, "[1,2]")), "one JSON property" },
        new object[] { "a private leaf", (Action<MerkleTree>)(t => t.AddPrivateLeaf(Hex.FromBytes(RandomNumberGenerator.GetBytes(32)))), "private" },
        new object[] { "a reserved claim name", (Action<MerkleTree>)(t => AddRawLeaf(t, "{\"_sd\":1}")), "reserved" },
        new object[] { "the name proofpack", (Action<MerkleTree>)(t => AddRawLeaf(t, "{\"proofpack\":1}")), "reserved" },
        new object[] { "a repeated claim name", (Action<MerkleTree>)(t => AddRawLeaf(t, "{\"name\":\"Someone Else\"}")), "already" },

        // RFC 9901 §9.7: an issuer MUST NOT make the claims that decide a token's validity selectively disclosable
        new object[] { "a leaf named exp", (Action<MerkleTree>)(t => AddRawLeaf(t, "{\"exp\":1883000000}")), "validity" },
        new object[] { "a leaf named nbf", (Action<MerkleTree>)(t => AddRawLeaf(t, "{\"nbf\":1683000000}")), "validity" },
        new object[] { "a leaf named iss", (Action<MerkleTree>)(t => AddRawLeaf(t, "{\"iss\":\"https://sam.example\"}")), "validity" },
        new object[] { "a leaf named aud", (Action<MerkleTree>)(t => AddRawLeaf(t, "{\"aud\":\"https://riley.example\"}")), "validity" },
        new object[] { "a leaf named cnf", (Action<MerkleTree>)(t => AddRawLeaf(t, "{\"cnf\":{\"jwk\":{}}}")), "validity" },
    };

    [TestMethod]
    [DynamicData(nameof(StrangeLeaves), DynamicDataSourceType.Method)]
    public void Export__when_a_leaf_cannot_be_exported_and_the_policy_is_the_default__then_it_is_refused_and_the_message_names_the_leaf(string description, Action<MerkleTree> addStrangeLeaf, string reasonText)
    {
        var tree = TreeWithOneStrangeLeaf(addStrangeLeaf);
        var strangeIndex = tree.Leaves.Count - 1;

        var exception = Assert.ThrowsException<SdJwtException>(() => SdJwtTreeExporter.Export(DocumentOf(tree)), $"{description}: nothing is left out silently.");

        StringAssert.Contains(exception.Message, $"leaf {strangeIndex}", $"{description}: the message names the leaf.");
        StringAssert.Contains(exception.Message, reasonText, $"{description}: and says why.");
        StringAssert.Contains(exception.Message, nameof(UnexportableLeafPolicy.KeepHashOnly), $"{description}: and says how to opt in to keeping it hash-only.");
    }

    [TestMethod]
    [DynamicData(nameof(StrangeLeaves), DynamicDataSourceType.Method)]
    public void Export__when_a_leaf_cannot_be_exported_and_the_caller_opts_in__then_the_rest_is_exported_and_the_leaf_is_reported(string description, Action<MerkleTree> addStrangeLeaf, string reasonText)
    {
        var tree = TreeWithOneStrangeLeaf(addStrangeLeaf);
        var strangeIndex = tree.Leaves.Count - 1;

        var export = SdJwtTreeExporter.Export(DocumentOf(tree), UnexportableLeafPolicy.KeepHashOnly);

        Assert.AreEqual(2, export.Payload.Disclosures.Count, $"{description}: name and nationality are still exported.");
        Assert.AreEqual(1, export.UnexportableLeaves.Count, $"{description}: one leaf reported.");
        Assert.AreEqual(strangeIndex, export.UnexportableLeaves[0].LeafIndex, $"{description}: the right leaf.");
        StringAssert.Contains(export.UnexportableLeaves[0].Reason, reasonText, $"{description}: with its reason.");
    }

    [TestMethod]
    public void Export__when_a_leaf_is_kept_hash_only__then_its_hash_is_still_in_the_tree_and_the_root_still_verifies()
    {
        var tree = TreeWithOneStrangeLeaf(t => AddRawLeaf(t, "{\"a\":1,\"b\":2}"));
        var strangeHash = tree.Leaves[tree.Leaves.Count - 1].Hash.ToString().ToLowerInvariant();

        var export = SdJwtTreeExporter.Export(DocumentOf(tree), UnexportableLeafPolicy.KeepHashOnly);

        Assert.IsTrue(ProofPackLeafHashes(export.Payload).Contains(strangeHash), "The leaf's hash is listed, so the root can still be recomputed.");
        Assert.IsTrue(MerkleTree.Parse(export.Payload.Claims["proofpack"]!["merkleTree"]!.ToJsonString()).VerifySha256Root(), "And it does verify.");
        var strangeLeaf = export.Payload.Claims["proofpack"]!["merkleTree"]!["leaves"]!.AsArray().Last()!.AsObject();

        Assert.IsFalse(strangeLeaf.ContainsKey("data"), "Its data, which the token cannot disclose, is not in the token at all.");
        Assert.IsFalse(strangeLeaf.ContainsKey("salt"), "Nor is its salt.");
    }

    [TestMethod]
    public void Export__when_several_leaves_cannot_be_exported__then_the_refusal_names_all_of_them()
    {
        var tree = TreeWithOneStrangeLeaf(t => { AddRawLeaf(t, "{\"a\":1,\"b\":2}"); AddRawLeaf(t, "{ \"c\": 3 }"); });

        var exception = Assert.ThrowsException<SdJwtException>(() => SdJwtTreeExporter.Export(DocumentOf(tree)), "Both are problems.");

        StringAssert.Contains(exception.Message, $"leaf {tree.Leaves.Count - 2}", "The first is named.");
        StringAssert.Contains(exception.Message, $"leaf {tree.Leaves.Count - 1}", "And the second, so one fix pass is enough.");
    }

    [TestMethod]
    public async Task Export__when_a_leaf_is_kept_hash_only__then_the_token_still_verifies_and_the_exportable_claims_work()
    {
        var tree = TreeWithOneStrangeLeaf(t => AddRawLeaf(t, "{\"a\":1,\"b\":2}"));
        var export = SdJwtTreeExporter.Export(DocumentOf(tree), UnexportableLeafPolicy.KeepHashOnly);
        var (issued, verifier) = await IssueAsync(export.Payload);

        var result = await new SdJwtVerifier(verifier, "proofpack+sd-jwt").VerifyAsync(issued);

        Assert.IsTrue(result.IsValid, $"Message: {result.Message}");
        Assert.AreEqual("Sam Example", result.Claims!["name"]!.GetValue<string>(), "The exportable leaves are revealed as usual.");
        Assert.IsFalse(result.Claims.ContainsKey("a"), "The unexportable leaf never appears.");
    }

    [TestMethod]
    public void Export__when_no_leaf_can_be_exported_and_the_caller_opts_in__then_there_are_no_disclosures_but_the_token_is_still_made()
    {
        var tree = NewTree();
        tree.AddPrivateLeaf(Hex.FromBytes(RandomNumberGenerator.GetBytes(32)));
        tree.AddPrivateLeaf(Hex.FromBytes(RandomNumberGenerator.GetBytes(32)));
        tree.RecomputeSha256Root();

        var export = SdJwtTreeExporter.Export(DocumentOf(tree), UnexportableLeafPolicy.KeepHashOnly);

        Assert.AreEqual(0, export.Payload.Disclosures.Count, "Nothing to disclose.");
        Assert.IsFalse(export.Payload.Claims.ContainsKey("_sd"), "No digests, so no _sd.");
        Assert.AreEqual(2, export.UnexportableLeaves.Count, "Both private leaves are reported.");
        Assert.IsTrue(export.Payload.Claims.ContainsKey("proofpack"), "The proofpack claim is still there.");
    }

    [TestMethod]
    public void Export__when_a_leaf_has_no_salt__then_it_is_unexportable()
    {
        var tree = NewTree();
        tree.AddJsonLeaves(new Dictionary<string, object?> { ["name"] = "Sam Example" });
        tree.AddLeaf(MerkleLeaf.FromData(JsonContentType, Hex.FromBytes(Encoding.UTF8.GetBytes("{\"saltless\":1}")), Hex.Empty, MerkleTree.ComputeSha256Hash));
        tree.RecomputeSha256Root();

        var export = SdJwtTreeExporter.Export(DocumentOf(tree), UnexportableLeafPolicy.KeepHashOnly);

        Assert.AreEqual(1, export.UnexportableLeaves.Count, "A disclosure needs a non-empty salt.");
        StringAssert.Contains(export.UnexportableLeaves[0].Reason, "salt", "The reason says so.");
    }
}
