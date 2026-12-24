package com.phonetopc.audiobridge;

import java.net.DatagramPacket;
import java.net.DatagramSocket;
import java.net.InetAddress;
import java.util.Collections;
import java.util.List;

/**
 * Runs the phone app's own networking classes on a desktop JVM against "linktest serve" (the PC app's
 * own code): search, pairing, encrypted audio with packet loss repair, and finding the PC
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

        // Starts with a wrong address: the link must find the PC by itself through searchTargets().
        startBadNetwork(port + 1, port);
        PcLink link = new PcLink(InetAddress.getByName("192.0.2.1"), port + 1, pcId, master, phoneId,
                System.currentTimeMillis() << 16, host(pc));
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
        System.out.println("target " + link.target());
        link.close();
        check(link.target().equals(pc), "found the PC at its new address");
        check(answering, "PC keep-alives verified");
        System.out.println("PHONE PASSED");
    }

    /** Relays between phone and PC but loses 8% of the packets, and everything for 1.3 s after 9 s. */
    private static void startBadNetwork(final int from, final int to) throws Exception {
        final DatagramSocket front = new DatagramSocket(from);
        final DatagramSocket back = new DatagramSocket();
        final InetAddress local = InetAddress.getByName("127.0.0.1");
        final java.net.SocketAddress[] phone = new java.net.SocketAddress[1];
        final long start = System.nanoTime();
        final java.util.Random rnd = new java.util.Random(4);
        for (int k = 0; k < 2; k++) {
            final boolean up = k == 0;
            Thread t = new Thread(new Runnable() {
                @Override
                public void run() {
                    byte[] b = new byte[2048];
                    try {
                        while (true) {
                            DatagramPacket p = new DatagramPacket(b, b.length);
                            (up ? front : back).receive(p);
                            if (up) phone[0] = p.getSocketAddress();
                            double t = (System.nanoTime() - start) / 1e9;
                            if (rnd.nextInt(100) < 8 || t > 9 && t < 10.3) continue;
                            if (up) back.send(new DatagramPacket(b, p.getLength(), local, to));
                            else front.send(new DatagramPacket(b, p.getLength(), phone[0]));
                        }
                    } catch (Exception e) {
                        System.out.println("relay stopped: " + e);
                    }
                }
            });
            t.setDaemon(true);
            t.start();
        }
    }

    private static PcLink.Host host(final InetAddress pc) {
        return new PcLink.Host() {
            @Override
            public List<InetAddress> searchTargets() {
                return Collections.singletonList(pc);
            }

            @Override
            public void onMediaKey(int key) {
            }
        };
    }

    private static void check(boolean ok, String what) {
        System.out.println((ok ? "  ok    " : "  FAIL  ") + what);
        if (!ok) System.exit(1);
    }
}
