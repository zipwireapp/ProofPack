#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Evoq.Blockchain;
using Evoq.Blockchain.Merkle;
using Evoq.Ethereum;

namespace Zipwire.ProofPack.Ethereum;

/// <summary>
/// How Zipwire would really use it: an attested Merkle exchange exported as an SD-JWT signed with an Ethereum key (ES256K), and
/// verified with a verifier resolved from the attester's address, the way <see cref="AttestedMerkleExchangeReader"/> resolves it.
/// The key is the backward-compat fixtures' throwaway key, whose address is known.
/// </summary>
[TestClass]
public class SdJwtEthereumEndToEndTests
{
    private const string PrivateKey = "0xabcdef0123456789abcdef0123456789abcdef0123456789abcdef0123456789";
    private const string KnownAddress = "0x639d6caadb5617d324c1ad0becb16262fc58ce5f";
    private const string OtherAddress = "0x1111111111111111111111111111111111111111";

    private static MerkleTree CleanTree()
    {
        var tree = new MerkleTree(MerkleTreeVersionStrings.V3_0);
        tree.AddJsonLeaves(new Dictionary<string, object?> { ["name"] = "Sam Example", ["dateOfBirth"] = "1990-01-01", ["nationality"] = "GB" });
        tree.RecomputeSha256Root();

        return tree;
    }

    private static AttestedMerkleExchangeDoc DocumentOf(MerkleTree tree)
    {
        var schema = new EasSchema("0x" + new string('a', 64), "PrivateData");
        var eas = new EasAttestation("base-sepolia", "0x" + new string('b', 64), KnownAddress, "0x" + new string('2', 40), schema);

        return new AttestedMerkleExchangeDoc(tree, new MerklePayloadAttestation(eas), DateTime.UtcNow, "nonce-1");
    }

    // The attestation verifier reports who attested; the signature verifier is then built from that address
    private static ProofPackSdJwtVerifier VerifierFor(string attesterAddress, List<(string Algorithm, string Address)>? resolved = null) => new(
        new AttestedMerkleExchangeVerificationContext(
            TimeSpan.FromMinutes(5),
            (algorithm, attesters) =>
            {
                resolved?.Add((algorithm, string.Join(",", attesters)));

                return algorithm == "ES256K" && attesters.Count == 1 ? new ES256KJwsVerifier(EthereumAddress.Parse(attesters.Single())) : null;
            },
            JwsSignatureRequirement.AtLeastOne,
            nonce => Task.FromResult(true),
            document => Task.FromResult(AttestationResult.Success("ok", attesterAddress, "uid-1"))));

    private static async Task<SdJwt> ExportAndIssueAsync(AttestedMerkleExchangeDoc document, ES256KSignatureFormat format = ES256KSignatureFormat.Jws)
    {
        var export = SdJwtTreeExporter.Export(document, additionalClaims: new JsonObject { ["iss"] = "https://zipwire.example" });

        return await new SdJwtIssuer(new ES256KJwsSigner((Hex)PrivateKey, format)).IssueAsync(export.Payload, ProofPackSdJwtVerifier.DefaultType);
    }

    //

    [TestMethod]
    public async Task VerifyAsync__when_exported_and_signed_with_an_ethereum_key__then_it_verifies_through_the_attesters_address()
    {
        var token = await ExportAndIssueAsync(DocumentOf(CleanTree()));

        var result = await VerifierFor(KnownAddress).VerifyAsync(token);

        Assert.IsTrue(result.IsValid, $"The Ethereum path end to end. Message: {result.Message}");
        Assert.AreEqual("Sam Example", result.ProvenClaims!["name"]!.GetValue<string>(), "A revealed leaf is proven.");
        Assert.AreEqual("https://zipwire.example", result.OtherClaims!["iss"]!.GetValue<string>(), "And iss is only asserted.");
    }

