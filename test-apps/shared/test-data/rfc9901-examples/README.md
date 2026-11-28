# RFC 9901 example tokens

The example SD-JWTs from [RFC 9901](https://www.rfc-editor.org/rfc/rfc9901) (Selective Disclosure for JSON Web Tokens), copied **verbatim** from the RFC text by joining each token's wrapped lines. They are test vectors: tokens made by the RFC's authors with the RFC's own key, so any conformant verifier must accept them and must produce the payloads the RFC lists. `Rfc9901ExampleTests` does that for ProofPack's verifier.

The RFC text is © IETF Trust and the people identified as authors; its code components, which include these examples, are provided under the Revised BSD License as the RFC's own copyright notice says. They are reproduced here unchanged, for testing.

## Rules

1. **Never edit a fixture.** They are the RFC's. `SHA256SUMS` is checked by a test.
2. Add, don't replace.

## What is here

| File | RFC section | What it is |
|---|---|---|
| `5-1-issuance.sd-jwt.txt` | §5.1 | The SD-JWT as issued: 10 disclosures for `given_name`, `family_name`, `email`, `phone_number`, `phone_number_verified`, `address` (flat), `birthdate`, `updated_at` and two array elements |
| `5-2-presentation-with-key-binding.sd-jwt.txt` | §5.2 | An SD-JWT+KB: 4 disclosures and a Key Binding JWT (`aud` `https://verifier.example.org`, nonce `1234567890`, `iat` 1748537244) |
| `a-1-simple-structured.sd-jwt.txt` | A.1 | A structured claim: `address` is visible and its `region` and `country` are concealed inside it; `region` is `港区` (港区), written as an escape in the disclosure |
| `a-2-complex-structured.sd-jwt.txt` | A.2 | Nested, recursive and array disclosures inside `verified_claims`, with `Müller` and `Weidenstraße` written as escapes |
| `a-3-sd-jwt-vc-issuance.sd-jwt.txt` | A.3 | An SD-JWT VC as issued (`typ` `dc+sd-jwt`, `vct`), 27 disclosures |
| `a-3-sd-jwt-vc-presentation.sd-jwt.txt` | A.3 | An SD-JWT VC presentation with a Key Binding JWT |
| `issuer.jwk.json` | A.5 | The RFC's public key for validating the Issuer signatures in all of the above |

The key of the Key Binding JWT is the `cnf.jwk` inside each token (the RFC's holder key).

## Not here

The JSON serialization examples (RFC 9901 §8) and the Python and TypeScript tooling that generated them.
