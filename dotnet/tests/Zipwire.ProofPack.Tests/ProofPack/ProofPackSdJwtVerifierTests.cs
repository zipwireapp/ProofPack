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
/// The ProofPack-aware check: a token exported from a Merkle tree must pass the checks <see cref="AttestedMerkleExchangeReader"/>
/// makes (nonce, age, root, attestation, then the signature, resolved from the attester), and every revealed claim must be a leaf of
/// the tree in the <c>proofpack</c> claim. Claims the tree proves are reported apart from claims the signer merely asserts.
/// </summary>
[TestClass]
public class ProofPackSdJwtVerifierTests
{
    private const string Attester = "0xabcdef0123456789abcdef0123456789abcdef01";

    // The reader's own messages, pinned as literals so the two routes keep using the same words
    private const string InvalidNonce = "Attested Merkle exchange has an invalid nonce";
    private const string TooOld = "Attested Merkle exchange is too old";
    private const string InvalidRootHash = "Attested Merkle exchange has an invalid root hash";
    private const string InvalidAttestationPrefix = "Attested Merkle exchange has an invalid attestation: ";
    private static readonly DateTime DocumentTime = new(2026, 11, 25, 12, 0, 0, DateTimeKind.Utc);
    private static readonly DateTimeOffset Now = new(DocumentTime.AddHours(1));

    private sealed class Scene
    {
        public ECDsa IssuerKey = null!;
        public ES256JwsVerifier IssuerVerifier = null!;
        public List<ISet<string>> AttestersSeen = new();
        public int AttestationCalls;
        public int NonceCalls;
    }

    private static Scene NewScene()
    {
        var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var p = key.ExportParameters(false);

        return new Scene
        {
            IssuerKey = key,
            IssuerVerifier = ES256JwsVerifier.FromJwk(Base64UrlEncoder.Encoder.Encode(p.Q.X!), Base64UrlEncoder.Encoder.Encode(p.Q.Y!)),
        };
    }

    private static MerkleTree CleanTree()
    {
        var tree = new MerkleTree(MerkleTreeVersionStrings.V3_0);
        tree.AddJsonLeaves(new Dictionary<string, object?> { ["name"] = "Sam Example", ["dateOfBirth"] = "1990-01-01", ["nationality"] = "GB" });
        tree.RecomputeSha256Root();

        return tree;
    }

    private static AttestedMerkleExchangeDoc DocumentOf(MerkleTree tree, string? nonce = "nonce-1", DateTime? timestamp = null)
    {
        var schema = new EasSchema("0x" + new string('a', 64), "PrivateData");
        var eas = new EasAttestation("base-sepolia", "0x" + new string('b', 64), "0x" + new string('1', 40), "0x" + new string('2', 40), schema);

        return new AttestedMerkleExchangeDoc(tree, new MerklePayloadAttestation(eas), timestamp ?? DocumentTime, nonce)
        {
            IssuedTo = new Dictionary<string, string> { ["name"] = "Riley" },
        };
    }

    private static AttestedMerkleExchangeVerificationContext ContextFor(
        Scene scene,
        TimeSpan? maxAge = null,
        Func<string, Task<bool>>? hasValidNonce = null,
        Func<AttestedMerkleExchangeDoc, Task<AttestationResult>>? verifyAttestation = null,
        Func<string, ISet<string>, IJwsVerifier?>? resolve = null)
    {
        return new AttestedMerkleExchangeVerificationContext(
            maxAge ?? TimeSpan.FromDays(1),
            resolve ?? ((algorithm, attesters) => { scene.AttestersSeen.Add(attesters); return scene.IssuerVerifier; }),
            JwsSignatureRequirement.AtLeastOne,
            hasValidNonce ?? (nonce => { scene.NonceCalls++; return Task.FromResult(true); }),
            verifyAttestation ?? (doc => { scene.AttestationCalls++; return Task.FromResult(AttestationResult.Success("ok", Attester, "uid-1")); }));
    }

    private static ProofPackSdJwtVerifier VerifierFor(Scene scene, AttestedMerkleExchangeVerificationContext? context = null, string? expectedType = ProofPackSdJwtVerifier.DefaultType) =>
        new(context ?? ContextFor(scene), expectedType, clock: () => Now);

