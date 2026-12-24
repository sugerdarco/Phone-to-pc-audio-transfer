package com.phonetopc.audiobridge;

import android.Manifest;
import android.app.Activity;
import android.app.AlertDialog;
import android.content.Intent;
import android.content.SharedPreferences;
import android.content.pm.PackageManager;
import android.graphics.Typeface;
import android.media.projection.MediaProjectionConfig;
import android.media.projection.MediaProjectionManager;
import android.os.Build;
import android.os.Bundle;
import android.os.Handler;
import android.os.Looper;
import android.text.InputType;
import android.view.Gravity;
import android.view.MenuItem;
import android.view.View;
import android.view.ViewGroup;
import android.view.WindowInsets;
import android.provider.Settings;
import android.widget.Button;
import android.widget.CheckBox;
import android.widget.EditText;
import android.widget.LinearLayout;
import android.widget.PopupMenu;
import android.widget.RadioButton;
import android.widget.RadioGroup;
import android.widget.ScrollView;
import android.widget.TextView;
import android.widget.Toast;

import java.net.InetAddress;
import java.util.ArrayList;
import java.util.Arrays;
import java.util.List;

public class MainActivity extends Activity {
    static final String ACTION_QUICK_START = "com.phonetopc.audiobridge.QUICK_START";
    private static final int REQ_PERMISSIONS = 1;
    private static final int REQ_CAPTURE = 2;

    private final Handler ui = new Handler(Looper.getMainLooper());
    private Store store;
    private SharedPreferences prefs;
    private EditText hostInput;
    private RadioButton phoneAudio;
    private RadioButton micAudio;
    private CheckBox muteBox;
    private Button startButton;
    private Button findButton;
    private TextView statusText;
    private LinearLayout savedBox;      // previously connected PCs
    private TextView tileLink;

    private Store.SavedPc chosenSaved;  // set while connecting to a PC from that list
    private byte[] pcId;                // the PC to stream to, once it was found and paired
    private boolean busy;               // searching or pairing
    private boolean quick;              // started from the Quick Settings tile
    private volatile boolean pairCancelled;

    private final Runnable poll = new Runnable() {
        @Override
        public void run() {
            refresh();
            ui.postDelayed(this, 500);
        }
    };

    @Override
    protected void onCreate(Bundle savedInstanceState) {
        super.onCreate(savedInstanceState);
        store = new Store(this);
        prefs = store.prefs;

        final int pad = dp(20);
        final ScrollView scroll = new ScrollView(this);
        scroll.setFillViewport(true);
        scroll.setPadding(pad, pad, pad, pad);
        LinearLayout root = new LinearLayout(this);
        root.setOrientation(LinearLayout.VERTICAL);
        scroll.addView(root);
        scroll.setOnApplyWindowInsetsListener(new View.OnApplyWindowInsetsListener() {
            @Override
            public WindowInsets onApplyWindowInsets(View v, WindowInsets insets) {
                int l, t, r, b;
                if (Build.VERSION.SDK_INT >= 30) {
                    android.graphics.Insets i = insets.getInsets(
                            WindowInsets.Type.systemBars() | WindowInsets.Type.displayCutout() | WindowInsets.Type.ime());
                    l = i.left; t = i.top; r = i.right; b = i.bottom;
                } else {
                    l = insets.getSystemWindowInsetLeft();
                    t = insets.getSystemWindowInsetTop();
                    r = insets.getSystemWindowInsetRight();
                    b = insets.getSystemWindowInsetBottom();
                }
                v.setPadding(pad + l, pad + t, pad + r, pad + b);
                return insets;
            }
        });

        TextView title = new TextView(this);
        title.setText("Audio Bridge");
        title.setTextSize(28);
        title.setTypeface(Typeface.create("sans-serif-medium", Typeface.NORMAL));
        root.addView(title);

        TextView subtitle = text("Play this phone's audio on your Windows PC.");
        subtitle.setAlpha(0.7f);
        root.addView(subtitle, margins(0, dp(2), 0, dp(24)));

        root.addView(label("PC address"));
        LinearLayout hostRow = new LinearLayout(this);
        hostRow.setOrientation(LinearLayout.HORIZONTAL);
        hostRow.setGravity(Gravity.CENTER_VERTICAL);
        hostInput = new EditText(this);
        hostInput.setHint("e.g. 192.168.1.20");
        hostInput.setSingleLine(true);
        hostInput.setInputType(InputType.TYPE_CLASS_TEXT | InputType.TYPE_TEXT_VARIATION_URI);
        hostInput.setText(prefs.getString("host", ""));
        hostRow.addView(hostInput, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WRAP_CONTENT, 1f));
        findButton = new Button(this);
        findButton.setText("Find PC");
        findButton.setOnClickListener(new View.OnClickListener() {
            @Override
            public void onClick(View v) {
                findPc();
            }
        });
        hostRow.addView(findButton);
        root.addView(hostRow, margins(0, 0, 0, dp(4)));

