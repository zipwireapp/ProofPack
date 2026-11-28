// Verifies the frozen SD-JWT fixtures with @sd-jwt/core (see package.json for the pinned version), a second independent
// implementation after the Python reference one.
//
//     npm install && npm run verify
//
// Exits non-zero if the library rejects a token it should accept, accepts a wrong nonce, or reveals the wrong claims.
import { secp256k1 } from '@noble/curves/secp256k1.js';
import { keccak_256 } from '@noble/hashes/sha3.js';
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

// Zipwire signs with an Ethereum key (ES256K), and the identity a verifier knows is the ADDRESS, not a public key. An address cannot
// check a signature, so the callback recovers the public key from the 64-byte r||s (RFC 8812, no recovery id), trying both
// recovery ids, and accepts only if the address derived from it is the expected one.
const ethereumAddressVerifier = (expectedAddress) => (data, sig) => {
    const compact = Buffer.from(sig, 'base64url');

    if (compact.length !== 64) {
        return false;
    }

    for (const recoveryId of [0, 1]) {
        try {
            const recovered = new Uint8Array(65);
            recovered[0] = recoveryId;
            recovered.set(compact, 1);

            // noble hashes the message with SHA-256 by default, which is what ES256K signs
            const publicKey = secp256k1.recoverPublicKey(recovered, Buffer.from(data));
            const uncompressed = secp256k1.Point.fromBytes(publicKey).toBytes(false);
            const address = '0x' + Buffer.from(keccak_256(uncompressed.slice(1)).slice(-20)).toString('hex');

            if (address === expectedAddress.toLowerCase()) {
                return true;
            }
        } catch {
            // a wrong recovery id can make recovery throw; that candidate simply did not sign
        }
    }

    return false;
};

const signerAddress = read('dotnet-es256k-signer-address.txt');

const instanceForAddress = (address) => new SdJwtInstance({
    hasher,
    hashAlg: 'sha-256',
    signAlg: 'ES256K',
    verifier: ethereumAddressVerifier(address),
});

for (const token of ['dotnet-es256k-tree-export-issued.sd-jwt.txt', 'dotnet-es256k-tree-export-presented.sd-jwt.txt']) {
    try {
        const { payload, header } = await instanceForAddress(signerAddress).verify(read(token));

        if (header?.alg === 'ES256K' && payload.nonAscii === 'Möbius Straße' && payload.proofpack?.merkleTree?.leaves?.length === 21) {
            console.log('OK   ', token, '(ES256K, signer recovered from its address)');
        } else {
            fail(`${token}: verified, but not as expected (alg ${header?.alg})`);
        }
    } catch (e) {
        fail(`${token} was rejected with the right address: ${e.message}`);
    }

    try {
        await instanceForAddress('0x1111111111111111111111111111111111111111').verify(read(token));
        fail(`${token} was accepted for the wrong address`);
    } catch {
        console.log('OK   ', token, '(wrong address rejected)');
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
