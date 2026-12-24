package com.phonetopc.audiobridge;

import java.math.BigInteger;
import java.net.DatagramPacket;
import java.net.DatagramSocket;
import java.net.InetAddress;
import java.net.SocketTimeoutException;
import java.nio.charset.StandardCharsets;
import java.security.GeneralSecurityException;
import java.security.KeyFactory;
import java.security.KeyPair;
import java.security.KeyPairGenerator;
import java.security.MessageDigest;
import java.security.interfaces.ECPublicKey;
import java.security.spec.ECGenParameterSpec;
import java.security.spec.ECPoint;
import java.security.spec.ECPublicKeySpec;
import java.util.Arrays;
import java.util.Locale;

import javax.crypto.KeyAgreement;

/**
 * Phone side of pairing: agrees on a secret key with the PC and works out the six digits that both
 * screens show. Blocking; call it from a background thread. Plain Java, see windows/Link.cs.
 */
final class Pairing implements AutoCloseable {
    static final int NO_ANSWER = -1, PENDING = 0, ALLOWED = 1, REJECTED = 2;
    private static final int PUB = 65, NONCE = 16;

    private final DatagramSocket socket;
    private final InetAddress pc;
    private final int port;
    private final byte[] phoneId;
    private byte[] reveal;

    byte[] pcId;
    byte[] master;
    String code;

    Pairing(InetAddress pc, int port, byte[] phoneId) throws java.io.IOException {
        this.pc = pc;
        this.port = port;
        this.phoneId = phoneId;
        socket = new DatagramSocket();
        socket.setSoTimeout(400);
    }

    /** Exchanges keys. True: code, pcId and master are set. False: the PC didn't answer. */
    boolean exchange(String phoneName) throws Exception {
        KeyPairGenerator gen = KeyPairGenerator.getInstance("EC");
        gen.initialize(new ECGenParameterSpec("secp256r1"));
        KeyPair mine = gen.generateKeyPair();
        byte[] pub = encode((ECPublicKey) mine.getPublic());

        byte[] name = phoneName.getBytes(StandardCharsets.UTF_8);
        byte[] r2 = ask(Link.concat(Link.ascii("PAP1"), phoneId, pub, Arrays.copyOf(name, Math.min(name.length, 60))), "PAP2", 5);
        if (r2 == null || r2.length < 4 + Link.ID + PUB + 32) return false;
        byte[] id = Arrays.copyOfRange(r2, 4, 12);
        byte[] pcPub = Arrays.copyOfRange(r2, 12, 12 + PUB);
        byte[] commit = Arrays.copyOfRange(r2, 77, 109);

        byte[] nonce = Link.random(NONCE);
        reveal = Link.concat(Link.ascii("PAP3"), phoneId, nonce);
        byte[] r4 = ask(reveal, "PAP4", 5);
        if (r4 == null || r4.length != 12 + NONCE) return false;
        byte[] pcNonce = Arrays.copyOfRange(r4, 12, 12 + NONCE);
        // The PC fixed its nonce before seeing ours; without this an eavesdropper could steer the code.
        if (!MessageDigest.isEqual(commit, Link.sha256(Link.ascii("AudioBridge commit"), pcPub, pub, pcNonce))) {
            throw new GeneralSecurityException("The PC's answer doesn't add up. Try again.");
        }

        byte[] transcript = Link.sha256(Link.ascii("AudioBridge pair"), phoneId, id, pub, pcPub, nonce, pcNonce);
        KeyAgreement ka = KeyAgreement.getInstance("ECDH");
        ka.init(mine.getPrivate());
        ka.doPhase(decode(pcPub, (ECPublicKey) mine.getPublic()), true);
        master = Link.sha256(ka.generateSecret(), transcript);
        byte[] h = Link.sha256(Link.ascii("AudioBridge code"), transcript);
        long v = ((h[0] & 0xffL) << 24 | (h[1] & 0xffL) << 16 | (h[2] & 0xffL) << 8 | (h[3] & 0xffL)) % 1000000;
        String s = String.format(Locale.US, "%06d", v);
        code = s.substring(0, 3) + " " + s.substring(3);
        pcId = id;
        return true;
    }

    /**
     * Keeps the PC informed and asks what the user chose there. Call it every few hundred ms.
     * confirmed: the user said on the phone that the codes match.
     */
    int poll(boolean confirmed) throws Exception {
        byte[] q = confirmed
                ? Link.concat(Link.ascii("PAP5"), phoneId, Link.derive(master, "phone ok", new byte[0], Link.MAC))
                : reveal;
        byte[] r = ask(q, confirmed ? "PAP6" : "PAP4", 1);
        if (r == null) return NO_ANSWER;
        if (!Link.isMagic(r, r.length, "PAP6")) return PENDING;
        if (r.length != 5 + Link.MAC) return NO_ANSWER;
        byte[] want = Link.derive(master, "pc status", new byte[]{r[4]}, Link.MAC);
        if (!MessageDigest.isEqual(want, Arrays.copyOfRange(r, 5, r.length))) return NO_ANSWER;
        return r[4];
    }

    /** Sends q until an answer starting with magic (or a "PAP6" status) arrives. */
    private byte[] ask(byte[] q, String magic, int tries) throws java.io.IOException {
        byte[] buf = new byte[512];
        for (int i = 0; i < tries; i++) {
            socket.send(new DatagramPacket(q, q.length, pc, port));
            try {
                while (true) {
                    DatagramPacket p = new DatagramPacket(buf, buf.length);
                    socket.receive(p);
                    if (!pc.equals(p.getAddress())) continue;
                    if (Link.isMagic(buf, p.getLength(), magic) || Link.isMagic(buf, p.getLength(), "PAP6")) {
                        return Arrays.copyOf(buf, p.getLength());
                    }
                }
            } catch (SocketTimeoutException e) {
                // ask again
            }
        }
        return null;
    }

    private static byte[] encode(ECPublicKey k) {
        byte[] out = new byte[PUB];
        out[0] = 4;
        put(k.getW().getAffineX(), out, 1);
        put(k.getW().getAffineY(), out, 33);
        return out;
    }

    /** 32 bytes, big-endian, padded with zeros. */
    private static void put(BigInteger v, byte[] out, int at) {
        byte[] b = v.toByteArray();
        int n = Math.min(b.length, 32);
        System.arraycopy(b, b.length - n, out, at + 32 - n, n);
    }

    private static java.security.PublicKey decode(byte[] p, ECPublicKey like) throws GeneralSecurityException {
        if (p[0] != 4) throw new GeneralSecurityException("bad public key");
        BigInteger x = new BigInteger(1, Arrays.copyOfRange(p, 1, 33));
        BigInteger y = new BigInteger(1, Arrays.copyOfRange(p, 33, 65));
        // y^2 = x^3 + ax + b: refuse points that aren't on the curve.
        BigInteger prime = ((java.security.spec.ECFieldFp) like.getParams().getCurve().getField()).getP();
        BigInteger rhs = x.pow(3).add(like.getParams().getCurve().getA().multiply(x)).add(like.getParams().getCurve().getB()).mod(prime);
        if (x.compareTo(prime) >= 0 || y.compareTo(prime) >= 0 || !y.multiply(y).mod(prime).equals(rhs)) {
            throw new GeneralSecurityException("bad public key");
        }
        return KeyFactory.getInstance("EC").generatePublic(new ECPublicKeySpec(new ECPoint(x, y), like.getParams()));
    }

    @Override
    public void close() {
        socket.close();
    }
}
