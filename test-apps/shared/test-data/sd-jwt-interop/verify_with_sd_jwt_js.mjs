// Verifies the frozen SD-JWT fixtures with @sd-jwt/core (see package.json for the pinned version), a second independent
// implementation after the Python reference one.
//
//     npm install && npm run verify
//
// Exits non-zero if the library rejects a token it should accept, accepts a wrong nonce, or reveals the wrong claims.
import { SdJwtInstance } from '@sd-jwt/core';
import { createHash, createPublicKey, verify as nodeVerify } from 'node:crypto';
import { readFileSync } from 'node:fs';
import { dirname } from 'node:path';
import { fileURLToPath } from 'node:url';

const folder = dirname(fileURLToPath(import.meta.url));

const read = (name) => readFileSync(`${folder}/${name}`, 'utf8').trim();

// @sd-jwt/core leaves the signature check to us: (data, sig) where data is "header.payload" and sig is base64url r||s,
// which Node calls the "ieee-p1363" encoding
const signatureVerifier = (jwk) => {
    const key = createPublicKey({ key: jwk, format: 'jwk' });

    return (data, sig) => nodeVerify('sha256', Buffer.from(data), { key, dsaEncoding: 'ieee-p1363' }, Buffer.from(sig, 'base64url'));
};

const hasher = (data) => createHash('sha256').update(data).digest();
const issuerJwk = (file) => JSON.parse(read(file));

const instanceFor = (jwkFile) => new SdJwtInstance({
    hasher,
    hashAlg: 'sha-256',
    signAlg: 'ES256',
    kbSignAlg: 'ES256',
    verifier: signatureVerifier(issuerJwk(jwkFile)),
    // the holder's key is the one the token itself names in cnf.jwk
    kbVerifier: (data, sig, payload) => signatureVerifier(payload.cnf.jwk)(data, sig),
});

let failed = false;
const fail = (message) => { console.log('FAIL ', message); failed = true; };

// Tokens that must verify, and one claim that must come out as given
const mustVerify = [
    ['dotnet-issued.sd-jwt.txt', 'dotnet-issuer.jwk.json', 'family_name', 'Möbius'],
    ['dotnet-presented-given_name.sd-jwt.txt', 'dotnet-issuer.jwk.json', 'given_name', 'Sam'],
    ['dotnet-nested-issued.sd-jwt.txt', 'dotnet-nested-issuer.jwk.json', 'sub', 'user_42'],
    ['dotnet-nested-presented.sd-jwt.txt', 'dotnet-nested-issuer.jwk.json', 'sub', 'user_42'],
    ['python-issued.sd-jwt.txt', 'python-issuer.jwk.json', 'family_name', 'Strauß'],
    ['python-issued-with-decoys.sd-jwt.txt', 'python-issuer.jwk.json', 'family_name', 'Strauß'],
    ['python-presented-given_name.sd-jwt.txt', 'python-issuer.jwk.json', 'given_name', 'Riley'],
    ['python-nested-issued.sd-jwt.txt', 'python-nested-issuer.jwk.json', 'sub', 'user_99'],
    ['python-nested-issued-with-decoys.sd-jwt.txt', 'python-nested-issuer.jwk.json', 'sub', 'user_99'],
    ['python-nested-presented.sd-jwt.txt', 'python-nested-issuer.jwk.json', 'sub', 'user_99'],
    // Exported from a Merkle tree of awkward values (non-ASCII, emoji, escapes), with the visible proofpack claim
    ['dotnet-tree-export-issued.sd-jwt.txt', 'dotnet-tree-export-issuer.jwk.json', 'nonAscii', 'Möbius Straße'],
    ['dotnet-tree-export-presented.sd-jwt.txt', 'dotnet-tree-export-issuer.jwk.json', 'htmlish', 'a+b <c> & \'quoted\' "double"'],
];

for (const [token, jwkFile, claim, expected] of mustVerify) {
    try {
        const { payload } = await instanceFor(jwkFile).verify(read(token));

        if (payload[claim] === expected) {
            console.log('OK   ', token);
        } else {
            fail(`${token}: ${claim} is ${JSON.stringify(payload[claim])}, expected ${JSON.stringify(expected)}`);
        }
    } catch (e) {
        fail(`${token} was rejected: ${e.message}`);
    }
}

// The proofpack claim of an exported token is ordinary visible data to a generic library: 21 leaves (the header and 20 data
// leaves), each reduced to its hash, and the original root
for (const token of ['dotnet-tree-export-issued.sd-jwt.txt', 'dotnet-tree-export-presented.sd-jwt.txt']) {
    const { payload } = await instanceFor('dotnet-tree-export-issuer.jwk.json').verify(read(token));
    const leaves = payload.proofpack?.merkleTree?.leaves ?? [];
    const dataLeavesWithData = leaves.slice(1).filter((leaf) => 'data' in leaf || 'salt' in leaf);

    if (leaves.length === 21 && dataLeavesWithData.length === 0 && /^0x[0-9a-f]{64}$/.test(payload.proofpack.merkleTree.root)) {
        console.log('OK   ', token, '(proofpack claim visible, data leaves hash-only)');
    } else {
        fail(`${token}: the proofpack claim is not as expected (${leaves.length} leaves, ${dataLeavesWithData.length} leaking data)`);
    }
}

// Key binding: the right nonce verifies, a wrong one is rejected
const keyBound = [
    ['dotnet-kb-presented-given_name.sd-jwt.txt', 'dotnet-kb-issuer.jwk.json', 'interop-nonce-1'],
    ['python-kb-presented-given_name.sd-jwt.txt', 'python-kb-issuer.jwk.json', 'interop-nonce-2'],
];

for (const [token, jwkFile, nonce] of keyBound) {
    try {
        await instanceFor(jwkFile).verify(read(token), { requiredClaimKeys: [], keyBindingNonce: nonce });
        console.log('OK   ', token, '(right nonce)');
    } catch (e) {
        fail(`${token} was rejected with its own nonce: ${e.message}`);
    }

    try {
        await instanceFor(jwkFile).verify(read(token), { requiredClaimKeys: [], keyBindingNonce: 'a-wrong-nonce' });
        fail(`${token} was accepted with a wrong nonce`);
    } catch {
        console.log('OK   ', token, '(wrong nonce rejected)');
    }
}

process.exit(failed ? 1 : 0);
