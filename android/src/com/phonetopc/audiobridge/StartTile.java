package com.phonetopc.audiobridge;

import android.app.PendingIntent;
import android.content.Intent;
import android.os.Build;
import android.service.quicksettings.Tile;
import android.service.quicksettings.TileService;

/** Quick Settings tile: starts streaming to the last PC, or stops it. */
public class StartTile extends TileService {
    @Override
    public void onTileAdded() {
        new Store(this).setTileAdded(true);
    }

    @Override
    public void onTileRemoved() {
        new Store(this).setTileAdded(false);
    }

    @Override
    public void onStartListening() {
        new Store(this).setTileAdded(true);
        show(StreamService.running);
    }

    @Override
    public void onClick() {
        if (StreamService.running) {
            try {
                startService(new Intent(this, StreamService.class).setAction(StreamService.ACTION_STOP));
                show(false);
            } catch (RuntimeException ignored) {
            }
        } else if (isLocked()) {
            // Android refuses to start a capture on the lock screen.
            unlockAndRun(new Runnable() {
                @Override
                public void run() {
                    openApp();
                }
            });
        } else {
            openApp();
        }
    }

    /** The app has to come up: only an activity may show Android's capture prompt. */
    @SuppressWarnings("deprecation")
    private void openApp() {
        Intent i = new Intent(this, MainActivity.class).setAction(MainActivity.ACTION_QUICK_START)
                .addFlags(Intent.FLAG_ACTIVITY_NEW_TASK);
        if (Build.VERSION.SDK_INT >= 34) {
            startActivityAndCollapse(PendingIntent.getActivity(this, 2, i,
                    PendingIntent.FLAG_IMMUTABLE | PendingIntent.FLAG_UPDATE_CURRENT));
        } else {
            startActivityAndCollapse(i);
        }
    }

    private void show(boolean on) {
        Tile t = getQsTile();
        if (t == null) return;
        t.setState(on ? Tile.STATE_ACTIVE : Tile.STATE_INACTIVE);
        t.setSubtitle(on ? "Playing on PC" : "Off");
        t.updateTile();
    }
}
