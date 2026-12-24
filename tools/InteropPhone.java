package com.phonetopc.audiobridge;

import java.net.InetAddress;
import java.util.ArrayList;
import java.util.Collections;
import java.util.List;

/**
 * Runs the phone app's own networking classes on a desktop JVM against "linktest serve" (the PC app's
 * own code): search, pairing, encrypted audio with packet loss repair, media keys, and finding the PC
 * again at a new address. Usage: java InteropPhone port seconds
 */
public final class InteropPhone {
    public static void main(String[] args) throws Exception {
        final int port = Integer.parseInt(args[0]);
        double seconds = Double.parseDouble(args[1]);
        final InetAddress pc = InetAddress.getByName("127.0.0.1");
        byte[] phoneId = Link.random(Link.ID);

        byte[] pcId, master;
        try (Pairing p = new Pairing(pc, port, phoneId)) {
            boolean answered = false;
            for (int i = 0; i < 10 && !answered; i++) answered = p.exchange("Interop phone é");
            check(answered, "PC answered pairing");
            System.out.println("CODE " + p.code);
            int r = Pairing.PENDING;
            for (int i = 0; i < 20 && r != Pairing.ALLOWED; i++) {
                r = p.poll(true);
                Thread.sleep(100);
            }
            check(r == Pairing.ALLOWED, "pairing allowed");
            pcId = p.pcId;
            master = p.master;
        }

        final List<Integer> keys = Collections.synchronizedList(new ArrayList<Integer>());
        // Starts with a wrong address: the link must find the PC by itself through searchTargets().
        PcLink link = new PcLink(InetAddress.getByName("192.0.2.1"), port, pcId, master, phoneId,
                System.currentTimeMillis() << 16, host(pc, keys));
        link.start();
        byte[] chunk = new byte[Link.CHUNK];
        long start = System.nanoTime();
        for (int seq = 0; seq * 0.0025 < seconds; seq++) {
            for (int k = 0; k < 120; k++) {
                short v = (short) (Math.sin(2 * Math.PI * 440 * ((seq * 120L + k) % 48000) / 48000) * 6000);
                chunk[k * 4] = chunk[k * 4 + 2] = (byte) v;
                chunk[k * 4 + 1] = chunk[k * 4 + 3] = (byte) (v >> 8);
            }
            link.send(chunk);
            long wait = start + (seq + 1) * 2500000L - System.nanoTime();
            if (wait > 1000000) Thread.sleep(wait / 1000000);
        }
        boolean answering = link.answering();
        System.out.println("target " + link.target() + ", media keys " + keys);
        link.close();
        check(link.target().equals(pc), "found the PC at its new address");
        check(answering, "PC keep-alives verified");
        check(keys.size() == 1 && keys.get(0) == 2, "media key arrived exactly once");
        System.out.println("PHONE PASSED");
    }

    private static PcLink.Host host(final InetAddress pc, final List<Integer> keys) {
        return new PcLink.Host() {
            @Override
            public List<InetAddress> searchTargets() {
                return Collections.singletonList(pc);
            }

            @Override
            public void onMediaKey(int key) {
                keys.add(key);
            }
        };
    }

    private static void check(boolean ok, String what) {
        System.out.println((ok ? "  ok    " : "  FAIL  ") + what);
        if (!ok) System.exit(1);
    }
}
