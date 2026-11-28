#nullable enable
using System;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using System.Threading.Tasks;

namespace Zipwire.ProofPack.Tests;

/// <summary>
/// RFC 9901 §7.1 step 6 and §9.7: "If a required validity-controlling claim is missing, the SD-JWT MUST be rejected", and verifiers
/// "need to operate as though security-critical claims might be selectively disclosable", so a verifier names the claims it needs and
/// they must be present, visible or disclosed.
/// </summary>
[TestClass]
public class SdJwtVerifierRequiredClaimsTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 28, 12, 0, 0, TimeSpan.Zero);

    private static async Task<SdJwtVerificationResult> VerifyAsync(JsonObject claims, string[]? required, params SdJwtDisclosure[] disclosures)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var p = key.ExportParameters(false);
        var verifier = ES256JwsVerifier.FromJwk(Base64UrlEncoder.Encoder.Encode(p.Q.X!), Base64UrlEncoder.Encoder.Encode(p.Q.Y!));
        var token = await new ES256JwsSigner(key).SignAsync(new JwsHeader("ES256", "proofpack+sd-jwt"), claims);

        return await new SdJwtVerifier(verifier, "proofpack+sd-jwt", clock: () => Now, requiredClaims: required)
            .VerifyAsync(new SdJwt($"{token.Header}.{token.Payload}.{token.Signature}", disclosures));
    }

    private static long Future => Now.AddDays(30).ToUnixTimeSeconds();

    //

    [TestMethod]
    public async Task VerifyAsync__when_a_required_claim_is_missing__then_it_is_rejected_and_the_message_names_it()
    {
        var result = await VerifyAsync(new JsonObject { ["sub"] = "user_42" }, new[] { "exp" });

        Assert.IsFalse(result.IsValid, "A token with no expiry is not acceptable to a verifier that requires one.");
        StringAssert.Contains(result.Message, "exp", "The message names the claim.");
        StringAssert.Contains(result.Message, "required", "And says it was required.");
    }

    [TestMethod]
    public async Task VerifyAsync__when_a_required_claim_is_present__then_it_is_valid()
    {
        var result = await VerifyAsync(new JsonObject { ["exp"] = Future, ["iss"] = "https://sam.example" }, new[] { "exp", "iss" });

        Assert.IsTrue(result.IsValid, $"Message: {result.Message}");
    }

    [TestMethod]
    public async Task VerifyAsync__when_no_claims_are_required__then_their_absence_is_not_an_error()
    {
        var withNone = await VerifyAsync(new JsonObject { ["sub"] = "user_42" }, null);
        var withEmpty = await VerifyAsync(new JsonObject { ["sub"] = "user_42" }, Array.Empty<string>());

        Assert.IsTrue(withNone.IsValid, $"The default is to require nothing. Message: {withNone.Message}");
        Assert.IsTrue(withEmpty.IsValid, $"As is an empty list. Message: {withEmpty.Message}");
    }

    [TestMethod]
    public async Task VerifyAsync__when_a_required_claim_was_concealed_and_is_disclosed__then_it_counts_as_present()
    {
        var exp = SdJwtDisclosure.Create("salt-exp-0123456789abcdef", "exp", Future);
        var claims = new JsonObject { ["sub"] = "user_42", ["_sd"] = new JsonArray(exp.ComputeDigest()), ["_sd_alg"] = "sha-256" };

        var result = await VerifyAsync(claims, new[] { "exp" }, exp);

        Assert.IsTrue(result.IsValid, $"RFC 9901 §9.7: present \"or disclosed, respectively\". Message: {result.Message}");
    }

    [TestMethod]
    public async Task VerifyAsync__when_a_required_claim_was_concealed_and_is_not_disclosed__then_it_is_rejected()
    {
        // The point of §9.7: an issuer could hide the expiry, and the verifier must not simply not notice
        var exp = SdJwtDisclosure.Create("salt-exp-0123456789abcdef", "exp", Future);
        var claims = new JsonObject { ["sub"] = "user_42", ["_sd"] = new JsonArray(exp.ComputeDigest()), ["_sd_alg"] = "sha-256" };

        var result = await VerifyAsync(claims, new[] { "exp" });

        Assert.IsFalse(result.IsValid, "The holder chose not to reveal it, so the verifier cannot judge the token.");
        StringAssert.Contains(result.Message, "exp", "The message names the claim.");
    }

    [TestMethod]
    public async Task VerifyAsync__when_several_are_required_and_one_is_missing__then_it_is_rejected_naming_the_missing_one()
    {
        var result = await VerifyAsync(new JsonObject { ["exp"] = Future }, new[] { "exp", "iss", "aud" });

        Assert.IsFalse(result.IsValid, "All of them must be present.");
        StringAssert.Contains(result.Message, "iss", "The first missing one is named.");
    }

    [TestMethod]
    public async Task VerifyAsync__when_a_required_claim_exists_only_inside_another_object__then_it_is_missing()
    {
        var claims = new JsonObject { ["profile"] = new JsonObject { ["iss"] = "https://sam.example" } };

        var result = await VerifyAsync(claims, new[] { "iss" });

        Assert.IsFalse(result.IsValid, "A required claim is a top-level claim; one nested in 'profile' is not the token's issuer.");
    }

    [TestMethod]
    public async Task VerifyAsync__when_a_required_claim_is_json_null__then_it_is_treated_as_missing()
    {
        var claims = new JsonObject { ["iss"] = null };

        var result = await VerifyAsync(claims, new[] { "iss" });

        Assert.IsFalse(result.IsValid, "A null issuer tells the verifier nothing, so it must not satisfy a requirement.");
    }
}
