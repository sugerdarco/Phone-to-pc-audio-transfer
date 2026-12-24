package com.phonetopc.audiobridge;

import java.io.IOException;
import java.net.DatagramPacket;
import java.net.DatagramSocket;
import java.net.InetAddress;
import java.net.SocketTimeoutException;
import java.nio.ByteBuffer;
import java.nio.ByteOrder;
import java.security.GeneralSecurityException;
import java.util.Arrays;
import java.util.List;

/**
 * One streaming session to a paired PC: sends encrypted audio, answers resend requests and media
 * keys, and looks for the PC again (new address, other network) whenever it stops answering.
 * Plain Java, so tools/InteropPhone.java can run it against the Windows receiver.
 */
final class PcLink {
    interface Host {
        /** Addresses to search, usually the broadcast address of every network. */
        List<InetAddress> searchTargets();

        /** The user pressed a media button on the PC: 1 play/pause, 2 next, 3 previous. */
        void onMediaKey(int key);
    }

    private static final int REDUNDANCY = 8;        // each packet also carries the chunk from 20 ms earlier
    private static final int HISTORY = 4096;        // 10.24 s kept for resend requests (power of two)
    private static final int LOST_AFTER_MS = 2500;  // the PC normally answers every second
    private static final int SEARCH_EVERY_MS = 2000;

    private final byte[] pcId;
    private final byte[] phoneId;
    private final int port;
    private final Host host;
    private final Link.Sealer sealer;
    private final Link.Sealer resendSealer;
    private final Link.ControlOpener opener;

    private final byte[][] history = new byte[HISTORY][Link.CHUNK];
    private final byte[] plain = new byte[Link.PLAIN];
    private final byte[] packet = new byte[Link.AUDIO];
    private int nextSeq;                            // guarded by history
    private boolean half;                           // lean: the first of two chunks is waiting in plain
    private volatile boolean lean;                  // two new chunks per packet, no second copies
    private volatile boolean leanKnown;             // the PC understands such packets (from build 12 on)

    private volatile DatagramSocket socket;
    private volatile InetAddress target;
    private volatile boolean open = true;
    private volatile long lastContact;              // ms, System.nanoTime based
    private volatile boolean everAnswered;
    private volatile boolean forgotten;
    private volatile boolean sendFailing;
    private long failingSince;
    private Thread listener;

    PcLink(InetAddress target, int port, byte[] pcId, byte[] master, byte[] phoneId, long session, Host host)
            throws GeneralSecurityException, IOException {
        this.target = target;
        this.port = port;
        this.pcId = pcId;
        this.phoneId = phoneId;
        this.host = host;
        sealer = new Link.Sealer(master, phoneId, session);
        resendSealer = new Link.Sealer(master, phoneId, session);
        opener = new Link.ControlOpener(master, session);
        socket = newSocket();
        lastContact = now();
    }

    private static long now() {
        return System.nanoTime() / 1000000;
    }

    private static DatagramSocket newSocket() throws IOException {
        DatagramSocket s = new DatagramSocket();
        s.setBroadcast(true);
        s.setSoTimeout(500);
        s.setSendBufferSize(256 * 1024);
        s.setReceiveBufferSize(64 * 1024);
        try {
            s.setTrafficClass(0xB8);                // DSCP EF: ask Wi-Fi for voice-priority queueing
        } catch (IOException ignored) {
        }
        return s;
    }

    void start() {
        listener = new Thread(new Runnable() {
            @Override
            public void run() {
                listen();
            }
        }, "pc-listener");
        listener.setDaemon(true);
        listener.start();
    }

    void close() {
        open = false;
        socket.close();
        Thread t = listener;
        if (t != null) {
            try { t.join(1000); } catch (InterruptedException ignored) { }
        }
        socket.close();                             // in case it was replaced meanwhile
    }

    InetAddress target() { return target; }

    boolean answering() { return everAnswered && now() - lastContact < LOST_AFTER_MS; }

    /** The PC answers searches but no longer knows this phone. */
    boolean forgotten() { return forgotten && !answering(); }

    boolean networkDown() { return sendFailing; }