    [TestMethod]
    public async Task VerifyAsync__when_exported_with_an_ethereum_key__then_the_header_says_es256k_and_the_signature_is_the_standard_64_byte_form()
    {
        var token = await ExportAndIssueAsync(DocumentOf(CleanTree()));
        var parts = token.IssuerJwt.Split('.');

        var header = JsonNode.Parse(System.Text.Encoding.UTF8.GetString(Base64UrlEncoder.Encoder.DecodeBytes(parts[0])))!;

        Assert.AreEqual("ES256K", header["alg"]!.GetValue<string>(), "RFC 8812.");
        Assert.AreEqual(64, Base64UrlEncoder.Encoder.DecodeBytes(parts[2]).Length, "r || s, with no recovery id, so other libraries can read it.");
    }

    [TestMethod]
    public async Task VerifyAsync__when_the_attester_is_someone_other_than_the_signer__then_the_signature_is_rejected()
    {
        var token = await ExportAndIssueAsync(DocumentOf(CleanTree()));

        var result = await VerifierFor(OtherAddress).VerifyAsync(token);

        Assert.IsFalse(result.IsValid, "The attestation names another address, so the token must be signed by that address, and it is not.");
        StringAssert.Contains(result.Message, "signature", "It fails on the signature.");
    }

    [TestMethod]
    public async Task VerifyAsync__when_the_verifier_is_resolved__then_it_is_asked_for_es256k_and_the_attesters_address()
    {
        var resolved = new List<(string Algorithm, string Address)>();

        await VerifierFor(KnownAddress, resolved).VerifyAsync(await ExportAndIssueAsync(DocumentOf(CleanTree())));

        CollectionAssert.AreEqual(new[] { ("ES256K", KnownAddress) }, resolved.ToArray(), "Algorithm from the token, address from the attestation.");
    }

    [TestMethod]
    public async Task VerifyAsync__when_a_revealed_value_is_swapped_and_re_signed_with_the_same_key__then_the_tree_check_rejects_it()
    {
        var export = SdJwtTreeExporter.Export(DocumentOf(CleanTree()));
        var original = export.Payload.Disclosures.Single(d => d.ClaimName == "name");
        var forged = SdJwtDisclosure.CreateFromRaw(original.Salt, original.RawClaimName!, "\"Not Sam\"");
        var digests = export.Payload.Claims["_sd"]!.AsArray();
        digests[digests.ToList().FindIndex(n => n!.GetValue<string>() == original.ComputeDigest())] = forged.ComputeDigest();
        var payload = new SdJwtPayload(export.Payload.Claims, export.Payload.Disclosures.Select(d => d == original ? forged : d).ToList());

        // The attester's own key signs the forgery: the signature is genuine, so only the tree can catch it
        var token = await new SdJwtIssuer(new ES256KJwsSigner((Hex)PrivateKey)).IssueAsync(payload, ProofPackSdJwtVerifier.DefaultType);
        var result = await VerifierFor(KnownAddress).VerifyAsync(token);

        Assert.IsFalse(result.IsValid, "A genuine signature on a value the attested tree does not contain.");
        StringAssert.Contains(result.Message, "not a leaf", "The tree check says so.");
    }

    [TestMethod]
    public async Task VerifyAsync__when_a_holder_reveals_one_claim__then_the_presentation_verifies_and_only_that_claim_is_proven()
    {
        var token = await ExportAndIssueAsync(DocumentOf(CleanTree()));
        var presentation = SdJwtPresenter.Present(token, "nationality");

        var result = await VerifierFor(KnownAddress).VerifyAsync(presentation);

        Assert.IsTrue(result.IsValid, $"Message: {result.Message}");
        CollectionAssert.AreEqual(new[] { "nationality" }, result.ProvenClaims!.Select(p => p.Key).ToArray(), "One leaf revealed, one proven claim.");
    }

    [TestMethod]
    public async Task VerifyAsync__when_signed_in_the_legacy_65_byte_ethereum_format__then_the_standard_verifier_path_still_verifies_it()
    {
        // The ES256K verifier accepts both forms (RFC 8812's 64 bytes and the legacy 65), so a token signed the old way still passes
        var token = await ExportAndIssueAsync(DocumentOf(CleanTree()), ES256KSignatureFormat.Ethereum);

        var result = await VerifierFor(KnownAddress).VerifyAsync(token);

        Assert.IsTrue(result.IsValid, $"Message: {result.Message}");
    }
}
