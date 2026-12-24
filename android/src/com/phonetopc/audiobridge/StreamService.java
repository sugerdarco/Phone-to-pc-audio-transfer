package com.phonetopc.audiobridge;

import android.app.Notification;
import android.app.NotificationChannel;
import android.app.NotificationManager;
import android.app.PendingIntent;
import android.app.Service;
import android.content.Intent;
import android.content.pm.ServiceInfo;
import android.graphics.drawable.Icon;
import android.media.AudioAttributes;
import android.media.AudioFormat;
import android.media.AudioManager;
import android.media.AudioPlaybackCaptureConfiguration;
import android.media.AudioRecord;
import android.media.MediaRecorder;
import android.media.projection.MediaProjection;
import android.media.projection.MediaProjectionManager;
import android.net.wifi.WifiManager;
import android.os.Build;
import android.os.Handler;
import android.os.IBinder;
import android.os.Looper;
import android.os.PowerManager;
import android.os.Process;
import android.view.KeyEvent;

import java.net.InetAddress;
import java.util.List;

/**
 * Captures phone audio (or the mic) and streams it to the paired PC, uncompressed and encrypted
 * (Wi-Fi, hotspot or USB tethering). PcLink does the networking.
 */
public class StreamService extends Service {
    public static final String ACTION_START = "com.phonetopc.audiobridge.START";
    public static final String ACTION_STOP = "com.phonetopc.audiobridge.STOP";
    public static final String EXTRA_HOST = "host";
    public static final String EXTRA_PC = "pc";
    public static final String EXTRA_MIC = "mic";
    public static final String EXTRA_MUTE = "mute";
    public static final String EXTRA_RESULT_CODE = "resultCode";
    public static final String EXTRA_RESULT_DATA = "resultData";

    private static final int SAMPLE_RATE = 48000;

    private static final String CHANNEL_ID = "stream";
    private static final int NOTIFICATION_ID = 1;

    /** Read by the activity to show live state. */
    public static volatile boolean running;
    public static volatile String status = "Idle";

    private final Handler main = new Handler(Looper.getMainLooper());
    private volatile boolean active;
    private Thread worker;
    private MediaProjection projection;
    private PowerManager.WakeLock wakeLock;
    private WifiManager.WifiLock wifiLock;
    private WifiManager.WifiLock wifiPerfLock;
    private String host = "";
    private String pcName = "the PC";
    private SpeakerMuter muter;

    @Override
    public IBinder onBind(Intent intent) {
        return null;
    }

    @Override
    public int onStartCommand(Intent intent, int flags, int startId) {
        if (intent == null || !ACTION_START.equals(intent.getAction())) {
            shutdown("Stopped");
            return START_NOT_STICKY;
        }
        stopWorker();

        Store store = new Store(this);
        host = intent.getStringExtra(EXTRA_HOST);
        pcName = store.lastPcName();
        final byte[] pcId = intent.getByteArrayExtra(EXTRA_PC);
        final byte[] key = pcId == null ? null : store.key(pcId);
        boolean mic = intent.getBooleanExtra(EXTRA_MIC, false);
        boolean muteSpeaker = intent.getBooleanExtra(EXTRA_MUTE, true) && !mic;
        int resultCode = intent.getIntExtra(EXTRA_RESULT_CODE, 0);
        Intent resultData = Build.VERSION.SDK_INT >= 33
                ? intent.getParcelableExtra(EXTRA_RESULT_DATA, Intent.class)
                : intent.<Intent>getParcelableExtra(EXTRA_RESULT_DATA);

        // Android 14+: must be in the foreground with the right type BEFORE getMediaProjection().
        Notification n = buildNotification("Connecting to " + pcName + "…");
        try {
            if (mic) {
                startForeground(NOTIFICATION_ID, n, ServiceInfo.FOREGROUND_SERVICE_TYPE_MICROPHONE);
            } else {
                try {
                    startForeground(NOTIFICATION_ID, n, ServiceInfo.FOREGROUND_SERVICE_TYPE_MEDIA_PROJECTION
                            | ServiceInfo.FOREGROUND_SERVICE_TYPE_MICROPHONE);
                } catch (RuntimeException e) {
                    startForeground(NOTIFICATION_ID, n, ServiceInfo.FOREGROUND_SERVICE_TYPE_MEDIA_PROJECTION);
                }
            }
        } catch (RuntimeException e) {
            shutdown("Could not start: " + e.getMessage());
            return START_NOT_STICKY;
        }

        if (key == null || host == null) {
            shutdown("Not paired with this PC yet");
            return START_NOT_STICKY;
        }
        if (!mic) {
            if (resultData == null) {
                shutdown("Capture permission missing");
                return START_NOT_STICKY;
            }
            MediaProjectionManager mpm = getSystemService(MediaProjectionManager.class);
            try {
                projection = mpm.getMediaProjection(resultCode, resultData);
            } catch (RuntimeException e) {
                projection = null;
            }
            if (projection == null) {
                shutdown("Could not start audio capture");
                return START_NOT_STICKY;
            }
            final MediaProjection mine = projection;
            projection.registerCallback(new MediaProjection.Callback() {
                @Override
                public void onStop() {
                    // Ignore if we stopped it ourselves or a newer session replaced it.
                    if (projection == mine) shutdown("Capture ended by the system");
                }
            }, main);
        }

        acquireLocks();
        if (muteSpeaker) {
            muter = new SpeakerMuter(this, main);
            muter.start();
        }
        running = true;
        active = true;
        status = "Starting…";
        final boolean useMic = mic;
        final byte[] phoneId = store.phoneId();
        final long session = store.nextSession();
        worker = new Thread(new Runnable() {
            @Override
            public void run() {
                streamLoop(pcId, key, phoneId, session, useMic);
            }
        }, "audio-stream");
        worker.start();
        return START_NOT_STICKY;
    }

