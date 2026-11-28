#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Evoq.Blockchain;

namespace Zipwire.ProofPack;

/// <summary>
/// The result of verifying an SD-JWT exported from a Merkle tree.
/// </summary>
public sealed class ProofPackSdJwtVerificationResult
{
    private ProofPackSdJwtVerificationResult(
        bool isValid,
        string message,
        JsonObject? provenClaims,
        JsonObject? otherClaims,
        AttestedMerkleExchangeDoc? document,
        bool? humanRootVerified,
        HumanVerificationInfo? humanVerification)
    {
        this.IsValid = isValid;
        this.Message = message;
        this.ProvenClaims = provenClaims;
        this.OtherClaims = otherClaims;
        this.Document = document;
        this.HumanRootVerified = humanRootVerified;
        this.HumanVerification = humanVerification;
    }

    /// <summary>
    /// True when every check passed.
    /// </summary>
    public bool IsValid { get; }

    /// <summary>
    /// "OK", or why the token is not valid.
    /// </summary>
    public string Message { get; }

    /// <summary>
    /// The claims the attested tree proves: each one came from a disclosure whose leaf is in the tree. Null when not valid.
    /// </summary>
    public JsonObject? ProvenClaims { get; }

    /// <summary>
    /// The visible claims the signer asserts but the tree does not prove, such as <c>iss</c>. Null when not valid.
    /// </summary>
    public JsonObject? OtherClaims { get; }

    /// <summary>
    /// The exchange document carried in the <c>proofpack</c> claim, with a hash-only tree: its attestation, timestamp, nonce and
    /// <c>issuedTo</c>. Null when not valid.
    /// </summary>
    public AttestedMerkleExchangeDoc? Document { get; }

    /// <summary>
    /// Whether the attestation's root was verified by a human check, when the attestation verifier reports it.
    /// </summary>
    public bool? HumanRootVerified { get; }

    /// <summary>
    /// Details of the human verification, when there was one.
    /// </summary>
    public HumanVerificationInfo? HumanVerification { get; }

    internal static ProofPackSdJwtVerificationResult Invalid(string message) => new(false, message, null, null, null, null, null);

    internal static ProofPackSdJwtVerificationResult Valid(
        JsonObject provenClaims,
        JsonObject otherClaims,
        AttestedMerkleExchangeDoc document,
        bool? humanRootVerified,
        HumanVerificationInfo? humanVerification) => new(true, "OK", provenClaims, otherClaims, document, humanRootVerified, humanVerification);
}

/// <summary>
/// Verifies an SD-JWT exported by <see cref="SdJwtTreeExporter"/>: the standard SD-JWT checks, plus that every revealed claim is a
/// leaf of the attested Merkle tree in the <c>proofpack</c> claim.
/// </summary>
public sealed class ProofPackSdJwtVerifier
{
    /// <summary>
    /// The <c>typ</c> header a ProofPack SD-JWT is expected to carry.
    /// </summary>
    public const string DefaultType = "proofpack+sd-jwt";

    private const string ProofPackClaimName = SdJwtTreeExporter.ProofPackClaimName;

    // The words of AttestedMerkleExchangeReader, so callers can handle both routes alike
    private const string NoMerkleTree = "Attested Merkle exchange has no Merkle tree";
    private const string InvalidNonce = "Attested Merkle exchange has an invalid nonce";
    private const string TooOld = "Attested Merkle exchange is too old";
    private const string InvalidRootHash = "Attested Merkle exchange has an invalid root hash";
    private const string InvalidAttestationPrefix = "Attested Merkle exchange has an invalid attestation: ";

    private readonly AttestedMerkleExchangeVerificationContext context;
    private readonly string? expectedType;
    private readonly string? expectedAudience;
    private readonly Func<DateTimeOffset> clock;
    private readonly TimeSpan? clockSkew;
    private readonly IReadOnlyCollection<string>? requiredClaims;