    /** Sends the next 2.5 ms of audio. Network trouble is not an error: audio goes on when it returns. */
    void send(byte[] chunk) throws GeneralSecurityException {
        synchronized (history) {
            int seq = nextSeq;
            System.arraycopy(chunk, 0, history[seq & (HISTORY - 1)], 0, Link.CHUNK);
            nextSeq = seq + 1;
            if (half) {
                half = false;
                System.arraycopy(chunk, 0, plain, Link.CHUNK, Link.CHUNK);
                sealer.seal(seq - 1, plain, true, packet);
            } else {
                System.arraycopy(chunk, 0, plain, 0, Link.CHUNK);
                if (lean) {
                    half = true;
                    return;
                }
                System.arraycopy(history[(seq - REDUNDANCY) & (HISTORY - 1)], 0, plain, Link.CHUNK, Link.CHUNK);
                sealer.seal(seq, plain, false, packet);
            }
        }
        try {
            socket.send(new DatagramPacket(packet, packet.length, target, port));
            sendFailing = false;
        } catch (Exception e) {
            long t = now();
            if (!sendFailing) {
                sendFailing = true;
                failingSince = t;
            } else if (open && t - failingSince > 1000) {
                // A socket can stay tied to a network that is gone: start with a fresh one.
                failingSince = t;
                try {
                    DatagramSocket old = socket;
                    socket = newSocket();
                    old.close();
                } catch (IOException ignored) {
                }
            }
        }
    }

    private void listen() {
        byte[] in = new byte[2048];
        long lastSearch = 0;
        int lastKeyId = 0;
        while (open) {
            long t = now();
            if (t - lastContact > LOST_AFTER_MS && t - lastSearch > SEARCH_EVERY_MS) {
                lastSearch = t;
                search();
            }
            DatagramSocket s = socket;
            DatagramPacket rx = new DatagramPacket(in, in.length);
            try {
                s.receive(rx);
            } catch (SocketTimeoutException e) {
                continue;
            } catch (IOException e) {
                try { Thread.sleep(50); } catch (InterruptedException ignored) { }
                continue;                           // closed, or replaced by send()
            }
            int n = rx.getLength();
            char type = opener.open(in, n);
            if (type != 0) {
                lastContact = now();
                everAnswered = true;
                forgotten = false;
                ByteBuffer m = ByteBuffer.wrap(in, 0, n).order(ByteOrder.LITTLE_ENDIAN);
                int payload = n - Link.MAC - Link.ControlOpener.PAYLOAD;
                if (type == 'N' && payload >= 2) resend(m, payload);
                if (type == 'L' && payload >= 1) {
                    leanKnown = true;
                    lean = in[Link.ControlOpener.PAYLOAD] == 1;
                }
                if (type == 'M' && payload >= 5) {
                    int id = m.getInt(Link.ControlOpener.PAYLOAD);      // the PC sends each press three times
                    if (id != lastKeyId) {
                        lastKeyId = id;
                        host.onMediaKey(in[Link.ControlOpener.PAYLOAD + 4]);
                    }
                }
                continue;
            }
            Link.Found f = Link.Found.parse(in, n, rx.getAddress());
            if (f != null && Arrays.equals(f.pcId, pcId) && !answering()) {
                forgotten = !f.paired;
                target = f.address;
            }
        }
    }

    private void resend(ByteBuffer m, int payload) {
        int at = Link.ControlOpener.PAYLOAD;
        int count = Math.min(m.getShort(at) & 0xffff, (payload - 2) / 4);
        byte[] p = new byte[Link.PLAIN];
        byte[] out = new byte[Link.AUDIO];
        int done = -1;                              // last chunk already sent along with the one before
        for (int i = 0; i < count; i++) {
            int seq = m.getInt(at + 2 + 4 * i);
            if (seq < 0 || seq == done) continue;
            boolean pair;
            synchronized (history) {
                int age = nextSeq - 1 - seq;
                if (age < 0 || age >= HISTORY - 16) continue;    // too old (or bogus)
                pair = leanKnown && i + 1 < count && m.getInt(at + 6 + 4 * i) == seq + 1 && age >= 1;
                System.arraycopy(history[seq & (HISTORY - 1)], 0, p, 0, Link.CHUNK);
                System.arraycopy(history[(pair ? seq + 1 : seq - REDUNDANCY) & (HISTORY - 1)], 0, p, Link.CHUNK, Link.CHUNK);
            }
            if (pair) done = seq + 1;
            try {
                resendSealer.seal(seq, p, pair, out);
                socket.send(new DatagramPacket(out, out.length, target, port));
            } catch (Exception ignored) {
                // the PC asks again
            }
        }
    }

    private void search() {
        byte[] q = Link.searchQuery(phoneId);
        sendTo(q, target);
        for (InetAddress a : host.searchTargets()) sendTo(q, a);
    }

    private void sendTo(byte[] q, InetAddress a) {
        try {
            socket.send(new DatagramPacket(q, q.length, a, port));
        } catch (Exception ignored) {
            // that network isn't reachable right now
        }
    }
}
