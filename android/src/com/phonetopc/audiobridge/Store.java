package com.phonetopc.audiobridge;

import android.content.Context;
import android.content.SharedPreferences;
import android.util.Base64;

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
        prefs.edit().putString("lastPc", text(pcId)).putString("lastPcName", name).putString("host", address).apply();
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