        savedBox = new LinearLayout(this);
        savedBox.setOrientation(LinearLayout.VERTICAL);
        root.addView(savedBox);

        Button usbButton = new Button(this, null, android.R.attr.borderlessButtonStyle);
        usbButton.setText("Use USB cable instead of Wi-Fi…");
        usbButton.setAllCaps(false);
        usbButton.setGravity(Gravity.START | Gravity.CENTER_VERTICAL);
        usbButton.setOnClickListener(new View.OnClickListener() {
            @Override
            public void onClick(View v) {
                openUsbTethering();
            }
        });
        root.addView(usbButton, margins(0, 0, 0, dp(16)));

        root.addView(label("Audio source"));
        RadioGroup source = new RadioGroup(this);
        phoneAudio = new RadioButton(this);
        phoneAudio.setId(View.generateViewId());
        phoneAudio.setText("Phone audio (music, video, games)");
        micAudio = new RadioButton(this);
        micAudio.setId(View.generateViewId());
        micAudio.setText("Microphone");
        source.addView(phoneAudio);
        source.addView(micAudio);
        if (prefs.getBoolean("mic", false)) micAudio.setChecked(true); else phoneAudio.setChecked(true);
        root.addView(source, margins(0, 0, 0, dp(8)));

        muteBox = new CheckBox(this);
        muteBox.setText("Mute phone speaker while streaming");
        muteBox.setChecked(prefs.getBoolean("mute", true));
        root.addView(muteBox, margins(0, 0, 0, dp(16)));

        startButton = new Button(this);
        startButton.setTextSize(18);
        startButton.setMinHeight(dp(56));
        startButton.setOnClickListener(new View.OnClickListener() {
            @Override
            public void onClick(View v) {
                onStartStop();
            }
        });
        root.addView(startButton);

        statusText = text("");
        statusText.setTextSize(15);
        root.addView(statusText, margins(0, dp(16), 0, dp(16)));

        TextView help = text(
                "1. Open Audio Bridge on the Windows PC.\n" +
                "2. Connect both to the same Wi-Fi, or plug in a USB cable and turn on USB tethering " +
                "(no USB debugging needed).\n" +
                "3. Tap Start. The first time, check that both screens show the same code. " +
                "Choose “Entire screen” if Android asks.\n\n" +
                "Audio is sent uncompressed (48 kHz 16-bit PCM) and encrypted. If you switch between Wi-Fi " +
                "and USB, it finds the PC again by itself. " +
                "Apps that block recording (some DRM video apps, calls) stay silent on the PC.");
        help.setAlpha(0.6f);
        help.setTextSize(13);
        root.addView(help);

        tileLink = quietLink("Add a Quick Settings tile");
        tileLink.setTextSize(13);
        tileLink.setOnClickListener(new View.OnClickListener() {
            @Override
            public void onClick(View v) {
                addTile();
            }
        });
        root.addView(tileLink, margins(0, dp(4), 0, 0));