    private static async Task<SdJwt> IssueAsync(Scene scene, SdJwtPayload payload, string type = ProofPackSdJwtVerifier.DefaultType) =>
        await new SdJwtIssuer(new ES256JwsSigner(scene.IssuerKey)).IssueAsync(payload, type);

    private static async Task<SdJwt> ExportedAsync(Scene scene, UnexportableLeafPolicy policy = UnexportableLeafPolicy.Refuse, MerkleTree? tree = null, string? nonce = "nonce-1")
    {
        var export = SdJwtTreeExporter.Export(DocumentOf(tree ?? CleanTree(), nonce), policy, new JsonObject { ["iss"] = "https://sam.example" });

        return await IssueAsync(scene, export.Payload);
    }

    private static SdJwtPayload Replace(SdJwtPayload payload, SdJwtDisclosure original, SdJwtDisclosure replacement)
    {
        var digests = payload.Claims["_sd"]!.AsArray();
        var index = digests.ToList().FindIndex(node => node!.GetValue<string>() == original.ComputeDigest());

        digests[index] = replacement.ComputeDigest();

        return new SdJwtPayload(payload.Claims, payload.Disclosures.Select(d => d == original ? replacement : d).ToList());
    }

    //

    [TestMethod]
    public async Task VerifyAsync__when_the_token_is_exported_from_an_attested_tree__then_it_is_valid_and_the_leaves_are_proven_claims()
    {
        var scene = NewScene();

        var result = await VerifierFor(scene).VerifyAsync(await ExportedAsync(scene));

        Assert.IsTrue(result.IsValid, $"Message: {result.Message}");
        Assert.AreEqual("OK", result.Message, "Same word as the reader.");
        Assert.AreEqual("Sam Example", result.ProvenClaims!["name"]!.GetValue<string>(), "A revealed leaf is a proven claim.");
        Assert.AreEqual("GB", result.ProvenClaims["nationality"]!.GetValue<string>(), "All of them.");
        Assert.AreEqual(3, result.ProvenClaims.Count, "Exactly the three leaves.");
    }

    [TestMethod]
    public async Task VerifyAsync__when_a_claim_is_visible_but_not_from_the_tree__then_it_is_an_other_claim_and_never_a_proven_one()
    {
        var scene = NewScene();

        var result = await VerifierFor(scene).VerifyAsync(await ExportedAsync(scene));

        Assert.AreEqual("https://sam.example", result.OtherClaims!["iss"]!.GetValue<string>(), "iss is asserted by the signer.");
        Assert.IsFalse(result.ProvenClaims!.ContainsKey("iss"), "It is not backed by the tree, so it must not be listed as proven.");
        Assert.IsFalse(result.OtherClaims.ContainsKey("name"), "And a proven claim is not listed as merely asserted.");
        Assert.IsFalse(result.OtherClaims.ContainsKey("proofpack"), "The proofpack claim is the proof, not a claim to report.");
        Assert.IsFalse(result.OtherClaims.ContainsKey("_sd_alg"), "Nor is the SD-JWT plumbing.");
    }

    [TestMethod]
    public async Task VerifyAsync__when_the_holder_reveals_one_claim__then_only_that_one_is_proven()
    {
        var scene = NewScene();
        var presentation = SdJwtPresenter.Present(await ExportedAsync(scene), "name");

        var result = await VerifierFor(scene).VerifyAsync(presentation);

        Assert.IsTrue(result.IsValid, $"Message: {result.Message}");
        CollectionAssert.AreEqual(new[] { "name" }, result.ProvenClaims!.Select(p => p.Key).ToArray(), "One leaf revealed, one proven claim; the others stay hidden.");
    }

    [TestMethod]
    public async Task VerifyAsync__when_valid__then_the_result_carries_the_document_with_its_nonce_and_issued_to()
    {
        var scene = NewScene();

        var result = await VerifierFor(scene).VerifyAsync(await ExportedAsync(scene));

        Assert.AreEqual("nonce-1", result.Document!.Nonce, "Exposed, as the reader exposes it.");
        Assert.AreEqual("Riley", result.Document.IssuedTo!["name"], "issuedTo is exposed, not enforced (the reader does not enforce it either).");
        Assert.AreEqual("base-sepolia", result.Document.Attestation.Eas!.Network, "And the attestation locator.");
    }