    /// <summary>
    /// Creates a verifier.
    /// </summary>
    /// <param name="context">The same context <see cref="AttestedMerkleExchangeReader"/> uses: the maximum age, the nonce check, the
    /// attestation check and the signature verifier resolver. <see cref="AttestedMerkleExchangeVerificationContext.SignatureRequirement"/>
    /// does not apply: an SD-JWT has one signature and it is always verified.</param>
    /// <param name="expectedType">The required <c>typ</c>; <see cref="DefaultType"/> by default, null to accept any.</param>
    /// <param name="expectedAudience">As for <see cref="SdJwtVerifier"/>.</param>
    /// <param name="clock">The current time; UTC now by default.</param>
    /// <param name="clockSkew">Leeway for <c>exp</c> and <c>nbf</c>; none by default.</param>
    /// <param name="requiredClaims">Top-level claims that must be present, as for <see cref="SdJwtVerifier"/>. They can be visible
    /// claims such as <c>exp</c> or <c>iss</c>, or tree-proven ones.</param>
    public ProofPackSdJwtVerifier(
        AttestedMerkleExchangeVerificationContext context,
        string? expectedType = DefaultType,
        string? expectedAudience = null,
        Func<DateTimeOffset>? clock = null,
        TimeSpan? clockSkew = null,
        IReadOnlyCollection<string>? requiredClaims = null)
    {
        this.requiredClaims = requiredClaims;
        this.context = context;
        this.expectedType = expectedType;
        this.expectedAudience = expectedAudience;
        this.clock = clock ?? (() => DateTimeOffset.UtcNow);
        this.clockSkew = clockSkew;
    }

    /// <summary>
    /// Verifies a compact SD-JWT.
    /// </summary>
    /// <param name="compact">The compact SD-JWT.</param>
    /// <returns>The result; a malformed token gives an invalid result, not an exception.</returns>
    public async Task<ProofPackSdJwtVerificationResult> VerifyAsync(string compact)
    {
        SdJwt sdJwt;

        try
        {
            sdJwt = SdJwt.Parse(compact);
        }
        catch (SdJwtException ex)
        {
            return ProofPackSdJwtVerificationResult.Invalid(ex.Message);
        }

        return await this.VerifyAsync(sdJwt);
    }

    /// <summary>
    /// Verifies an SD-JWT.
    /// </summary>
    /// <param name="sdJwt">The SD-JWT.</param>
    /// <returns>The result.</returns>
    public async Task<ProofPackSdJwtVerificationResult> VerifyAsync(SdJwt sdJwt)
    {
        if (sdJwt == null)
        {
            throw new ArgumentNullException(nameof(sdJwt));
        }

        try
        {
            return await this.VerifyCoreAsync(sdJwt);
        }
        catch (Exception ex)
        {
            // Untrusted input must never throw out of verification; anything unexpected means "not valid"
            return ProofPackSdJwtVerificationResult.Invalid("Error verifying the ProofPack SD-JWT: " + ex.Message);
        }
    }

    //

    private async Task<ProofPackSdJwtVerificationResult> VerifyCoreAsync(SdJwt sdJwt)
    {
        // The proofpack claim has to be read before the signature can be checked: the verifier is resolved from the attester,
        // and the attester comes from the attestation inside that claim. Nothing read here is trusted until step 4.
        var parts = sdJwt.IssuerJwt.Split('.');
        var header = DecodeObject(parts[0], "header");
        var payload = DecodeObject(parts[1], "payload");

        if (payload[ProofPackClaimName] is not JsonObject claim)
        {
            return ProofPackSdJwtVerificationResult.Invalid(
                $"The SD-JWT has no '{ProofPackClaimName}' claim, so there is no attested tree to prove its claims against.");
        }

        AttestedMerkleExchangeDoc? document;

        try
        {
            document = JsonSerializer.Deserialize<AttestedMerkleExchangeDoc>(claim.ToJsonString(), JwsSerializerOptions.GetDefault());
        }
        catch (JsonException ex)
        {
            return ProofPackSdJwtVerificationResult.Invalid($"The '{ProofPackClaimName}' claim is not a valid attested Merkle exchange: {ex.Message}");
        }

        // The checks of AttestedMerkleExchangeReader, in its order and with its words
        if (document?.MerkleTree == null)
        {
            return ProofPackSdJwtVerificationResult.Invalid(NoMerkleTree);
        }

        if (document.Nonce != null && !await this.context.HasValidNonce(document.Nonce))
        {
            return ProofPackSdJwtVerificationResult.Invalid(InvalidNonce);
        }

        if (document.Timestamp.Add(this.context.MaxAge) < this.clock().UtcDateTime)
        {
            return ProofPackSdJwtVerificationResult.Invalid(TooOld);
        }

        if (!document.MerkleTree.VerifyRoot())
        {
            return ProofPackSdJwtVerificationResult.Invalid(InvalidRootHash);
        }

        // Attestation first: it names the attester, and the attester decides which key must have signed the token
        var attestation = await this.context.VerifyAttestation(document);

        if (!attestation.IsValid)
        {
            return ProofPackSdJwtVerificationResult.Invalid(InvalidAttestationPrefix + attestation.Message);
        }

        var attesters = new HashSet<string>();

        if (!string.IsNullOrEmpty(attestation.Attester))
        {
            attesters.Add(attestation.Attester!);
        }

        var algorithm = (header["alg"] as JsonValue)?.TryGetValue<string>(out var alg) == true ? alg : string.Empty;
        var verifier = this.context.ResolveJwsVerifier(algorithm, attesters);

        if (verifier == null)
        {
            return ProofPackSdJwtVerificationResult.Invalid($"No signature verifier was found for the algorithm '{algorithm}' and the attester.");
        }

        // The standard SD-JWT checks: signature, type, disclosures against digests, exp, nbf, aud
        var standard = await new SdJwtVerifier(verifier, this.expectedType, this.expectedAudience, this.clock, this.clockSkew, requiredClaims: this.requiredClaims).VerifyAsync(sdJwt);

        if (!standard.IsValid)
        {
            return ProofPackSdJwtVerificationResult.Invalid(standard.Message);
        }

        // What is now trusted is the signed claim. It must be the very one the attestation was checked against.
        if (standard.Claims![ProofPackClaimName]?.ToJsonString() != claim.ToJsonString())
        {
            return ProofPackSdJwtVerificationResult.Invalid($"The signed '{ProofPackClaimName}' claim is not the one that was checked.");
        }

        return this.MatchDisclosuresToLeaves(sdJwt, standard.Claims, document, attestation);
    }

