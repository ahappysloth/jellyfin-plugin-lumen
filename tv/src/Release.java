package io.turnal.lumen.tv;

import java.io.IOException;
import java.io.InputStream;
import java.io.OutputStream;
import java.net.URI;
import java.security.MessageDigest;
import java.security.NoSuchAlgorithmException;
import java.util.Locale;

/** TV builds use tv-<Android versionCode>. Server releases have a separate version history. */
final class Release {
    static final String REPO = "ahappysloth/jellyfin-plugin-lumen";
    static final String APK = "Lumen-TV.apk";
    static final int LIMIT = 16 * 1024 * 1024;
    final int code;
    final long bytes;
    final String digest;

    Release(int code, long bytes, String digest) throws IOException {
        if (bytes < 1 || bytes > LIMIT || !digest.matches("sha256:[0-9a-f]{64}"))
            throw new IOException("Invalid APK metadata");
        this.code = code;
        this.bytes = bytes;
        this.digest = digest;
    }

    static int version(String tag) {
        if (!tag.matches("tv-[1-9][0-9]{0,9}")) return 0;
        try {
            return Integer.parseInt(tag.substring(3));
        } catch (NumberFormatException overflow) {
            return 0;
        }
    }

    static Release select(Release best, long installed, String tag, boolean draft, boolean prerelease,
            String name, String state, long size, String digest) {
        int code = version(tag);
        if (draft || prerelease || code <= installed || (best != null && code <= best.code)
                || !APK.equals(name) || !"uploaded".equals(state)) return best;
        try {
            return new Release(code, size, digest);
        } catch (IOException invalidMetadata) {
            // A partial upload must not hide an independent, complete update farther down the feed.
            return best;
        }
    }

    URI download() {
        return URI.create("https://github.com/" + REPO + "/releases/download/tv-" + code + "/" + APK);
    }

    static boolean allowed(URI uri) {
        return "https".equals(uri.getScheme()) && uri.getRawUserInfo() == null && uri.getPort() == -1
                && ("api.github.com".equals(uri.getHost()) || "github.com".equals(uri.getHost())
                    || "release-assets.githubusercontent.com".equals(uri.getHost())
                    || "objects.githubusercontent.com".equals(uri.getHost()));
    }

    static final class TooLarge extends IOException {}

    static void copy(InputStream source, OutputStream target, long limit) throws IOException {
        byte[] buffer = new byte[16384];
        for (int count; (count = source.read(buffer)) != -1; ) {
            limit -= count;
            if (limit < 0) throw new TooLarge();
            target.write(buffer, 0, count);
        }
    }

    void verify(InputStream input) throws IOException {
        MessageDigest sha;
        try {
            sha = MessageDigest.getInstance("SHA-256");
        } catch (NoSuchAlgorithmException unavailable) {
            throw new IOException(unavailable);
        }
        byte[] buffer = new byte[16384];
        long length = 0;
        for (int count; (count = input.read(buffer)) != -1; ) {
            length += count;
            if (length > bytes) throw new IOException("APK too large");
            sha.update(buffer, 0, count);
        }
        StringBuilder actual = new StringBuilder("sha256:");
        for (byte b : sha.digest()) actual.append(String.format(Locale.ROOT, "%02x", b));
        if (length != bytes || !digest.equals(actual.toString())) throw new IOException("APK digest mismatch");
    }
}