    [TestMethod]
    public async Task VerifyAsync__when_the_attestation_result_has_human_verification__then_it_is_passed_on()
    {
        var scene = NewScene();
        var context = ContextFor(scene, verifyAttestation: _ => Task.FromResult(AttestationResult.Success("ok", Attester, "uid-1", new HumanVerificationInfo(true, Attester, "0xschema"))));

        var result = await VerifierFor(scene, context).VerifyAsync(await ExportedAsync(scene));

        Assert.IsTrue(result.IsValid, $"Message: {result.Message}");
        Assert.AreEqual(true, result.HumanRootVerified, "Passed on as the reader passes it on.");
        Assert.IsNotNull(result.HumanVerification, "With its details.");
    }

    //

    [TestMethod]
    public async Task VerifyAsync__when_the_nonce_is_not_valid__then_it_is_rejected_with_the_readers_message()
    {
        var scene = NewScene();
        var context = ContextFor(scene, hasValidNonce: _ => Task.FromResult(false));

        var result = await VerifierFor(scene, context).VerifyAsync(await ExportedAsync(scene));

        Assert.IsFalse(result.IsValid, "A replayed proof must be rejected, as the reader rejects it.");
        Assert.AreEqual(InvalidNonce, result.Message, "The same words, so callers handle both routes alike.");
    }

    [TestMethod]
    public async Task VerifyAsync__when_the_document_has_no_nonce__then_the_nonce_check_is_not_made()
    {
        var scene = NewScene();

        var result = await VerifierFor(scene).VerifyAsync(await ExportedAsync(scene, nonce: null));

        Assert.IsTrue(result.IsValid, $"Message: {result.Message}");
        Assert.AreEqual(0, scene.NonceCalls, "As in the reader: a nonce is only checked when the document has one.");
    }

    [TestMethod]
    public async Task VerifyAsync__when_the_document_is_older_than_the_maximum_age__then_it_is_rejected_as_too_old()
    {
        var scene = NewScene();
        var context = ContextFor(scene, maxAge: TimeSpan.FromMinutes(30));

        // Now is one hour after the document's timestamp
        var result = await VerifierFor(scene, context).VerifyAsync(await ExportedAsync(scene));

        Assert.IsFalse(result.IsValid, "An hour-old document with a 30 minute limit.");
        Assert.AreEqual(TooOld, result.Message, "The reader's own words.");
    }

    [TestMethod]
    public async Task VerifyAsync__when_the_tree_root_is_wrong__then_it_is_rejected_with_the_readers_message()
    {
        var scene = NewScene();
        var export = SdJwtTreeExporter.Export(DocumentOf(CleanTree()));
        export.Payload.Claims["proofpack"]!["merkleTree"]!["root"] = "0x" + new string('0', 64);

        var result = await VerifierFor(scene).VerifyAsync(await IssueAsync(scene, export.Payload));

        Assert.IsFalse(result.IsValid, "The leaf hashes do not give this root.");
        Assert.AreEqual(InvalidRootHash, result.Message, "The reader's own words.");
    }

    [TestMethod]
    public async Task VerifyAsync__when_the_attestation_is_not_valid__then_it_is_rejected_with_the_readers_prefix_and_the_signature_is_never_resolved()
    {
        var scene = NewScene();
        var context = ContextFor(scene, verifyAttestation: _ => Task.FromResult(AttestationResult.Failure("no such attestation", "NOT_FOUND", "uid-1")));

        var result = await VerifierFor(scene, context).VerifyAsync(await ExportedAsync(scene));

        Assert.IsFalse(result.IsValid, "An attestation that is not valid.");
        StringAssert.StartsWith(result.Message, InvalidAttestationPrefix, "The reader's prefix.");
        StringAssert.Contains(result.Message, "no such attestation", "And the reason.");
        Assert.AreEqual(0, scene.AttestersSeen.Count, "The attestation is verified FIRST: the signature verifier is resolved from the attester, so it must not be asked for before that.");
    }

