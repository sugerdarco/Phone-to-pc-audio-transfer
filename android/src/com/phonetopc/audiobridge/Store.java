package com.phonetopc.audiobridge;

import android.content.Context;
import android.content.SharedPreferences;
import android.util.Base64;

import java.util.ArrayList;
import java.util.Collections;
import java.util.Comparator;
import java.util.List;

/** Saved settings: this phone's identity and the PCs it is paired with (app-private storage). */
final class Store {
    final SharedPreferences prefs;

    Store(Context c) {
        prefs = c.getSharedPreferences("settings", Context.MODE_PRIVATE);
    }

    byte[] phoneId() {
        byte[] id = bytes("phoneId");
        if (id == null || id.length != Link.ID) {
            id = Link.random(Link.ID);
            prefs.edit().putString("phoneId", text(id)).commit();
        }
        return id;
    }

    /** Session numbers only grow, so the PC can tell a live stream from a recorded one. */
    long nextSession() {
        long s = Math.max(System.currentTimeMillis() << 16, prefs.getLong("session", 0) + 1);
        prefs.edit().putLong("session", s).commit();
        return s;
    }

    /** The key shared with this PC, or null if they aren't paired. */
    byte[] key(byte[] pcId) {
        return bytes("pc." + Link.hex(pcId));
    }

    void pair(byte[] pcId, byte[] key) {
        prefs.edit().putString("pc." + Link.hex(pcId), text(key)).commit();
    }

    byte[] lastPc() {
        return bytes("lastPc");
    }

    String lastPcName() {
        return prefs.getString("lastPcName", "the PC");
    }

    void setLastPc(byte[] pcId, String name, String address) {
        String hex = Link.hex(pcId);
        prefs.edit().putString("lastPc", text(pcId)).putString("lastPcName", name).putString("host", address)
                .putString("name." + hex, name).putString("address." + hex, address)
                .putLong("used." + hex, System.currentTimeMillis()).apply();
    }

    /** A PC this phone is paired with. */
    static final class SavedPc {
        final byte[] id;
        final String name;
        final String address;       // where it was last seen; may be empty
        final long used;

        SavedPc(byte[] id, String name, String address, long used) {
            this.id = id;
            this.name = name;
            this.address = address;
            this.used = used;
        }
    }

    /** All paired PCs, the most recently used first. */
    List<SavedPc> savedPcs() {
        keepLastPcDetails();
        List<SavedPc> out = new ArrayList<>();
        for (String key : prefs.getAll().keySet()) {
            if (!key.startsWith("pc.") || key.length() != 3 + 2 * Link.ID) continue;
            String hex = key.substring(3);
            byte[] id = new byte[Link.ID];
            for (int i = 0; i < id.length; i++) id[i] = (byte) Integer.parseInt(hex.substring(2 * i, 2 * i + 2), 16);
            out.add(new SavedPc(id, prefs.getString("name." + hex, "PC"), prefs.getString("address." + hex, ""),
                    prefs.getLong("used." + hex, 0)));
        }
        Collections.sort(out, new Comparator<SavedPc>() {
            @Override
            public int compare(SavedPc a, SavedPc b) {
                return Long.compare(b.used, a.used);
            }
        });
        return out;
    }

    /** Builds 6 and 7 saved name and address only for the last PC: file them under that PC. */
    private void keepLastPcDetails() {
        byte[] last = lastPc();
        if (last == null || prefs.contains("name." + Link.hex(last))) return;
        String hex = Link.hex(last);
        prefs.edit().putString("name." + hex, prefs.getString("lastPcName", "PC"))
                .putString("address." + hex, prefs.getString("host", ""))
                .putLong("used." + hex, System.currentTimeMillis()).commit();
    }

    /** Deletes the key and everything else known about this PC. */
    void forget(byte[] pcId) {
        String hex = Link.hex(pcId);
        SharedPreferences.Editor e = prefs.edit()
                .remove("pc." + hex).remove("name." + hex).remove("address." + hex).remove("used." + hex);
        byte[] last = lastPc();
        if (last != null && hex.equals(Link.hex(last))) e.remove("lastPc").remove("lastPcName").remove("host");
        e.commit();
    }

    /** Whether our Quick Settings tile is in use, so the app needn't offer it. */
    boolean tileAdded() {
        return prefs.getBoolean("tileAdded", false);
    }

    void setTileAdded(boolean added) {
        if (added != tileAdded()) prefs.edit().putBoolean("tileAdded", added).apply();
    }

    private byte[] bytes(String key) {
        String s = prefs.getString(key, null);
        try {
            return s == null ? null : Base64.decode(s, Base64.NO_WRAP);
        } catch (IllegalArgumentException e) {
            return null;
        }
    }

    private static String text(byte[] b) {
        return Base64.encodeToString(b, Base64.NO_WRAP);
    }
}