    private void streamLoop(byte[] pcId, byte[] key, byte[] phoneId, long session, boolean mic) {
        Process.setThreadPriority(Process.THREAD_PRIORITY_URGENT_AUDIO);
        AudioRecord rec = null;
        PcLink link = null;
        String endStatus = null;
        try {
            AudioFormat fmt = new AudioFormat.Builder()
                    .setEncoding(AudioFormat.ENCODING_PCM_16BIT)
                    .setSampleRate(SAMPLE_RATE)
                    .setChannelMask(AudioFormat.CHANNEL_IN_STEREO)
                    .build();
            int minBuf = AudioRecord.getMinBufferSize(SAMPLE_RATE, AudioFormat.CHANNEL_IN_STEREO,
                    AudioFormat.ENCODING_PCM_16BIT);
            int bufSize = Math.max(minBuf * 4, SAMPLE_RATE * 4 / 10); // >= 100 ms so a busy CPU never drops audio

            AudioRecord.Builder b = new AudioRecord.Builder().setAudioFormat(fmt).setBufferSizeInBytes(bufSize);
            if (mic) {
                b.setAudioSource(MediaRecorder.AudioSource.MIC);
            } else {
                AudioPlaybackCaptureConfiguration cfg = new AudioPlaybackCaptureConfiguration.Builder(projection)
                        .addMatchingUsage(AudioAttributes.USAGE_MEDIA)
                        .addMatchingUsage(AudioAttributes.USAGE_GAME)
                        .addMatchingUsage(AudioAttributes.USAGE_UNKNOWN)
                        .build();
                b.setAudioPlaybackCaptureConfig(cfg);
            }
            rec = b.build();
            if (rec.getState() != AudioRecord.STATE_INITIALIZED) {
                throw new IllegalStateException("audio recorder did not initialize");
            }

            link = new PcLink(InetAddress.getByName(host), Link.PORT, pcId, key, phoneId, session, new PcLink.Host() {
                @Override
                public List<InetAddress> searchTargets() {
                    return Finder.broadcastTargets();
                }

                @Override
                public void onMediaKey(int key) {
                    pressMediaKey(key);
                }
            });
            link.start();

            rec.startRecording();
            byte[] chunk = new byte[Link.CHUNK];
            long chunks = 0;
            long lastReport = System.nanoTime();
            String label = mic ? "microphone" : "phone audio";
            status = "Connecting to " + pcName + "…";
            updateNotification("Streaming " + label + " to " + pcName);

            while (active) {
                int got = 0;
                while (got < chunk.length && active) {
                    int n = rec.read(chunk, got, chunk.length - got, AudioRecord.READ_BLOCKING);
                    if (n < 0) throw new IllegalStateException("audio read error " + n);
                    got += n;
                }
                if (!active) break;
                link.send(chunk);
                chunks++;
                long now = System.nanoTime();
                if (now - lastReport >= 1_000_000_000L) {
                    long kbps = chunks * Link.AUDIO * 8 * 1_000_000L / (now - lastReport);
                    if (link.answering()) status = "✓ " + pcName + " is playing " + label + "  ·  " + kbps + " kbit/s";
                    else if (link.forgotten()) status = pcName + " no longer knows this phone. Tap Stop, then Start, to pair again.";
                    else if (link.networkDown()) status = "No network. Audio continues as soon as Wi-Fi or USB is back.";
                    else status = "Looking for " + pcName + "… Is Audio Bridge open on the PC? " +
                                "If it is, click “Allow through Windows Firewall” there.";
                    chunks = 0;
                    lastReport = now;
                }
            }
        } catch (Exception e) {
            endStatus = "Error: " + e.getMessage();
        } finally {
            if (rec != null) {
                try { rec.stop(); } catch (Exception ignored) { }
                rec.release();
            }
            if (link != null) link.close();
        }
        if (endStatus != null) {
            final String s = endStatus;
            final Thread me = Thread.currentThread();
            main.post(new Runnable() {
                @Override
                public void run() {
                    if (worker == me) shutdown(s);
                }
            });
        }
    }

