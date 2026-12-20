package io.turnal.lumen.tv;

import android.app.AlertDialog;
import android.content.ActivityNotFoundException;
import android.content.Intent;
import android.content.SharedPreferences;
import android.content.pm.PackageInfo;
import android.content.pm.PackageManager;
import android.content.pm.Signature;
import android.net.Uri;
import android.os.Build;
import android.provider.Settings;
import android.widget.Toast;
import java.io.File;
import java.io.FileInputStream;
import java.io.FileOutputStream;
import java.io.IOException;
import java.util.concurrent.ExecutorService;
import java.util.concurrent.Executors;
import java.util.concurrent.TimeUnit;

/** A foreground check never needs a service, a GitHub token or access to the Jellyfin WebView. */
final class Updates {
    static final int PERMISSION = 45;
    private static final ExecutorService WORK = Executors.newSingleThreadExecutor();
    private static final class InvalidBuild extends IOException {}
    private static final String LAST_CHECK = "checkedAt";
    private final MainActivity activity;
    private final SharedPreferences settings;
    private boolean checking;
    private boolean manual;
    private boolean active;
    private boolean waiting;
    private Release ready;

    Updates(MainActivity activity, SharedPreferences settings) {
        this.activity = activity;
        this.settings = settings;
    }

    void resume() {
        active = true;
        if (waiting) announce();
        else check(false);
    }

    void pause() { active = false; }

    void check(boolean requested) {
        if (requested) {
            manual = true;
            message("Checking GitHub for Lumen TV updates…");
        }
        if (checking) return;
        long age = System.currentTimeMillis() - settings.getLong(LAST_CHECK, 0);
        if (!requested && age >= 0 && age < TimeUnit.DAYS.toMillis(1)) return;
        // Recheck the feed even after Later. download() reuses the verified file if still current.
        checking = true;
        WORK.execute(() -> {
            try {
                Release update = download();
                activity.runOnUiThread(() -> complete(update, null));
            } catch (Exception unavailable) {
                activity.runOnUiThread(() -> complete(null, unavailable));
            }
        });
    }

    private Release download() throws Exception {
        PackageManager pm = activity.getPackageManager();
        int flags = Build.VERSION.SDK_INT >= 28 ? PackageManager.GET_SIGNING_CERTIFICATES : PackageManager.GET_SIGNATURES;
        PackageInfo installed = pm.getPackageInfo(activity.getPackageName(), flags);
        File apk = UpdateProvider.apk(activity);
        Release update = GitHub.latest(version(installed));
        if (update == null) {
            apk.delete();
            return null;
        }
        if (apk.isFile()) {
            try (FileInputStream input = new FileInputStream(apk)) {
                update.verify(input);
                if (matches(installed, pm.getPackageArchiveInfo(apk.getAbsolutePath(), flags), update.code))
                    return update;
            } catch (IOException stale) {
                // A different build may have replaced the one the viewer postponed.
            }
        }
        File part = new File(activity.getFilesDir(), "update.part.apk");
        try {
            try (FileOutputStream out = new FileOutputStream(part)) {
                GitHub.fetch(update.download(), out, update.bytes);
            } catch (Release.TooLarge rejected) {
                throw new InvalidBuild();
            }
            try (FileInputStream input = new FileInputStream(part)) {
                update.verify(input);
            } catch (IOException rejected) {
                throw new InvalidBuild();
            }
            PackageInfo candidate = pm.getPackageArchiveInfo(part.getAbsolutePath(), flags);
            if (!matches(installed, candidate, update.code)) throw new InvalidBuild();
            if (!part.renameTo(apk)) throw new IOException("Cannot save update");
            return update;
        } finally {
            part.delete();
        }
    }

    private static long version(PackageInfo info) {
        return Build.VERSION.SDK_INT >= 28 ? info.getLongVersionCode() : info.versionCode;
    }

    private static Signature[] signers(PackageInfo info) {
        if (Build.VERSION.SDK_INT < 28) return info.signatures;
        return info.signingInfo == null ? null : info.signingInfo.getApkContentsSigners();
    }

    static boolean matches(PackageInfo installed, PackageInfo candidate, int code) {
        if (candidate == null || !installed.packageName.equals(candidate.packageName)
                || version(candidate) != code || code <= version(installed)) return false;
        Signature[] current = signers(installed);
        Signature[] next = signers(candidate);
        return current != null && next != null && current.length == 1 && next.length == 1
                && current[0].equals(next[0]);
    }

    private void complete(Release update, Exception failure) {
        if (activity.isDestroyed() || activity.isFinishing()) return;
        checking = false;
        boolean requested = manual;
        manual = false;
        ready = update;
        if (update != null) {
            settings.edit().putLong(LAST_CHECK, System.currentTimeMillis()).apply();
            // A viewer can leave setup while a manual download runs.
            announce();
        } else {
            // Retry outages in an hour, but don't download a rejected build again until tomorrow.
            boolean failed = failure != null;
            long backoff = failed && !(failure instanceof InvalidBuild) ? TimeUnit.HOURS.toMillis(23) : 0;
            settings.edit().putLong(LAST_CHECK, System.currentTimeMillis() - backoff).apply();
            if (requested && active) message(failed
                    ? "Couldn’t check or verify the update. Try again later."
                    : "No newer Lumen TV release available.");
        }
    }

    private void announce() {
        waiting = !active;
        if (!active) return;
        activity.offerWhenIdle(this::offer, () ->
                message("Lumen TV update ready. Hold Back and choose Check for updates."));
    }

    private void offer() {
        if (ready == null || checking) return;
        if (!active || activity.isDestroyed() || activity.isFinishing()) {
            waiting = true;
            return;
        }
        waiting = false;
        new AlertDialog.Builder(activity)
                .setTitle("Update Lumen TV?")
                .setMessage("Build " + ready.code + " is downloaded and verified. Android will ask you to confirm installation.")
                .setNegativeButton("Later", null)
                .setPositiveButton("Install", (dialog, which) -> install(true))
                .show();
    }

    void install(boolean askPermission) {
        if (ready == null) return;
        try {
            if (activity.getPackageManager().canRequestPackageInstalls()) {
                Intent install = new Intent(Intent.ACTION_VIEW)
                        .setDataAndType(UpdateProvider.URI, UpdateProvider.TYPE)
                        .addFlags(Intent.FLAG_GRANT_READ_URI_PERMISSION);
                activity.startActivity(install);
            } else if (askPermission) {
                message("Allow installs from Lumen TV, then return here.");
                activity.startActivityForResult(new Intent(Settings.ACTION_MANAGE_UNKNOWN_APP_SOURCES,
                        Uri.parse("package:" + activity.getPackageName())), PERMISSION);
            } else {
                message("Installation canceled. You can retry from Check for updates.");
            }
        } catch (ActivityNotFoundException | SecurityException unavailable) {
            message("This TV requires a manual APK installation.");
        }
    }

    private void message(String text) {
        Toast.makeText(activity, text, Toast.LENGTH_LONG).show();
    }
}
