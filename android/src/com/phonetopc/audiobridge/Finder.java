package com.phonetopc.audiobridge;

import java.net.DatagramPacket;
import java.net.DatagramSocket;
import java.net.InetAddress;
import java.net.InterfaceAddress;
import java.net.NetworkInterface;
import java.net.SocketTimeoutException;
import java.util.ArrayList;
import java.util.Enumeration;
import java.util.LinkedHashMap;
import java.util.List;
import java.util.Map;

/** Finds PCs running Audio Bridge on every network this phone is on, USB tethering included. */
final class Finder {
    private Finder() { }

    /** Broadcast addresses of all networks. Goes by interface, as apps don't see tethering as a "Network". */
    static List<InetAddress> broadcastTargets() {
        List<InetAddress> out = new ArrayList<>();
        try {
            Enumeration<NetworkInterface> ifs = NetworkInterface.getNetworkInterfaces();
            while (ifs != null && ifs.hasMoreElements()) {
                NetworkInterface ni = ifs.nextElement();
                try {
                    if (!ni.isUp() || ni.isLoopback()) continue;
                } catch (Exception e) {
                    continue;
                }
                for (InterfaceAddress ia : ni.getInterfaceAddresses()) {
                    InetAddress bc = ia.getBroadcast();
                    if (bc != null && !out.contains(bc)) out.add(bc);
                }
            }
        } catch (Exception ignored) {
        }
        try {
            out.add(InetAddress.getByName("255.255.255.255"));
        } catch (Exception ignored) {
        }
        return out;
    }

    /**
     * Searches for up to ms milliseconds, also asking address directly. Returns early when the PC
     * wantPc answers, or if that is null, when any PC at address does. Results are in order of arrival.
     */
    static List<Link.Found> search(byte[] phoneId, InetAddress address, byte[] wantPc, int ms) {
        Map<InetAddress, Link.Found> found = new LinkedHashMap<>();
        try (DatagramSocket s = new DatagramSocket()) {
            s.setBroadcast(true);
            s.setSoTimeout(250);
            byte[] q = Link.searchQuery(phoneId);
            byte[] buf = new byte[512];
            List<InetAddress> targets = broadcastTargets();
            if (address != null) targets.add(0, address);
            long end = System.nanoTime() + ms * 1000000L;
            int round = 0;
            while (System.nanoTime() < end) {
                if (round++ < 4) {
                    for (InetAddress t : targets) {
                        try {
                            s.send(new DatagramPacket(q, q.length, t, Link.PORT));
                        } catch (Exception ignored) {
                        }
                    }
                }
                try {
                    DatagramPacket p = new DatagramPacket(buf, buf.length);
                    s.receive(p);
                    Link.Found f = Link.Found.parse(buf, p.getLength(), p.getAddress());
                    if (f == null) continue;
                    found.put(f.address, f);
                    if (wantPc != null ? java.util.Arrays.equals(f.pcId, wantPc) : f.address.equals(address)) break;
                } catch (SocketTimeoutException ignored) {
                }
            }
        } catch (Exception ignored) {
        }
        return new ArrayList<>(found.values());
    }
}
