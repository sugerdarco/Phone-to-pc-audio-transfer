package com.phonetopc.audiobridge;

import java.io.ByteArrayOutputStream;
import java.net.InetAddress;
import java.nio.ByteBuffer;
import java.nio.ByteOrder;
import java.nio.charset.StandardCharsets;
import java.security.GeneralSecurityException;
import java.security.MessageDigest;
import java.security.SecureRandom;
import java.util.Arrays;

import javax.crypto.Cipher;
import javax.crypto.Mac;
import javax.crypto.spec.IvParameterSpec;
import javax.crypto.spec.SecretKeySpec;

/**
 * Packet formats and encryption. The formats are described in windows/Link.cs; keep both in step.
 * Plain Java (no Android classes) so tools/InteropPhone.java can test it against the Windows code.
 */
final class Link {
    static final int PORT = 45999;
    static final int CHUNK = 480;               // 2.5 ms of 48 kHz stereo 16-bit
    static final int HEADER = 24;
    static final int PLAIN = 2 * CHUNK;
    static final int MAC = 16;
    static final int AUDIO = HEADER + PLAIN + MAC;
    static final int ID = 8;

    private Link() { }

    static byte[] random(int n) {
        byte[] b = new byte[n];
        new SecureRandom().nextBytes(b);
        return b;
    }

    static byte[] ascii(String s) {
        return s.getBytes(StandardCharsets.US_ASCII);
    }

    static byte[] concat(byte[]... parts) {
        ByteArrayOutputStream out = new ByteArrayOutputStream();
        for (byte[] p : parts) out.write(p, 0, p.length);
        return out.toByteArray();
    }

    static boolean isMagic(byte[] b, int n, String magic) {
        if (n < magic.length()) return false;
        for (int i = 0; i < magic.length(); i++) if (b[i] != magic.charAt(i)) return false;
        return true;
    }

    static byte[] sha256(byte[]... parts) throws GeneralSecurityException {
        return MessageDigest.getInstance("SHA-256").digest(concat(parts));
    }

    static Mac hmac(byte[] key) throws GeneralSecurityException {
        Mac m = Mac.getInstance("HmacSHA256");
        m.init(new SecretKeySpec(key, "HmacSHA256"));
        return m;
    }

    /** HMAC-SHA256 of label and data, cut to n bytes. */
    static byte[] derive(byte[] key, String label, byte[] data, int n) throws GeneralSecurityException {
        return Arrays.copyOf(hmac(key).doFinal(concat(ascii(label), data)), n);
    }

    static byte[] searchQuery(byte[] phoneId) {
        return concat(ascii("PAUD3"), phoneId);
    }

    static String hex(byte[] b) {
        StringBuilder sb = new StringBuilder();
        for (byte x : b) sb.append(Character.forDigit((x >> 4) & 15, 16)).append(Character.forDigit(x & 15, 16));
        return sb.toString();
    }

    /** A PC that answered a search. */
    static final class Found {
        final InetAddress address;
        final byte[] pcId;
        final boolean paired;
        final String name;

        private Found(InetAddress address, byte[] pcId, boolean paired, String name) {
            this.address = address;
            this.pcId = pcId;
            this.paired = paired;
            this.name = name;
        }

        /** Null if this isn't a search answer. */
        static Found parse(byte[] b, int n, InetAddress from) {
            if (!isMagic(b, n, "PAUI") || n < 4 + ID + 1) return null;
            return new Found(from, Arrays.copyOfRange(b, 4, 4 + ID), b[4 + ID] == 1,
                    new String(b, 5 + ID, n - 5 - ID, StandardCharsets.UTF_8));
        }
    }

    /** Encrypts and signs audio packets. Not thread-safe: use one per thread. */
    static final class Sealer {
        private final byte[] header = new byte[HEADER];
        private final byte[] iv = new byte[16];
        private final byte[] fullMac = new byte[32];
        private final SecretKeySpec aesKey;
        private final Cipher cipher;
        private final Mac mac;

        Sealer(byte[] master, byte[] phoneId, long session) throws GeneralSecurityException {
            ByteBuffer.wrap(header).order(ByteOrder.LITTLE_ENDIAN).put(ascii("PAU3")).put(phoneId).putLong(session);
            aesKey = new SecretKeySpec(derive(master, "audio key", new byte[0], 16), "AES");
            cipher = Cipher.getInstance("AES/CTR/NoPadding");
            mac = hmac(derive(master, "audio mac", new byte[0], 32));
        }

        /** plain: the chunk of seq, then the chunk of seq - 8 or, if lean, of seq + 1. out: AUDIO bytes. */
        void seal(int seq, byte[] plain, boolean lean, byte[] out) throws GeneralSecurityException {
            header[3] = (byte) (lean ? '4' : '3');
            iv[12] = (byte) (lean ? 1 : 0);                 // the two kinds must never share a keystream
            header[20] = (byte) seq;
            header[21] = (byte) (seq >>> 8);
            header[22] = (byte) (seq >>> 16);
            header[23] = (byte) (seq >>> 24);
            System.arraycopy(header, 0, out, 0, HEADER);
            System.arraycopy(header, 12, iv, 0, 12);        // session | seq | block counter 0
            cipher.init(Cipher.ENCRYPT_MODE, aesKey, new IvParameterSpec(iv));
            cipher.doFinal(plain, 0, PLAIN, out, HEADER);
            mac.update(out, 0, HEADER + PLAIN);
            mac.doFinal(fullMac, 0);
            System.arraycopy(fullMac, 0, out, HEADER + PLAIN, MAC);
        }
    }

    /** Checks messages from the PC; forged, replayed and foreign ones are refused. */
    static final class ControlOpener {
        static final int PAYLOAD = 21;
        private final Mac mac;
        private final long session;
        private long lastCounter;

        ControlOpener(byte[] master, long session) throws GeneralSecurityException {
            mac = hmac(derive(master, "control mac", new byte[0], 32));
            this.session = session;
        }

        /** The message type (payload is at b[PAYLOAD .. n - MAC)), or 0 if it isn't genuine. */
        char open(byte[] b, int n) {
            if (!isMagic(b, n, "PAC3") || n < PAYLOAD + MAC) return 0;
            int body = n - MAC;
            mac.update(b, 0, body);
            byte[] want = Arrays.copyOf(mac.doFinal(), MAC);
            if (!MessageDigest.isEqual(want, Arrays.copyOfRange(b, body, n))) return 0;
            ByteBuffer m = ByteBuffer.wrap(b).order(ByteOrder.LITTLE_ENDIAN);
            long counter = m.getLong(12);
            if (m.getLong(4) != session || counter <= lastCounter) return 0;
            lastCounter = counter;
            return (char) b[20];
        }
    }
}
