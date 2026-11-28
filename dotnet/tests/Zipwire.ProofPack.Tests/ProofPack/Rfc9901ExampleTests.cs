#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;

namespace Zipwire.ProofPack.Tests;

/// <summary>
/// The example tokens printed in RFC 9901, with the RFC's own key (Appendix A.5): tokens made by someone else's implementation,
/// which a conformant verifier must accept and must turn into exactly the payloads the RFC lists. Fixtures are in
/// test-apps/shared/test-data/rfc9901-examples and are copied from the RFC verbatim.
/// </summary>
[TestClass]
public class Rfc9901ExampleTests
{
    private const string Folder = "rfc9901-examples";
    private const string VerifierAudience = "https://verifier.example.org";
    private const string KeyBindingNonce = "1234567890";
    private const long KeyBindingIssuedAt = 1748537244;

    private static string FixtureFolder()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);

        while (directory != null)
        {
            var candidate = Path.Combine(directory.FullName, "test-apps/shared/test-data", Folder);

            if (Directory.Exists(candidate))
            {
                return candidate;
            }

            directory = directory.Parent;
        }

        throw new DirectoryNotFoundException($"Unable to find test-apps/shared/test-data/{Folder}.");
    }

    private static string Read(string name) => File.ReadAllText(Path.Combine(FixtureFolder(), name)).Trim();

    private static ES256JwsVerifier IssuerVerifier()
    {
        using var jwk = JsonDocument.Parse(Read("issuer.jwk.json"));

        return ES256JwsVerifier.FromJwk(jwk.RootElement.GetProperty("x").GetString()!, jwk.RootElement.GetProperty("y").GetString()!);
    }

    // Every object's keys in sorted order, so trees compare equal when they say the same thing
    private static string Canonical(JsonNode? node) => node switch
    {
        JsonObject o => "{" + string.Join(",", o.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => $"\"{p.Key}\":{Canonical(p.Value)}")) + "}",
        JsonArray a => "[" + string.Join(",", a.Select(Canonical)) + "]",
        null => "null",
        _ => node.ToJsonString(),
    };

    private static string CanonicalOf(string json) => Canonical(JsonNode.Parse(json));

    private static SdJwtVerifier Verifier(string? expectedType = null, bool requireKeyBinding = false, string audience = VerifierAudience, DateTimeOffset? now = null)
    {
        var clock = now ?? DateTimeOffset.FromUnixTimeSeconds(KeyBindingIssuedAt).AddMinutes(1);

        return new SdJwtVerifier(
            IssuerVerifier(),
            expectedType,
            clock: () => clock,
            keyBinding: requireKeyBinding ? SdJwtKeyBindingPolicy.ForEs256(audience) : null);
    }

    // The processed payloads as the RFC prints them

    private const string Cnf = "{\"jwk\":{\"kty\":\"EC\",\"crv\":\"P-256\",\"x\":\"TCAER19Zvu3OHF4j4W4vfSVoHIP1ILilDls7vCeGemc\",\"y\":\"ZxjiWWbZMQGHVWKVQ4hbSIirsVfuecCE6t4jT9F2HZQ\"}}";

    private static readonly string Rfc51AllDisclosed = CanonicalOf(
        "{\"iss\":\"https://issuer.example.com\",\"iat\":1683000000,\"exp\":1883000000,\"sub\":\"user_42\",\"nationalities\":[\"US\",\"DE\"],\"cnf\":" + Cnf + "," +
        "\"given_name\":\"John\",\"family_name\":\"Doe\",\"email\":\"johndoe@example.com\",\"phone_number\":\"+1-202-555-0101\",\"phone_number_verified\":true," +
        "\"address\":{\"street_address\":\"123 Main St\",\"locality\":\"Anytown\",\"region\":\"Anystate\",\"country\":\"US\"},\"birthdate\":\"1940-01-01\",\"updated_at\":1570000000}");

    private static readonly string Rfc52Presented = CanonicalOf(
        "{\"iss\":\"https://issuer.example.com\",\"iat\":1683000000,\"exp\":1883000000,\"sub\":\"user_42\",\"nationalities\":[\"US\"],\"cnf\":" + Cnf + "," +
        "\"family_name\":\"Doe\",\"address\":{\"street_address\":\"123 Main St\",\"locality\":\"Anytown\",\"region\":\"Anystate\",\"country\":\"US\"},\"given_name\":\"John\"}");

    private static readonly string RfcA1 = CanonicalOf(
        "{\"iss\":\"https://issuer.example.com\",\"iat\":1683000000,\"exp\":1883000000,\"address\":{\"region\":\"港区\",\"country\":\"JP\"}}");

    private static readonly string RfcA2 = CanonicalOf(
        "{\"iss\":\"https://issuer.example.com\",\"iat\":1683000000,\"exp\":1883000000,\"verified_claims\":{\"verification\":{\"trust_framework\":\"de_aml\"," +
        "\"evidence\":[{\"method\":\"pipp\"}],\"time\":\"2012-04-23T18:25Z\"},\"claims\":{\"given_name\":\"Max\",\"family_name\":\"Müller\"," +
        "\"address\":{\"locality\":\"Maxstadt\",\"postal_code\":\"12344\",\"country\":\"DE\",\"street_address\":\"Weidenstraße 22\"}}}}");

    private static readonly string RfcA3Presented = CanonicalOf(
        "{\"iss\":\"https://pid-issuer.bund.de.example\",\"iat\":1683000000,\"exp\":1883000000,\"vct\":\"urn:eudi:pid:de:1\",\"cnf\":" + Cnf + "," +
        "\"age_equal_or_over\":{\"18\":true},\"nationalities\":[\"DE\"]}");

    //

    [TestMethod]
    public void Fixtures__when_listed_in_SHA256SUMS__then_none_have_been_edited()
    {
        foreach (var line in File.ReadAllLines(Path.Combine(FixtureFolder(), "SHA256SUMS")).Where(l => l.Length > 0))
        {
            var parts = line.Split("  ", 2);
            var actual = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(Path.Combine(FixtureFolder(), parts[1])))).ToLowerInvariant();

            Assert.AreEqual(parts[0], actual, $"{parts[1]} is the RFC's, and must never be edited.");
        }
    }

    [TestMethod]
    public async Task Rfc_5_1__when_the_issued_sd_jwt_is_verified_with_the_rfc_key__then_the_payload_is_the_claims_set_the_rfc_started_from()
    {
        var result = await Verifier().VerifyAsync(Read("5-1-issuance.sd-jwt.txt"));

        Assert.IsTrue(result.IsValid, $"Message: {result.Message}");
        Assert.AreEqual(Rfc51AllDisclosed, Canonical(result.Claims), "All ten disclosures restore the RFC's input claims, with the visible iss, iat, exp and cnf.");
    }

    [TestMethod]
    public async Task Rfc_5_1__when_every_disclosure_is_hashed__then_each_digest_is_one_the_rfc_lists_in_the_signed_payload()
    {
        var token = SdJwt.Parse(Read("5-1-issuance.sd-jwt.txt"));
        var payload = JsonNode.Parse(System.Text.Encoding.UTF8.GetString(Base64UrlEncoder.Encoder.DecodeBytes(token.IssuerJwt.Split('.')[1])))!;
        var listed = payload["_sd"]!.AsArray().Select(n => n!.GetValue<string>())
            .Concat(payload["nationalities"]!.AsArray().Select(n => n!["..."]!.GetValue<string>())).ToHashSet();

        Assert.AreEqual(10, token.Disclosures.Count, "Eight claims and two array elements.");
        Assert.IsTrue(token.Disclosures.All(d => listed.Contains(d.ComputeDigest())), "RFC 9901 §4.2.3: every digest we compute is one the RFC's issuer wrote.");
        await Task.CompletedTask;
    }

    [TestMethod]
    public async Task Rfc_A_1__when_a_structured_claim_has_concealed_children__then_the_processed_payload_is_the_rfcs()
    {
        var result = await Verifier().VerifyAsync(Read("a-1-simple-structured.sd-jwt.txt"));

        Assert.IsTrue(result.IsValid, $"Message: {result.Message}");
        Assert.AreEqual(RfcA1, Canonical(result.Claims), "address is visible; region (港区, written as an escape) and country are disclosed inside it.");
    }

    [TestMethod]
    public async Task Rfc_A_2__when_the_claims_are_nested_recursive_and_in_arrays__then_the_processed_payload_is_the_rfcs()
    {
        var result = await Verifier().VerifyAsync(Read("a-2-complex-structured.sd-jwt.txt"));

        Assert.IsTrue(result.IsValid, $"Message: {result.Message}");
        Assert.AreEqual(RfcA2, Canonical(result.Claims), "Including Müller and Weidenstraße, written as escapes in their disclosures.");
    }

    [TestMethod]
    public async Task Rfc_A_3__when_the_sd_jwt_vc_is_issued__then_it_verifies_with_its_own_type_and_not_with_the_example_type()
    {
        var token = Read("a-3-sd-jwt-vc-issuance.sd-jwt.txt");

        var asVc = await Verifier(expectedType: "dc+sd-jwt").VerifyAsync(token);
        var asExample = await Verifier(expectedType: "example+sd-jwt").VerifyAsync(token);

        Assert.IsTrue(asVc.IsValid, $"All 27 disclosures must be reached. Message: {asVc.Message}");
        Assert.AreEqual("urn:eudi:pid:de:1", asVc.Claims!["vct"]!.GetValue<string>(), "The VC's type claim.");
        Assert.IsFalse(asExample.IsValid, "RFC 9901 §9.11: the typ must be the expected one.");
    }

    //

    [TestMethod]
    [DataRow("5-2-presentation-with-key-binding.sd-jwt.txt", "52")]
    [DataRow("a-3-sd-jwt-vc-presentation.sd-jwt.txt", "A3")]
    public async Task Rfc_key_binding__when_the_verifier_requires_it_and_everything_matches__then_the_payload_is_the_rfcs(string token, string which)
    {
        var result = await Verifier(requireKeyBinding: true).VerifyAsync(Read(token), KeyBindingNonce);

        Assert.IsTrue(result.IsValid, $"The RFC's SD-JWT+KB, with its own sd_hash, signature, aud, nonce and iat. Message: {result.Message}");
        Assert.AreEqual(which == "52" ? Rfc52Presented : RfcA3Presented, Canonical(result.Claims), "The processed payload the RFC prints.");
    }

    [TestMethod]
    [DataRow("5-2-presentation-with-key-binding.sd-jwt.txt")]
    [DataRow("a-3-sd-jwt-vc-presentation.sd-jwt.txt")]
    public async Task Rfc_key_binding__when_the_nonce_is_not_the_one_in_the_token__then_it_is_rejected(string token)
    {
        var result = await Verifier(requireKeyBinding: true).VerifyAsync(Read(token), "another-nonce");

        Assert.IsFalse(result.IsValid, "A replayed presentation.");
        StringAssert.Contains(result.Message, "nonce", "The message says why.");
    }

    [TestMethod]
    [DataRow("5-2-presentation-with-key-binding.sd-jwt.txt")]
    [DataRow("a-3-sd-jwt-vc-presentation.sd-jwt.txt")]
    public async Task Rfc_key_binding__when_the_audience_is_another_verifier__then_it_is_rejected(string token)
    {
        var result = await Verifier(requireKeyBinding: true, audience: "https://other.example").VerifyAsync(Read(token), KeyBindingNonce);

        Assert.IsFalse(result.IsValid, "The binding was made for https://verifier.example.org.");
        StringAssert.Contains(result.Message, "aud", "The message says why.");
    }

    [TestMethod]
    public async Task Rfc_key_binding__when_the_verifier_checks_a_day_later__then_it_is_rejected_as_too_old()
    {
        var oneDayLater = DateTimeOffset.FromUnixTimeSeconds(KeyBindingIssuedAt).AddDays(1);

        var result = await Verifier(requireKeyBinding: true, now: oneDayLater).VerifyAsync(Read("5-2-presentation-with-key-binding.sd-jwt.txt"), KeyBindingNonce);

        Assert.IsFalse(result.IsValid, "The default window is five minutes.");
        StringAssert.Contains(result.Message, "iat", "The message says why.");
    }

    [TestMethod]
    public async Task Rfc_key_binding__when_the_verifier_has_no_key_binding_policy__then_the_presentation_is_refused_not_ignored()
    {
        var result = await Verifier(requireKeyBinding: false).VerifyAsync(Read("5-2-presentation-with-key-binding.sd-jwt.txt"));

        Assert.IsFalse(result.IsValid, "RFC 9901 §9.5: whether key binding is required must not depend on whether one was sent.");
    }

    [TestMethod]
    public async Task Rfc_key_binding__when_a_disclosure_is_added_to_the_presentation__then_sd_hash_no_longer_matches()
    {
        var presented = SdJwt.Parse(Read("5-2-presentation-with-key-binding.sd-jwt.txt"));
        var issued = SdJwt.Parse(Read("5-1-issuance.sd-jwt.txt"));
        var extra = issued.Disclosures.First(d => d.ClaimName == "email");
        var tampered = new SdJwt(presented.IssuerJwt, presented.Disclosures.Append(extra).ToList(), presented.KeyBindingJwt);

        var result = await Verifier(requireKeyBinding: true).VerifyAsync(tampered, KeyBindingNonce);

        Assert.IsFalse(result.IsValid, "The holder never agreed to reveal the email.");
        StringAssert.Contains(result.Message, "sd_hash", "The binding is what catches it.");
    }

    //

    [TestMethod]
    public void Rfc_5_2__when_our_presenter_makes_the_same_choices_as_the_rfcs_holder__then_it_sends_exactly_the_same_four_disclosures()
    {
        // The RFC's holder reveals given_name, family_name, address and one nationality (US)
        var issued = SdJwt.Parse(Read("5-1-issuance.sd-jwt.txt"));
        var rfcPresentation = SdJwt.Parse(Read("5-2-presentation-with-key-binding.sd-jwt.txt"));

        var ours = SdJwtPresenter.Present(issued, s => s.Claim("given_name").Claim("family_name").Claim("address").Item("nationalities", 0));

        CollectionAssert.AreEquivalent(
            rfcPresentation.Disclosures.Select(d => d.Encoded).ToArray(),
            ours.Disclosures.Select(d => d.Encoded).ToArray(),
            "The same four disclosures, character for character.");
        Assert.AreEqual(rfcPresentation.IssuerJwt, ours.IssuerJwt, "On the same Issuer-signed JWT.");
    }
}