    [TestMethod]
    public async Task VerifyAsync__when_the_attestation_is_valid__then_the_signature_verifier_is_resolved_from_the_attester_and_the_algorithm()
    {
        var scene = NewScene();
        var seen = new List<(string Algorithm, ISet<string> Attesters)>();
        var context = ContextFor(scene, resolve: (algorithm, attesters) => { seen.Add((algorithm, attesters)); return scene.IssuerVerifier; });

        var result = await VerifierFor(scene, context).VerifyAsync(await ExportedAsync(scene));

        Assert.IsTrue(result.IsValid, $"Message: {result.Message}");
        Assert.AreEqual(1, seen.Count, "Asked once.");
        Assert.AreEqual("ES256", seen[0].Algorithm, "For the token's own algorithm.");
        CollectionAssert.AreEquivalent(new[] { Attester }, seen[0].Attesters.ToArray(), "With the address from the attestation: the token must be signed by the attester.");
    }

    [TestMethod]
    public async Task VerifyAsync__when_no_verifier_is_found_for_the_algorithm__then_it_is_rejected()
    {
        var scene = NewScene();
        var context = ContextFor(scene, resolve: (algorithm, attesters) => null);

        var result = await VerifierFor(scene, context).VerifyAsync(await ExportedAsync(scene));

        Assert.IsFalse(result.IsValid, "Nothing can check the signature, so nothing can be trusted.");
        StringAssert.Contains(result.Message, "ES256", "The message names the algorithm.");
    }

    [TestMethod]
    public async Task VerifyAsync__when_the_token_is_signed_by_someone_other_than_the_attester__then_it_is_rejected()
    {
        var scene = NewScene();
        var someoneElse = NewScene();
        var context = ContextFor(scene, resolve: (algorithm, attesters) => someoneElse.IssuerVerifier);

        var result = await VerifierFor(scene, context).VerifyAsync(await ExportedAsync(scene));

        Assert.IsFalse(result.IsValid, "The signature does not verify with the attester's key.");
        StringAssert.Contains(result.Message, "signature", "It must fail on the signature.");
    }

    //

    [TestMethod]
    public async Task VerifyAsync__when_a_disclosure_has_a_forged_value__then_it_is_rejected_because_its_leaf_is_not_in_the_tree()
    {
        // A genuine, correctly signed SD-JWT whose value was changed: only the tree can show it is not the original
        var scene = NewScene();
        var export = SdJwtTreeExporter.Export(DocumentOf(CleanTree()));
        var original = export.Payload.Disclosures.Single(d => d.ClaimName == "name");
        var forged = SdJwtDisclosure.CreateFromRaw(original.Salt, original.RawClaimName!, "\"Forged Name\"");

        var result = await VerifierFor(scene).VerifyAsync(await IssueAsync(scene, Replace(export.Payload, original, forged)));

        Assert.IsFalse(result.IsValid, "The standard SD-JWT checks pass; the tree check must not.");
        StringAssert.Contains(result.Message, "name", "The message names the claim.");
        StringAssert.Contains(result.Message, "not a leaf", "And says why.");
    }

    [TestMethod]
    public async Task VerifyAsync__when_a_disclosure_has_a_genuine_value_under_a_different_salt__then_it_is_rejected()
    {
        var scene = NewScene();
        var export = SdJwtTreeExporter.Export(DocumentOf(CleanTree()));
        var original = export.Payload.Disclosures.Single(d => d.ClaimName == "name");
        var resalted = SdJwtDisclosure.CreateFromRaw(Base64UrlEncoder.Encoder.Encode(RandomNumberGenerator.GetBytes(16)), original.RawClaimName!, original.RawValue);

        var result = await VerifierFor(scene).VerifyAsync(await IssueAsync(scene, Replace(export.Payload, original, resalted)));

        Assert.IsFalse(result.IsValid, "The same fact with another salt hashes to a different leaf hash, which is not in the tree.");
    }