    private ProofPackSdJwtVerificationResult MatchDisclosuresToLeaves(SdJwt sdJwt, JsonObject claims, AttestedMerkleExchangeDoc document, AttestationResult attestation)
    {
        // The header leaf describes the tree; only data leaves can be claims
        var leafHashes = document.MerkleTree.Leaves
            .Where(leaf => !leaf.IsMetadata)
            .Select(leaf => leaf.Hash.ToString().ToLowerInvariant())
            .ToHashSet();

        var provenNames = new HashSet<string>(StringComparer.Ordinal);

        foreach (var disclosure in sdJwt.Disclosures)
        {
            if (disclosure.IsArrayElement)
            {
                return ProofPackSdJwtVerificationResult.Invalid("A disclosure for an array element is not a leaf of the attested tree.");
            }

            // Rebuild the leaf exactly as it was hashed: the raw name and value spliced together, and the leaf's own salt
            var rebuilt = MerkleLeafJsonParts.Rebuild(disclosure.RawClaimName!, disclosure.RawValue);
            var salt = Base64UrlEncoder.Encoder.DecodeBytes(disclosure.Salt);
            string hash;

            using (var sha256 = SHA256.Create())
            {
                hash = Hex.FromBytes(sha256.ComputeHash(rebuilt.Concat(salt).ToArray())).ToString().ToLowerInvariant();
            }

            if (!leafHashes.Contains(hash))
            {
                return ProofPackSdJwtVerificationResult.Invalid(
                    $"The disclosure for '{disclosure.ClaimName}' is not a leaf of the attested tree: its leaf hash {hash} is not in the '{ProofPackClaimName}' tree.");
            }

            provenNames.Add(disclosure.ClaimName!);
        }

        var proven = new JsonObject();
        var other = new JsonObject();

        foreach (var claim in claims)
        {
            if (claim.Key == ProofPackClaimName)
            {
                continue;
            }

            var copy = claim.Value == null ? null : JsonNode.Parse(claim.Value.ToJsonString());

            if (provenNames.Contains(claim.Key))
            {
                proven[claim.Key] = copy;
            }
            else
            {
                other[claim.Key] = copy;
            }
        }

        return ProofPackSdJwtVerificationResult.Valid(proven, other, document, attestation.HumanRootVerified, attestation.HumanVerification);
    }

    private static JsonObject DecodeObject(string base64UrlPart, string what)
    {
        var node = JsonNode.Parse(Encoding.UTF8.GetString(Base64UrlEncoder.Encoder.DecodeBytes(base64UrlPart)));

        return node as JsonObject ?? throw new SdJwtException($"The Issuer-signed JWT's {what} is not a JSON object.");
    }
}