        setContentView(scroll);
        showSavedPcs();
        if (savedInstanceState == null) quickStart(getIntent());
    }

    @Override
    protected void onNewIntent(Intent intent) {
        super.onNewIntent(intent);
        quickStart(intent);
    }

    @Override
    protected void onDestroy() {
        pairCancelled = true;
        super.onDestroy();
    }

    /** Opened by the Quick Settings tile: go straight to Android's capture prompt. */
    private void quickStart(Intent intent) {
        if (intent == null || !ACTION_QUICK_START.equals(intent.getAction())
                || (intent.getFlags() & Intent.FLAG_ACTIVITY_LAUNCHED_FROM_HISTORY) != 0) return;
        if (StreamService.running || busy) return;
        quick = true;
        onStartStop();
    }

    private void addTile() {
        if (Build.VERSION.SDK_INT < 33) return;
        getSystemService(android.app.StatusBarManager.class).requestAddTileService(
                new android.content.ComponentName(this, StartTile.class), "Audio Bridge",
                android.graphics.drawable.Icon.createWithResource(this, R.drawable.ic_stat), getMainExecutor(),
                new java.util.function.Consumer<Integer>() {
                    @Override
                    public void accept(Integer result) {
                        if (result == android.app.StatusBarManager.TILE_ADD_REQUEST_RESULT_TILE_ADDED
                                || result == android.app.StatusBarManager.TILE_ADD_REQUEST_RESULT_TILE_ALREADY_ADDED) {
                            store.setTileAdded(true);
                            refresh();
                        }
                    }
                });
    }

    // ---------- previously connected PCs: small rows, tap to connect, menu to forget ----------

    private void showSavedPcs() {
        savedBox.removeAllViews();
        List<Store.SavedPc> pcs = store.savedPcs();
        savedBox.setVisibility(pcs.isEmpty() ? View.GONE : View.VISIBLE);
        for (int i = 0; i < pcs.size() && i < 4; i++) savedBox.addView(savedRow(pcs.get(i)));
    }

    private View savedRow(final Store.SavedPc pc) {
        LinearLayout row = new LinearLayout(this);
        row.setOrientation(LinearLayout.HORIZONTAL);
        row.setGravity(Gravity.CENTER_VERTICAL);

        TextView name = quietLink(pc.address.isEmpty() ? pc.name : pc.name + "  ·  " + pc.address);
        name.setSingleLine(true);
        name.setEllipsize(android.text.TextUtils.TruncateAt.END);
        name.setContentDescription("Connect to " + pc.name);
        name.setOnClickListener(new View.OnClickListener() {
            @Override
            public void onClick(View v) {
                connectSaved(pc);
            }
        });
        row.addView(name, new LinearLayout.LayoutParams(0, ViewGroup.LayoutParams.WRAP_CONTENT, 1f));

        TextView more = quietLink("⋮");
        more.setGravity(Gravity.CENTER);
        more.setMinWidth(dp(48));
        more.setContentDescription("Options for " + pc.name);
        more.setOnClickListener(new View.OnClickListener() {
            @Override
            public void onClick(View v) {
                PopupMenu menu = new PopupMenu(MainActivity.this, v, Gravity.END);
                menu.getMenu().add(0, 1, 0, "Connect");
                menu.getMenu().add(0, 2, 1, "Forget");
                menu.setOnMenuItemClickListener(new PopupMenu.OnMenuItemClickListener() {
                    @Override
                    public boolean onMenuItemClick(MenuItem item) {
                        if (item.getItemId() == 1) connectSaved(pc);
                        else askForget(pc);
                        return true;
                    }
                });
                menu.show();
            }
        });
        row.addView(more);
        return row;
    }

    private void connectSaved(Store.SavedPc pc) {
        if (busy || StreamService.running) return;
        chosenSaved = pc;
        hostInput.setText(pc.address);
        onStartStop();
    }

    private void askForget(final Store.SavedPc pc) {
        if (busy || StreamService.running) return;
        new AlertDialog.Builder(this)
                .setTitle("Forget " + pc.name + "?")
                .setMessage("To use it again, you compare the six-digit code once more.")
                .setPositiveButton("Forget", new android.content.DialogInterface.OnClickListener() {
                    @Override
                    public void onClick(android.content.DialogInterface d, int which) {
                        store.forget(pc.id);
                        if (hostInput.getText().toString().trim().equals(pc.address)) hostInput.setText("");
                        showSavedPcs();
                    }
                })
                .setNegativeButton("Cancel", null)
                .show();
    }

    @Override
    protected void onResume() {
        super.onResume();
        showSavedPcs();
        // Puts a volume back that couldn't be restored earlier (other output in use, app was killed).
        if (!StreamService.running) new SpeakerMuter(this, ui).restore();
        ui.post(poll);
    }

    @Override
    protected void onPause() {
        super.onPause();
        ui.removeCallbacks(poll);
    }

    private void refresh() {
        boolean running = StreamService.running;
        startButton.setText(running ? "Stop streaming" : "Start streaming");
        startButton.setEnabled(!busy);
        if (!busy) statusText.setText(StreamService.status);
        hostInput.setEnabled(!running && !busy);
        findButton.setEnabled(!running && !busy);
        phoneAudio.setEnabled(!running);
        micAudio.setEnabled(!running);
        muteBox.setEnabled(!running);
        savedBox.setAlpha(running || busy ? 0.4f : 1f);
        tileLink.setVisibility(Build.VERSION.SDK_INT >= 33 && !store.tileAdded() ? View.VISIBLE : View.GONE);
    }

    private void onStartStop() {
        if (StreamService.running) {
            startService(new Intent(this, StreamService.class).setAction(StreamService.ACTION_STOP));
            return;
        }
        prefs.edit().putBoolean("mic", micAudio.isChecked()).putBoolean("mute", muteBox.isChecked()).apply();

        List<String> missing = new ArrayList<>();
        if (checkSelfPermission(Manifest.permission.RECORD_AUDIO) != PackageManager.PERMISSION_GRANTED) {
            missing.add(Manifest.permission.RECORD_AUDIO);
        }
        if (Build.VERSION.SDK_INT >= 33
                && checkSelfPermission(Manifest.permission.POST_NOTIFICATIONS) != PackageManager.PERMISSION_GRANTED
                && !prefs.getBoolean("askedNotif", false)) {
            missing.add(Manifest.permission.POST_NOTIFICATIONS);
            prefs.edit().putBoolean("askedNotif", true).apply();
        }
        if (!missing.isEmpty()) {
            requestPermissions(missing.toArray(new String[0]), REQ_PERMISSIONS);
            return;
        }
        connect();
    }

    @Override
    public void onRequestPermissionsResult(int requestCode, String[] permissions, int[] grantResults) {
        super.onRequestPermissionsResult(requestCode, permissions, grantResults);
        if (requestCode != REQ_PERMISSIONS) return;
        if (checkSelfPermission(Manifest.permission.RECORD_AUDIO) == PackageManager.PERMISSION_GRANTED) {
            connect();
        } else {
            quick = false;
            chosenSaved = null;
            Toast.makeText(this, "Audio permission is needed to capture sound", Toast.LENGTH_LONG).show();
        }
    }

    private void beginCapture() {
        if (micAudio.isChecked()) {
            launchService(0, null);
            return;
        }
        MediaProjectionManager mpm = getSystemService(MediaProjectionManager.class);
        Intent consent = Build.VERSION.SDK_INT >= 34
                // Whole-device capture so audio from every app is included.
                ? mpm.createScreenCaptureIntent(MediaProjectionConfig.createConfigForDefaultDisplay())
                : mpm.createScreenCaptureIntent();
        startActivityForResult(consent, REQ_CAPTURE);
    }

    @Override
    protected void onActivityResult(int requestCode, int resultCode, Intent data) {
        super.onActivityResult(requestCode, resultCode, data);
        if (requestCode != REQ_CAPTURE) return;
        if (resultCode == RESULT_OK && data != null) {
            launchService(resultCode, data);
        } else {
            quick = false;
            Toast.makeText(this, "Capture was cancelled", Toast.LENGTH_SHORT).show();
        }
    }

    private void launchService(int resultCode, Intent data) {
        Intent i = new Intent(this, StreamService.class)
                .setAction(StreamService.ACTION_START)
                .putExtra(StreamService.EXTRA_HOST, hostInput.getText().toString().trim())
                .putExtra(StreamService.EXTRA_PC, pcId)
                .putExtra(StreamService.EXTRA_MIC, micAudio.isChecked())
                .putExtra(StreamService.EXTRA_MUTE, muteBox.isChecked())
                .putExtra(StreamService.EXTRA_RESULT_CODE, resultCode)
                .putExtra(StreamService.EXTRA_RESULT_DATA, data);
        StreamService.status = "Starting…";
        startForegroundService(i);
        refresh();
        if (quick) moveTaskToBack(true);        // back to the app the user came from
        quick = false;
    }

    // ---------- finding the PC and pairing with it ----------

    private void setBusy(String message) {
        busy = message != null;
        refresh();
        if (busy) statusText.setText(message);
    }

    /** Ends a search or pairing that didn't work out. */
    private void fail(String message) {
        quick = false;
        StreamService.status = message;
        setBusy(null);
    }

    /** Start was tapped: find the PC, pair if needed, then ask Android for the audio. */
    private void connect() {
        if (busy) return;
        final String typed = hostInput.getText().toString().trim();
        final boolean sameAsLast = !typed.isEmpty() && typed.equals(prefs.getString("host", ""));
        final byte[] last = store.lastPc();
        final Store.SavedPc saved = chosenSaved;
        chosenSaved = null;
        setBusy("Looking for " + (saved != null ? saved.name : "the PC") + "…");
        new Thread(new Runnable() {
            @Override
            public void run() {
                InetAddress address = null;
                try {
                    if (!typed.isEmpty()) address = InetAddress.getByName(typed);
                } catch (Exception ignored) {
                }
                final InetAddress wanted = address;
                final List<Link.Found> found = Finder.search(store.phoneId(), wanted,
                        saved != null ? saved.id : typed.isEmpty() ? last : null, 1800);
                ui.post(new Runnable() {
                    @Override
                    public void run() {
                        if (isDestroyed()) return;
                        setBusy(null);
                        if (saved != null) useSaved(saved, found);
                        else choosePc(typed, wanted, sameAsLast, last, found);
                    }
                });
            }
        }, "connect").start();
    }

    /** Connects to a PC from the list, wherever it is now. */
    private void useSaved(Store.SavedPc saved, List<Link.Found> found) {
        for (Link.Found f : found) {
            if (Arrays.equals(f.pcId, saved.id)) {
                use(f);
                return;
            }
        }
        if (saved.address.isEmpty()) {
            fail(saved.name + " didn't answer. Open Audio Bridge on that PC and try again.");
            return;
        }
        // Not answering right now: start anyway, the stream connects as soon as the PC is there.
        store.setLastPc(saved.id, saved.name, saved.address);
        pcId = saved.id;
        beginCapture();
    }

    private void choosePc(String typed, InetAddress wanted, boolean sameAsLast, byte[] last, final List<Link.Found> found) {
        Link.Found lastSeen = null;
        for (Link.Found f : found) {
            if (f.address.equals(wanted)) {
                use(f);
                return;
            }
            if (lastSeen == null && last != null && Arrays.equals(f.pcId, last)) lastSeen = f;
        }
        // The usual PC, now at another address (switched between Wi-Fi and USB, or got a new one).
        if (lastSeen != null && (sameAsLast || typed.isEmpty())) {
            use(lastSeen);
        } else if (sameAsLast && last != null && wanted != null && store.key(last) != null) {
            // Not answering right now: start anyway, the stream connects as soon as the PC is there.
            pcId = last;
            beginCapture();
        } else if (last == null && !found.isEmpty()) {
            pick(found, true);          // first start of this version, and the saved address is out of date
        } else if (!typed.isEmpty()) {
            fail("No answer from " + typed + ". Open Audio Bridge on the PC (the new version), connect both to the " +
                    "same Wi-Fi or USB tethering, and click “Allow through Windows Firewall” there.");
        } else if (found.isEmpty()) {
            fail(NOT_FOUND);
        } else {
            pick(found, true);
        }
    }

    private static final String NOT_FOUND = "No PC found. Make sure the new version of Audio Bridge is open on " +
            "Windows, both devices are on the same network, and Windows Firewall allows it. You can also type the " +
            "address shown on the PC.";

    /** Streams to this PC, pairing first if the two don't know each other. */
    private void use(Link.Found f) {
        hostInput.setText(f.address.getHostAddress());
        if (f.paired && store.key(f.pcId) != null) {
            store.setLastPc(f.pcId, f.name, f.address.getHostAddress());
            pcId = f.pcId;
            beginCapture();
        } else {
            pairWith(f);
        }
    }

    private void pairWith(final Link.Found f) {
        pairCancelled = false;
        final boolean[] confirmed = new boolean[1];
        setBusy("Pairing with " + f.name + "…");
        new Thread(new Runnable() {
            @Override
            public void run() {
                String error = null;
                final AlertDialog[] dialog = new AlertDialog[1];
                try (Pairing p = new Pairing(f.address, Link.PORT, store.phoneId())) {
                    if (!p.exchange(phoneName())) {
                        error = f.name + " didn't answer. If you just declined there, wait 10 seconds and try again.";
                    } else if (!Arrays.equals(p.pcId, f.pcId)) {
                        error = "A different PC answered. Try again.";
                    } else {
                        final String code = p.code;
                        ui.post(new Runnable() {
                            @Override
                            public void run() {
                                if (!isDestroyed()) dialog[0] = showCode(f.name, code, confirmed);
                            }
                        });
                        error = waitForBoth(p, f, confirmed);
                    }
                } catch (Exception e) {
                    error = "Pairing failed: " + e.getMessage();
                }
                final String result = error;
                ui.post(new Runnable() {
                    @Override
                    public void run() {
                        if (dialog[0] != null) dialog[0].dismiss();
                        if (isDestroyed()) return;
                        if (result != null) {
                            fail(result);
                            return;
                        }
                        setBusy(null);
                        store.setLastPc(f.pcId, f.name, f.address.getHostAddress());
                        showSavedPcs();
                        pcId = f.pcId;
                        beginCapture();
                    }
                });
            }
        }, "pairing").start();
    }

    /** Null once both sides said yes and the key is saved, otherwise what went wrong. */
    private String waitForBoth(Pairing p, Link.Found f, boolean[] confirmed) throws Exception {
        long end = System.nanoTime() + 120_000_000_000L;
        int silent = 0;
        while (System.nanoTime() < end) {
            if (pairCancelled) return "Pairing cancelled";
            boolean yes;
            synchronized (confirmed) {
                yes = confirmed[0];
            }
            int r = p.poll(yes);
            if (r == Pairing.REJECTED) return "Declined on " + f.name;
            if (r == Pairing.ALLOWED && yes) {
                store.pair(p.pcId, p.master);
                return null;
            }
            silent = r == Pairing.NO_ANSWER ? silent + 1 : 0;
            if (silent > 12) return f.name + " stopped answering";
            Thread.sleep(300);
        }
        return "Pairing took too long. Try again.";
    }

    private AlertDialog showCode(final String pcName, String code, final boolean[] confirmed) {
        LinearLayout box = new LinearLayout(this);
        box.setOrientation(LinearLayout.VERTICAL);
        box.setPadding(dp(24), dp(16), dp(24), 0);
        final TextView message = text("Does " + pcName + " show the same code?");
        TextView digits = text(code);
        digits.setTextSize(40);
        digits.setTypeface(Typeface.MONOSPACE, Typeface.BOLD);
        box.addView(message);
        box.addView(digits, margins(0, dp(12), 0, 0));
        final AlertDialog d = new AlertDialog.Builder(this)
                .setTitle("Pair with " + pcName)
                .setView(box)
                .setCancelable(false)
                .setPositiveButton("Codes match", null)
                .setNegativeButton("Cancel", new android.content.DialogInterface.OnClickListener() {
                    @Override
                    public void onClick(android.content.DialogInterface di, int which) {
                        pairCancelled = true;
                    }
                })
                .show();
        // Set here so that tapping it doesn't close the dialog.
        d.getButton(AlertDialog.BUTTON_POSITIVE).setOnClickListener(new View.OnClickListener() {
            @Override
            public void onClick(View v) {
                synchronized (confirmed) {
                    confirmed[0] = true;
                }
                v.setEnabled(false);
                message.setText("Now click “Codes match, allow” on " + pcName + ".");
            }
        });
        return d;
    }

    /** The name the user gave this phone, else its model. */
    private String phoneName() {
        String n = Settings.Global.getString(getContentResolver(), Settings.Global.DEVICE_NAME);
        return n == null || n.isEmpty() ? Build.MODEL : n;
    }

    private void findPc() {
        if (busy) return;
        setBusy("Searching for PCs on this network…");
        new Thread(new Runnable() {
            @Override
            public void run() {
                final List<Link.Found> found = Finder.search(store.phoneId(), null, null, 1800);
                ui.post(new Runnable() {
                    @Override
                    public void run() {
                        if (isDestroyed()) return;
                        setBusy(null);
                        if (found.isEmpty()) fail(NOT_FOUND);
                        else pick(found, false);
                    }
                });
            }
        }, "discovery").start();
    }

    /** One PC: take it. Several: ask which one. */
    private void pick(final List<Link.Found> found, final boolean start) {
        if (found.size() == 1) {
            hostInput.setText(found.get(0).address.getHostAddress());
            Toast.makeText(this, "Found " + found.get(0).name, Toast.LENGTH_SHORT).show();
            if (start) use(found.get(0));
            return;
        }
        String[] labels = new String[found.size()];
        for (int i = 0; i < labels.length; i++) {
            labels[i] = found.get(i).name + "  (" + found.get(i).address.getHostAddress() + ")";
        }
        new AlertDialog.Builder(this)
                .setTitle("Choose your PC")
                .setItems(labels, new android.content.DialogInterface.OnClickListener() {
                    @Override
                    public void onClick(android.content.DialogInterface d, int which) {
                        hostInput.setText(found.get(which).address.getHostAddress());
                        if (start) use(found.get(which));
                    }
                })
                .show();
    }

    /** Opens Android's tethering screen; USB tethering gives a wired network to the PC. */
    private void openUsbTethering() {
        new AlertDialog.Builder(this)
                .setTitle("USB cable")
                .setMessage("1. Connect the phone to the PC with a USB cable.\n" +
                        "2. On the next screen, turn on “USB tethering”.\n" +
                        "3. Come back and tap Start.\n\n" +
                        "No USB debugging needed. If the PC isn't found, click " +
                        "“Allow through Windows Firewall” in the PC app once.")
                .setPositiveButton("Open settings", new android.content.DialogInterface.OnClickListener() {
                    @Override
                    public void onClick(android.content.DialogInterface d, int which) {
                        String[] actions = {"android.settings.TETHER_SETTINGS",
                                Settings.ACTION_WIRELESS_SETTINGS, Settings.ACTION_SETTINGS};
                        for (String a : actions) {
                            try {
                                startActivity(new Intent(a));
                                return;
                            } catch (Exception ignored) {
                            }
                        }
                    }
                })
                .setNegativeButton("Cancel", null)
                .show();
    }

    // ---------- small view helpers ----------

    private int dp(int v) {
        return Math.round(v * getResources().getDisplayMetrics().density);
    }

    private TextView text(String s) {
        TextView t = new TextView(this);
        t.setText(s);
        t.setTextSize(15);
        return t;
    }

    /** Tappable text that stays in the background. */
    private TextView quietLink(String s) {
        TextView t = text(s);
        t.setTextSize(14);
        t.setAlpha(0.6f);
        t.setMinHeight(dp(44));
        t.setGravity(Gravity.CENTER_VERTICAL);
        android.util.TypedValue ripple = new android.util.TypedValue();
        getTheme().resolveAttribute(android.R.attr.selectableItemBackground, ripple, true);
        t.setBackgroundResource(ripple.resourceId);
        return t;
    }

    private TextView label(String s) {
        TextView t = text(s);
        t.setTextSize(13);
        t.setAlpha(0.7f);
        t.setTypeface(Typeface.create("sans-serif-medium", Typeface.NORMAL));
        return t;
    }

    private static LinearLayout.LayoutParams margins(int l, int t, int r, int b) {
        LinearLayout.LayoutParams p = new LinearLayout.LayoutParams(
                ViewGroup.LayoutParams.MATCH_PARENT, ViewGroup.LayoutParams.WRAP_CONTENT);
        p.setMargins(l, t, r, b);
        return p;
    }
}
