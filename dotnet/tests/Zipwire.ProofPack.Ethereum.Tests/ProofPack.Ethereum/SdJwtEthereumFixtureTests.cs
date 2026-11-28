#nullable enable
using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Evoq.Ethereum;

namespace Zipwire.ProofPack.Ethereum;

/// <summary>
/// The frozen ES256K tree-export tokens in test-apps/shared/test-data/sd-jwt-interop. <c>@sd-jwt/core</c> verifies them by recovering
/// the signer's address from the signature (verify_with_sd_jwt_js.mjs); this checks the same bytes with the ProofPack-aware verifier
/// and an <see cref="ES256KJwsVerifier"/> built from the attester's address, so both implementations are tied to one fixture.
/// </summary>
[TestClass]
public class SdJwtEthereumFixtureTests
{
    private const string FixtureFolder = "test-apps/shared/test-data/sd-jwt-interop";

    private static string Read(string name)
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);

        while (directory != null)
        {
            var path = Path.Combine(directory.FullName, FixtureFolder, name);

            if (File.Exists(path))
            {
                return File.ReadAllText(path).Trim();
            }

            directory = directory.Parent;
        }

        throw new FileNotFoundException($"Unable to find {FixtureFolder}/{name}.");
    }

    private static ProofPackSdJwtVerifier VerifierFor(string attesterAddress) => new(
        new AttestedMerkleExchangeVerificationContext(
            TimeSpan.FromDays(1),
            (algorithm, attesters) => algorithm == "ES256K" && attesters.Count == 1 ? new ES256KJwsVerifier(EthereumAddress.Parse(attesters.Single())) : null,
            JwsSignatureRequirement.AtLeastOne,
            nonce => Task.FromResult(nonce == "interop-es256k-nonce"),
            document => Task.FromResult(AttestationResult.Success("ok", attesterAddress, "uid"))),
        clock: () => new DateTimeOffset(2026, 11, 28, 12, 30, 0, TimeSpan.Zero));

    //

    [TestMethod]
    [DataRow("dotnet-es256k-tree-export-issued.sd-jwt.txt", 20)]
    [DataRow("dotnet-es256k-tree-export-presented.sd-jwt.txt", 4)]
    public async Task EthereumTreeExport__when_verified_with_the_signers_address__then_every_revealed_leaf_is_proven(string token, int expectedProven)
    {
        var result = await VerifierFor(Read("dotnet-es256k-signer-address.txt")).VerifyAsync(Read(token));

        Assert.IsTrue(result.IsValid, $"Message: {result.Message}");
        Assert.AreEqual(expectedProven, result.ProvenClaims!.Count, "Each revealed leaf is proven by the attested tree.");
        Assert.AreEqual("Möbius Straße", result.ProvenClaims["nonAscii"]!.GetValue<string>(), "To the byte.");
        Assert.AreEqual("https://zipwire.example", result.OtherClaims!["iss"]!.GetValue<string>(), "While iss is only asserted by the signer.");
    }

    [TestMethod]
    public async Task EthereumTreeExport__when_the_attester_is_another_address__then_the_signature_is_rejected()
    {
        var result = await VerifierFor("0x1111111111111111111111111111111111111111").VerifyAsync(Read("dotnet-es256k-tree-export-issued.sd-jwt.txt"));

        Assert.IsFalse(result.IsValid, "The same wrong-address case the JavaScript check rejects.");
        StringAssert.Contains(result.Message, "signature", "It fails on the signature.");
    }
}
