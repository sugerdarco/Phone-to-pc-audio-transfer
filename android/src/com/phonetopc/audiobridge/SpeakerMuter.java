package com.phonetopc.audiobridge;

import android.content.BroadcastReceiver;
import android.content.Context;
import android.content.Intent;
import android.content.IntentFilter;
import android.content.SharedPreferences;
import android.media.AudioAttributes;
import android.media.AudioDeviceCallback;
import android.media.AudioDeviceInfo;
import android.media.AudioManager;
import android.os.Build;
import android.os.Handler;

import java.util.HashSet;
import java.util.List;
import java.util.Set;

/**
 * Keeps the phone itself silent while it streams. Android captures the audio before the media volume
 * is applied, so the PC still gets the full signal.
 *
 * Android keeps a separate volume for the speaker, headphones, Bluetooth and so on, so this watches
 * for volume keys and for outputs being plugged in, and remembers each output's own volume. The
 * volumes are saved, so they can also be put back later (another output in use, or the app was killed).
 */
final class SpeakerMuter {
    private static final int CHECK_MS = 500;

    private final Context context;
    private final AudioManager audio;
    private final SharedPreferences saved;
    private final Handler main;
    private final Set<String> seen = new HashSet<>();
    private boolean active;

    private final Runnable check = new Runnable() {
        @Override
        public void run() {
            if (!active) return;
            silence();
            main.postDelayed(this, CHECK_MS);
        }
    };

    private final BroadcastReceiver volumeChanged = new BroadcastReceiver() {
        @Override
        public void onReceive(Context c, Intent i) {
            if (active) silence();
        }
    };

    private final AudioDeviceCallback devicesChanged = new AudioDeviceCallback() {
        @Override
        public void onAudioDevicesAdded(AudioDeviceInfo[] added) {
            if (active) silence();
        }

        @Override
        public void onAudioDevicesRemoved(AudioDeviceInfo[] removed) {
            if (active) silence();
        }
    };

    SpeakerMuter(Context context, Handler main) {
        this.context = context;
        this.main = main;
        audio = context.getSystemService(AudioManager.class);
        saved = context.getSharedPreferences("volumes", Context.MODE_PRIVATE);
    }

    void start() {
        if (active) return;
        active = true;
        seen.clear();
        silence();
        IntentFilter f = new IntentFilter("android.media.VOLUME_CHANGED_ACTION");
        if (Build.VERSION.SDK_INT >= 33) context.registerReceiver(volumeChanged, f, Context.RECEIVER_NOT_EXPORTED);
        else context.registerReceiver(volumeChanged, f);
        audio.registerAudioDeviceCallback(devicesChanged, main);
        main.postDelayed(check, CHECK_MS);
    }

    void stop() {
        if (!active) return;
        active = false;
        main.removeCallbacks(check);
        context.unregisterReceiver(volumeChanged);
        audio.unregisterAudioDeviceCallback(devicesChanged);
        restore();
    }

    private void silence() {
        try {
            int v = audio.getStreamVolume(AudioManager.STREAM_MUSIC);
            if (v <= 0) return;
            // Remember only the first volume seen per output; later ones are volume-key presses.
            String output = output();
            if (seen.add(output)) saved.edit().putInt(output, v).commit();
            audio.setStreamVolume(AudioManager.STREAM_MUSIC, 0, 0);
        } catch (RuntimeException ignored) {
            // e.g. Do Not Disturb forbids volume changes
        }
    }

    /** Puts back the volume of the output in use, if it is still muted by us. */
    void restore() {
        if (active) return;
        try {
            String output = output();
            int v = saved.getInt(output, 0);
            if (v <= 0) return;
            if (audio.getStreamVolume(AudioManager.STREAM_MUSIC) == 0) audio.setStreamVolume(AudioManager.STREAM_MUSIC, v, 0);
            saved.edit().remove(output).apply();
        } catch (RuntimeException ignored) {
        }
    }

    /** Names the output that media plays on now, e.g. "out2" for the speaker. */
    private String output() {
        if (Build.VERSION.SDK_INT >= 33) {
            List<AudioDeviceInfo> d = audio.getAudioDevicesForAttributes(
                    new AudioAttributes.Builder().setUsage(AudioAttributes.USAGE_MEDIA).build());
            if (!d.isEmpty()) return "out" + d.get(0).getType();
        }
        // Older Android: a connected Bluetooth, wired or USB output wins over the speaker.
        int best = AudioDeviceInfo.TYPE_BUILTIN_SPEAKER;
        for (AudioDeviceInfo d : audio.getDevices(AudioManager.GET_DEVICES_OUTPUTS)) {
            int t = d.getType();
            if (t == AudioDeviceInfo.TYPE_BLUETOOTH_A2DP) return "out" + t;
            if (t == AudioDeviceInfo.TYPE_WIRED_HEADPHONES || t == AudioDeviceInfo.TYPE_WIRED_HEADSET
                    || t == AudioDeviceInfo.TYPE_USB_HEADSET || t == AudioDeviceInfo.TYPE_USB_DEVICE) best = t;
        }
        return "out" + best;
    }
}
