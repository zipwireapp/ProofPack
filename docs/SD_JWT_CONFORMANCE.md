# SD-JWT conformance checklist (RFC 9901)

Every sentence of [RFC 9901](https://www.rfc-editor.org/rfc/rfc9901) that says MUST, MUST NOT, REQUIRED or SHALL (89 lines), grouped into 61 requirements, with what covers each. The point is that a gap is **visible** instead of assumed. Written 2026-11-28 from the RFC text and the tests as they stand; when a test is added or removed, update the row.

## How to read it

| Status | Meaning |
|---|---|
| **Covered** | A test in this repo fails if the requirement is broken (checked by mutation: the rule was switched off and a named test failed). |
| **Partly** | Some of the requirement is covered; the row says what is not. |
| **Not applicable** | The requirement is about process, transport or an optional feature, not about this library's code. The row says why. |
| **Gap** | Not met and not tested. None are open at the time of writing. |

Test classes are in `dotnet/tests/Zipwire.ProofPack.Tests/ProofPack/`. "Rfc examples" means `Rfc9901ExampleTests`: the RFC's own tokens, verified with the RFC's own key, giving the payloads the RFC prints. "Interop" means the frozen fixtures in `test-apps/shared/test-data/sd-jwt-interop` checked by the Python reference implementation (`sd-jwt` 0.10.4) and by `@sd-jwt/core` 0.25.1.

## Result

**61 requirements: 54 covered, 4 partly (rows 11, 16, 35, 47), 3 not applicable (rows 52, 60, 61), 0 gaps.** The exercise of writing this found three real gaps, now fixed and tested (commit `4d17086`): verifiers could not require validity claims (rows 44 and 59), the issuer allowed `_sd_alg` in a nested object (row 11), and the tree exporter would conceal a leaf named like a validity claim (row 58). It also added tests for the wrong **type** of the Key Binding claims (rows 28 to 31).

## §3.3 and §4: the format

| # | RFC line | Requirement | Role | Status | Evidence |
|---|---|---|---|---|---|
| 1 | 355 | If key binding is wanted, the SD-JWT carries information about the holder's key | Issuer | Covered | `SdJwtHolderKeyTests` (`WithHolderKey` writes `cnf.jwk`); `SdJwtKeyBindingVerifierTests` (no `cnf` is rejected) |
| 2 | 418 | Parts in order: Issuer-signed JWT, disclosures, then the KB JWT or empty | All | Covered | `SdJwtTests`, `SdJwtIssuerTests` (`ToString`), Rfc examples |
| 3 | 421, 422 | Last element is the empty string without key binding; the final tilde is never omitted | All | Covered | `SdJwtTests` (`ToString` with no disclosures is the JWT and one tilde; `Parse` refuses text that is not a compact SD-JWT) |
| 4 | 430 | A verifier expecting an SD-JWT checks the last element is empty | Verifier | Covered | A verifier with no key binding policy refuses a token that carries a KB JWT (Rfc examples, `SdJwtKeyBindingVerifierTests`) |
| 5 | 432 | A verifier expecting an SD-JWT+KB checks the final element is a KB JWT | Verifier | Covered | A required binding with none sent is rejected; `Parse` refuses a final element that is not a JWT |
| 6 | 446 | The holder does not send disclosures it does not want to reveal | Holder | Covered | `SdJwtPresenterTests`, `SdJwtPresenterNestedTests`, `SdJwtPresenterArrayTests` (only the chosen ones, each once) |
| 7 | 448 | The holder does not send a disclosure that was not in the issued SD-JWT | Holder | Covered | The presenter selects only from the issued token's disclosures and refuses a name with none |

## §4.1 to §4.2: the payload and disclosures

| # | RFC line | Requirement | Role | Status | Evidence |
|---|---|---|---|---|---|
| 8 | 486, 487 | Signed by the issuer; the `none` algorithm is never used | Issuer, Verifier | Covered | `SdJwtVerifierTests` (`the_algorithm_is_none`); the verifier pins the algorithm to its verifier's; the issuer signs with the caller's `IJwsSigner` |
| 9 | 511 | The payload has no `_sd` or `...` claim except as digests | Issuer, Verifier | Covered | `FromClaims` refuses `_sd` at any depth and `{"...": x}` array elements (`SdJwtPayloadBuilderNestedTests`); the verifier rejects disclosures named `_sd` or `...` (`SdJwtVerifierTests`, `SdJwtVerifierNestedTests`) |
| 10 | 515 | The same digest never appears twice | Issuer, Verifier | Covered | The build context refuses a repeated digest (`SdJwtPayloadBuilderDecoyTests`); the verifier rejects one anywhere it looks (`SdJwtVerifierNestedTests`, `SdJwtVerifierArrayTests`) |
| 11 | 534, 537 | `_sd_alg` only at the top level, never in a nested object; absent means `sha-256` | Issuer, Verifier | Partly | Issuer: nested `_sd_alg` is refused (`SdJwtPayloadBuilderNestedTests`, added in `4d17086`). Verifier: absent means `sha-256` (`SdJwtVerifierTests`). A received token with a nested `_sd_alg` has it treated as ordinary data, not rejected; the RFC's MUST NOT is on the issuer |
| 12 | 540 | The hash algorithm is a registered name | Verifier | Covered | Only `sha-256` is understood; any other is rejected, never treated as SHA-256 (`sd_alg_is_not_understood`) |
| 13 | 545 | `sha-256` is supported | All | Covered | Used everywhere; RFC vector `X9yH0Ajrdm1Oij4tWso9UzzKJvPoDxwmuEcO3XAdRC0` (`SdJwtDisclosureTests`) |
| 14 | 589 | A disclosure is `[salt, name, value]` | Issuer | Covered | `SdJwtDisclosureTests` (the RFC's `family_name` disclosure), the builders' tests |
| 15 | 594 | The salt is a string | Issuer, Verifier | Covered | `SdJwtDisclosureTests` (a non-string salt is refused when read) |
| 16 | 598, 599 | The salt is unique for each claim, and not revealed to anyone but the holder | Issuer | Partly | The builder draws 128-bit random salts (`each_salt_is_random_and_at_least_128_bits`). The tree exporter reuses each leaf's own salt, which is unique if the tree's salts are; it does not check that. "Not revealed to anyone else" is process, not code |
| 17 | 603 | The name is a string, and not `_sd`, `...` or a name already at that level | Issuer, Verifier | Covered | `SdJwtDisclosureTests`; the builders refuse reserved names; the verifier rejects reserved and colliding names (`SdJwtVerifierTests`, `SdJwtVerifierNestedTests`) |
| 18 | 665, 668 | An array element disclosure is `[salt, value]`, two elements | Issuer, Verifier | Covered | `SdJwtDisclosureTests`, `SdJwtPayloadBuilderArrayTests`; wrong shapes are rejected (`SdJwtVerifierArrayTests`) |
| 19 | 710, 712, 717, 720 | The digest is over the US-ASCII of the base64url text, and base64url encoded | Issuer, Verifier | Covered | The RFC vector (`SdJwtDisclosureTests`); every digest of §5.1 (Rfc examples); Interop |
| 20 | 745 | `_sd` is an array of strings | Verifier | Covered | `SdJwtVerifierTests`, `SdJwtVerifierNestedTests` (not an array of strings) |
| 21 | 756 | The issuer hides the original order of the claims | Issuer | Covered | Digests and disclosures are sorted, checked over repeated random builds (`SdJwtPayloadBuilderTests`, `...NestedTests`, `...DecoyTests`, `SdJwtTreeExporterTests`) |
| 22 | 777, 778, 779 | An array placeholder is an object with the single key `...` whose value is the digest | Issuer, Verifier | Covered | `SdJwtPayloadBuilderArrayTests`; the verifier treats only that exact shape as a placeholder (`SdJwtVerifierArrayTests`) |
| 23 | 812, 814 | Decoys are digests of cryptographically secure random values, with the same digest function | Issuer | Covered | `SdJwtPayloadBuilderDecoyTests`, `SdJwtPayloadBuilderArrayTests` (look like digests, unique, differ per token); the verifier ignores them (Interop with decoys) |
| 24 | 895 | A disclosure travels with the disclosures needed to process it | Holder, Verifier | Covered | The presenter adds parent disclosures (`SdJwtPresenterNestedTests`, `...ArrayTests`); the verifier rejects a child whose parent was not sent (`SdJwtVerifierNestedTests`) |

## §4.3: the Key Binding JWT

| # | RFC line | Requirement | Role | Status | Evidence |
|---|---|---|---|---|---|
| 25 | 909 | It is a JWT | Holder, Verifier | Covered | `SdJwtKeyBindingPresenterTests`; the RFC's own KB JWT verifies (Rfc examples) |
| 26 | 914 | `typ` is `kb+jwt` | Holder, Verifier | Covered | `header_is_typed_kb_jwt`; `the_key_binding_type_is_not_kb_jwt` |
| 27 | 917, 919 | `alg` is present and never `none` | Holder, Verifier | Covered | `the_key_binding_uses_alg_none` |
| 28 | 923 | `iat` is required, a time | Holder, Verifier | Covered | Missing (`a_required_claim_is_missing`); a string (`iat_is_a_string`); the window checks |
| 29 | 927 | `aud` is required, a single string | Holder, Verifier | Covered | Missing; an array (`aud_is_an_array`); a number (`a_required_string_claim_has_the_wrong_type`) |
| 30 | 932, 934 | `nonce` is required, a string | Holder, Verifier | Covered | Missing; a number whose text equals the expected nonce, which only its type can reject (`...wrong_type`, mutation-checked); the presenter refuses a blank one |
| 31 | 937 | `sd_hash` is required | Holder, Verifier | Covered | Missing; a number; a mismatch when a disclosure is added or removed |
| 32 | 949, 956 | `sd_hash` is over the US-ASCII of `<JWT>~<disclosures>~`, base64url encoded | Holder, Verifier | Covered | `SdJwtKeyBindingPresenterTests` (the exact text, with and without disclosures); the RFC's own `sd_hash` matches ours (Rfc examples) |
| 33 | 958 | It uses the same hash algorithm as the disclosures | Holder, Verifier | Covered | By restriction: only `sha-256` is supported for both |
| 34 | 968 | A verifier that requires it checks it is signed by the holder and valid | Verifier | Covered | `SdJwtKeyBindingVerifierTests` (wrong key, nonce, audience, age), Rfc examples, Interop with Python and `@sd-jwt/core` |

## §7: verification

| # | RFC line | Requirement | Role | Status | Evidence |
|---|---|---|---|---|---|
| 35 | 1655 | The holder or the verifier performs the §7.1 checks on receipt | Verifier, Holder | Partly | The verifier does (`SdJwtVerifier`). See row 47 for the holder |
| 36 | 1665 | The signing algorithm is acceptable; `none` never | Verifier | Covered | The algorithm must equal the verifier's; `the_algorithm_is_none` |
| 37 | 1698 | A digest with no disclosure is ignored | Verifier | Covered | Decoys, withheld claims and withheld array elements (`SdJwtVerifierTests`, `...NestedTests`, `...ArrayTests`, Interop) |
| 38 | 1705 | A disclosure for `_sd` that is not three elements is rejected | Verifier | Covered | `an_array_element_disclosure_is_used_for_an_object_claim` |
| 39 | 1707 | A claim name `_sd` or `...` is rejected | Verifier | Covered | `SdJwtVerifierTests`, `SdJwtVerifierNestedTests` |
| 40 | 1711 | A claim name that already exists at that level is rejected | Verifier | Covered | `SdJwtVerifierTests`, `SdJwtVerifierNestedTests` (flat and nested) |
| 41 | 1724 | An array disclosure that is not two elements is rejected | Verifier | Covered | `a_claim_disclosure_is_used_for_an_array_element` |
| 42 | 1743 | A digest seen more than once is rejected | Verifier | Covered | Flat, nested, in arrays, and across `_sd` and arrays |
| 43 | 1747 | A disclosure that nothing references, directly or through others, is rejected | Verifier | Covered | `not referenced` in all three verifier test classes; a child without its parent |
| 44 | 1752 | A required validity claim that is missing is rejected | Verifier | Covered | `requiredClaims` (`SdJwtVerifierRequiredClaimsTests`, added in `4d17086`); `exp`, `nbf` and `aud` are checked when present (`SdJwtVerifierValidityClaimsTests`). Nothing is required by default: a verifier that relies on `exp` must say so |
| 45 | 1754 | Any failing step stops processing | Verifier | Covered | Every check returns an invalid result; an unexpected exception also becomes one, never a throw |
| 46 | 1772 | A holder that receives an SD-JWT+KB rejects it | Holder | Covered | `SdJwtPresenterTests` (the token already has key binding) |
| 47 | 1774 | A holder receiving an SD-JWT validates it per §7.1 and checks its claims are acceptable | Holder | Partly | There is no separate "holder receives" API. A holder runs `SdJwtVerifier` on receipt; `SdJwtPresenter` does not re-verify the issuer's signature. Whether the claims are acceptable is the application's call |
| 48 | 1783 | A presenting holder checks each selected disclosure reaches the issuer JWT or another selected disclosure, then assembles | Holder | Covered | The selector follows the token's structure and includes parents; a claim with no disclosure is refused (`SdJwtPresenterNestedTests`, `...ArrayTests`) |
| 49 | 1827, 1831, 1836 | The verifier decides whether key binding is required by policy, not by whether one was sent; if required and bare, it rejects | Verifier | Covered | `SdJwtKeyBindingPolicy`; `key_binding_is_required_but_the_holder_sent_none`; a token with a KB JWT and no policy is refused (Rfc examples) |
| 50 | 1851 | The KB algorithm is secure; `none` is never accepted | Verifier | Covered | `the_key_binding_uses_alg_none` |
| 51 | 1875 | Any failing key binding step stops processing | Verifier | Covered | As row 45 |
| 52 | 1900, 1901, 1904, 1988, 2050 | The JSON serialization (§8) | All | Not applicable | Only the compact serialization is implemented. §8 says supporting the JSON serialization is OPTIONAL |

## §9 and §10: security and privacy

| # | RFC line | Requirement | Role | Status | Evidence |
|---|---|---|---|---|---|
| 53 | 2074, 2080, 2082 | The signature is always checked; a token whose signature cannot be verified is rejected | Verifier | Covered | `SdJwtVerifierTests` (a tampered or wrongly signed token); `ProofPackSdJwtVerifierTests` (attestation first, then the signature from the attester) |
| 54 | 2094 | The verifier checks every disclosure's digest is in the signed SD-JWT | Verifier | Covered | A changed value is rejected; `ProofPackSdJwtVerifier` also checks the leaf (forged-value tests) |
| 55 | 2121, 2123, 2130 | Salts are unguessable and new for each claim | Issuer | Covered | 128-bit CSPRNG salts (`each_salt_is_random_and_at_least_128_bits`); decoys too. The exporter's reliance on the tree's salts is row 16 |
| 56 | 2139, 2142, 2148 | The hash function is preimage and second-preimage resistant | All | Covered | By restriction to SHA-256 |
| 57 | 2188, 2200 | Key binding is decided before verifying and never by whether one was sent | Verifier | Covered | As row 49 |
| 58 | 2228 | An issuer never makes validity-critical content selectively disclosable | Issuer | Covered | `iss`, `aud`, `exp`, `nbf`, `cnf` are refused by the builder (`Conceal__when__the_claim_is_critical_for_validity`); a nested claim that merely has such a name is data; the tree exporter treats a leaf with such a name as unexportable (`SdJwtTreeExporterTests`, added in `4d17086`) |
| 59 | 2252 | A verifier makes sure every claim it needs is present, or disclosed | Verifier | Covered | `requiredClaims`, which counts disclosed claims and rejects ones concealed and not disclosed (`SdJwtVerifierRequiredClaimsTests`, `ProofPackSdJwtVerifierTests`) |
| 60 | 2447, 2450 | Batch issuance uses different keys and salts per credential and randomizes or rounds time claims | Issuer | Not applicable | Guidance for the application that issues credentials. Fresh salts are drawn per build; time claims and keys are supplied by the caller |
| 61 | 2525 | The transport provides confidentiality where privacy matters | Deployment | Not applicable | Outside the library |

## What is not in this list

- **SHOULD and RECOMMENDED.** Only the mandatory language is mapped here. Several SHOULDs are followed (an explicit `typ`, decoys, sorted digests), but they are not tracked.
- **SD-JWT VC.** A separate profile (`dc+sd-jwt`, `vct`). RFC 9901's A.3 example is verified (Rfc examples) but the profile's own rules are not implemented.
- **Other implementations' quirks.** Interop is shown against the Python reference and `@sd-jwt/core`; `sd-jwt-rs` (Rust, an older draft) has not been tried.