    /** Same effect as the buttons on a headset: reaches whichever music app is in use. */
    private void pressMediaKey(int key) {
        int code = key == 1 ? KeyEvent.KEYCODE_MEDIA_PLAY_PAUSE
                : key == 2 ? KeyEvent.KEYCODE_MEDIA_NEXT
                : key == 3 ? KeyEvent.KEYCODE_MEDIA_PREVIOUS : 0;
        if (code == 0) return;
        AudioManager am = getSystemService(AudioManager.class);
        am.dispatchMediaKeyEvent(new KeyEvent(KeyEvent.ACTION_DOWN, code));
        am.dispatchMediaKeyEvent(new KeyEvent(KeyEvent.ACTION_UP, code));
    }

    private void stopWorker() {
        active = false;
        Thread t = worker;
        worker = null;
        if (t != null && t != Thread.currentThread()) {
            try { t.join(1000); } catch (InterruptedException ignored) { }
        }
        MediaProjection p = projection;
        projection = null;
        if (p != null) {
            try { p.stop(); } catch (Exception ignored) { }
        }
        releaseLocks();
        if (muter != null) muter.stop();
        muter = null;
    }

    private void shutdown(String finalStatus) {
        stopWorker();
        running = false;
        status = finalStatus;
        stopForeground(STOP_FOREGROUND_REMOVE);
        stopSelf();
    }

    @Override
    public void onDestroy() {
        stopWorker();
        running = false;
        super.onDestroy();
    }

    private void acquireLocks() {
        PowerManager pm = getSystemService(PowerManager.class);
        wakeLock = pm.newWakeLock(PowerManager.PARTIAL_WAKE_LOCK, "AudioBridge:stream");
        wakeLock.setReferenceCounted(false);
        wakeLock.acquire(12 * 60 * 60 * 1000L);
        WifiManager wm = (WifiManager) getApplicationContext().getSystemService(WIFI_SERVICE);
        if (wm != null) {
            // Low-latency lock works while the screen is on; high-perf keeps Wi-Fi power-save
            // (which delivers audio in bursts) off with the screen off on phones that honor it.
            wifiLock = wm.createWifiLock(WifiManager.WIFI_MODE_FULL_LOW_LATENCY, "AudioBridge:wifi");
            wifiLock.setReferenceCounted(false);
            wifiLock.acquire();
            try {
                wifiPerfLock = wm.createWifiLock(WifiManager.WIFI_MODE_FULL_HIGH_PERF, "AudioBridge:wifi-perf");
                wifiPerfLock.setReferenceCounted(false);
                wifiPerfLock.acquire();
            } catch (Exception ignored) {
                wifiPerfLock = null;
            }
        }
    }

    private void releaseLocks() {
        if (wakeLock != null && wakeLock.isHeld()) wakeLock.release();
        wakeLock = null;
        if (wifiLock != null && wifiLock.isHeld()) wifiLock.release();
        wifiLock = null;
        if (wifiPerfLock != null && wifiPerfLock.isHeld()) wifiPerfLock.release();
        wifiPerfLock = null;
    }

    private Notification buildNotification(String text) {
        NotificationManager nm = getSystemService(NotificationManager.class);
        if (nm.getNotificationChannel(CHANNEL_ID) == null) {
            NotificationChannel ch = new NotificationChannel(CHANNEL_ID, "Audio streaming",
                    NotificationManager.IMPORTANCE_LOW);
            ch.setShowBadge(false);
            nm.createNotificationChannel(ch);
        }
        PendingIntent open = PendingIntent.getActivity(this, 0,
                new Intent(this, MainActivity.class).addFlags(Intent.FLAG_ACTIVITY_SINGLE_TOP),
                PendingIntent.FLAG_IMMUTABLE | PendingIntent.FLAG_UPDATE_CURRENT);
        PendingIntent stop = PendingIntent.getService(this, 1,
                new Intent(this, StreamService.class).setAction(ACTION_STOP),
                PendingIntent.FLAG_IMMUTABLE | PendingIntent.FLAG_UPDATE_CURRENT);
        Notification.Builder nb = new Notification.Builder(this, CHANNEL_ID)
                .setSmallIcon(R.drawable.ic_stat)
                .setContentTitle("Audio Bridge")
                .setContentText(text)
                .setContentIntent(open)
                .setOngoing(true)
                .setOnlyAlertOnce(true)
                .setCategory(Notification.CATEGORY_SERVICE)
                .addAction(new Notification.Action.Builder(
                        Icon.createWithResource(this, R.drawable.ic_stat), "Stop", stop).build());
        if (Build.VERSION.SDK_INT >= 31) {
            nb.setForegroundServiceBehavior(Notification.FOREGROUND_SERVICE_IMMEDIATE);
        }
        return nb.build();
    }

    private void updateNotification(String text) {
        if (!active) return;
        getSystemService(NotificationManager.class).notify(NOTIFICATION_ID, buildNotification(text));
    }
}