    [TestMethod]
    public async Task VerifyAsync__when_a_genuine_extra_disclosure_was_added_that_is_not_a_leaf__then_it_is_rejected()
    {
        var scene = NewScene();
        var export = SdJwtTreeExporter.Export(DocumentOf(CleanTree()));
        var extra = SdJwtDisclosure.CreateFromRaw(Base64UrlEncoder.Encoder.Encode(RandomNumberGenerator.GetBytes(16)), "\"salary\"", "1000000");
        export.Payload.Claims["_sd"]!.AsArray().Add(extra.ComputeDigest());
        var payload = new SdJwtPayload(export.Payload.Claims, export.Payload.Disclosures.Append(extra).ToList());

        var result = await VerifierFor(scene).VerifyAsync(await IssueAsync(scene, payload));

        Assert.IsFalse(result.IsValid, "An issuer-added claim must not pass as something the tree proves.");
        StringAssert.Contains(result.Message, "salary", "The message names it.");
    }

    [TestMethod]
    public async Task VerifyAsync__when_an_array_element_disclosure_was_added__then_it_is_rejected_because_no_leaf_is_an_array_element()
    {
        var scene = NewScene();
        var export = SdJwtTreeExporter.Export(DocumentOf(CleanTree()));
        var element = SdJwtDisclosure.CreateArrayElement(Base64UrlEncoder.Encoder.Encode(RandomNumberGenerator.GetBytes(16)), "extra");
        export.Payload.Claims["items"] = new JsonArray(new JsonObject { ["..."] = element.ComputeDigest() });
        var payload = new SdJwtPayload(export.Payload.Claims, export.Payload.Disclosures.Append(element).ToList());

        var result = await VerifierFor(scene).VerifyAsync(await IssueAsync(scene, payload));

        Assert.IsFalse(result.IsValid, "The standard SD-JWT checks pass: the placeholder is reached by a genuine disclosure.");
        StringAssert.Contains(result.Message, "array element", "But the tree check names why it cannot be a leaf.");
    }

    [TestMethod]
    public async Task VerifyAsync__when_the_proofpack_claim_is_missing__then_it_is_rejected()
    {
        var scene = NewScene();
        var export = SdJwtTreeExporter.Export(DocumentOf(CleanTree()));
        export.Payload.Claims.Remove("proofpack");

        var result = await VerifierFor(scene).VerifyAsync(await IssueAsync(scene, export.Payload));

        Assert.IsFalse(result.IsValid, "Without the tree there is nothing to prove the claims against.");
        StringAssert.Contains(result.Message, "proofpack", "The message names the claim.");
    }

    [TestMethod]
    public async Task VerifyAsync__when_the_token_is_not_a_valid_sd_jwt__then_it_is_rejected_without_an_exception()
    {
        var scene = NewScene();

        var result = await VerifierFor(scene).VerifyAsync("not-an-sd-jwt");

        Assert.IsFalse(result.IsValid, "Untrusted input never throws out of verification.");
        Assert.IsNull(result.ProvenClaims, "And no claims are offered.");
    }

    [TestMethod]
    public async Task VerifyAsync__when_the_standard_sd_jwt_checks_fail__then_it_is_rejected_with_that_message()
    {
        var scene = NewScene();
        var token = await ExportedAsync(scene);
        var withoutOneDisclosureAdded = new SdJwt(token.IssuerJwt, token.Disclosures.Concat(token.Disclosures.Take(1)).ToList());

        var result = await VerifierFor(scene).VerifyAsync(withoutOneDisclosureAdded);

        Assert.IsFalse(result.IsValid, "A disclosure sent twice is an SD-JWT error.");
        StringAssert.Contains(result.Message, "more than once", "The standard message comes through.");
    }

    //

    [TestMethod]
    public async Task VerifyAsync__when_the_type_is_not_the_expected_one__then_it_is_rejected_and_null_accepts_any()
    {
        var scene = NewScene();
        var export = SdJwtTreeExporter.Export(DocumentOf(CleanTree()));
        var token = await IssueAsync(scene, export.Payload, type: "example+sd-jwt");

        var strict = await VerifierFor(scene).VerifyAsync(token);
        var lenient = await VerifierFor(scene, expectedType: null).VerifyAsync(token);

        Assert.IsFalse(strict.IsValid, "The default expects proofpack+sd-jwt (RFC 9901 §9.11).");
        StringAssert.Contains(strict.Message, "typ", "The message says why.");
        Assert.IsTrue(lenient.IsValid, $"A caller can opt out. Message: {lenient.Message}");
    }

