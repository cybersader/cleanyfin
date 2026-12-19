import { createPrivateKey, createPublicKey, sign as nodeSign, verify as nodeVerify } from 'node:crypto';

/** An independent Ed25519 (the runtime's OpenSSL/BoringSSL) to compare against. */
export const reference = {
  publicKey(seed: Uint8Array): Uint8Array {
    const der = Buffer.concat([Buffer.from('302e020100300506032b657004220420', 'hex'), seed]);
    const jwk = createPrivateKey({ key: der, format: 'der', type: 'pkcs8' }).export({ format: 'jwk' });
    return new Uint8Array(Buffer.from(jwk.x!, 'base64url'));
  },
  sign(seed: Uint8Array, message: Uint8Array): Uint8Array {
    const der = Buffer.concat([Buffer.from('302e020100300506032b657004220420', 'hex'), seed]);
    return new Uint8Array(nodeSign(null, message, createPrivateKey({ key: der, format: 'der', type: 'pkcs8' })));
  },
  verify(publicKey: Uint8Array, message: Uint8Array, signature: Uint8Array): boolean {
    const der = Buffer.concat([Buffer.from('302a300506032b6570032100', 'hex'), publicKey]);
    return nodeVerify(null, message, createPublicKey({ key: der, format: 'der', type: 'spki' }), signature);
  },
};