    [TestMethod]
    public async Task VerifyAsync__when_a_required_claim_is_missing__then_it_is_rejected_and_when_present_it_is_accepted()
    {
        var scene = NewScene();
        var without = await ExportedAsync(scene);
        var export = SdJwtTreeExporter.Export(DocumentOf(CleanTree()), additionalClaims: new JsonObject { ["exp"] = Now.AddDays(1).ToUnixTimeSeconds() });
        var with = await IssueAsync(scene, export.Payload);

        var verifier = new ProofPackSdJwtVerifier(ContextFor(scene), clock: () => Now, requiredClaims: new[] { "exp" });
        var missing = await verifier.VerifyAsync(without);
        var present = await verifier.VerifyAsync(with);

        Assert.IsFalse(missing.IsValid, "The export has no expiry, and this verifier requires one (RFC 9901 §7.1 step 6).");
        StringAssert.Contains(missing.Message, "exp", "The message names it.");
        Assert.IsTrue(present.IsValid, $"With an exp it passes. Message: {present.Message}");
    }

    [TestMethod]
    public async Task VerifyAsync__when_a_required_claim_is_a_leaf_that_was_not_revealed__then_it_is_rejected()
    {
        var scene = NewScene();
        var presentation = SdJwtPresenter.Present(await ExportedAsync(scene), "nationality");

        var result = await new ProofPackSdJwtVerifier(ContextFor(scene), clock: () => Now, requiredClaims: new[] { "name" }).VerifyAsync(presentation);

        Assert.IsFalse(result.IsValid, "A verifier that needs the name cannot accept a presentation that hides it.");
    }

    [TestMethod]
    public async Task VerifyAsync__when_a_leaf_was_kept_hash_only__then_the_token_is_valid_and_that_leaf_is_simply_not_a_claim()
    {
        var scene = NewScene();
        var tree = new MerkleTree(MerkleTreeVersionStrings.V3_0);
        tree.AddJsonLeaves(new Dictionary<string, object?> { ["name"] = "Sam Example" });
        tree.AddLeaf(Hex.FromBytes(Encoding.UTF8.GetBytes("{\"a\":1,\"b\":2}")), "application/json; charset=utf-8");
        tree.RecomputeSha256Root();

        var result = await VerifierFor(scene).VerifyAsync(await ExportedAsync(scene, UnexportableLeafPolicy.KeepHashOnly, tree));

        Assert.IsTrue(result.IsValid, $"Message: {result.Message}");
        CollectionAssert.AreEqual(new[] { "name" }, result.ProvenClaims!.Select(p => p.Key).ToArray(), "The hash-only leaf keeps the root true and is never a claim.");
    }

    [TestMethod]
    public async Task VerifyAsync__when_the_leaves_hold_awkward_values__then_every_revealed_leaf_is_proven()
    {
        var scene = NewScene();
        var directory = new DirectoryInfo(AppContext.BaseDirectory);

        while (directory != null && !Directory.Exists(Path.Combine(directory.FullName, "test-apps/shared/test-data/merkle-leaf-values")))
        {
            directory = directory.Parent;
        }

        var tree = MerkleTree.Parse(File.ReadAllText(Path.Combine(directory!.FullName, "test-apps/shared/test-data/merkle-leaf-values/js-tricky-values-tree.json")));

        var result = await VerifierFor(scene).VerifyAsync(await ExportedAsync(scene, tree: tree));

        Assert.IsTrue(result.IsValid, $"Message: {result.Message}");
        Assert.AreEqual(20, result.ProvenClaims!.Count, "All 20 awkward leaves are proven, to the byte.");
        Assert.AreEqual("Möbius Straße", result.ProvenClaims["nonAscii"]!.GetValue<string>(), "Non-ASCII survives.");
    }
}
