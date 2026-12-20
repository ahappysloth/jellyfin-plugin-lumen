package io.turnal.lumen.tv;

import java.io.ByteArrayInputStream;
import java.io.ByteArrayOutputStream;
import java.io.IOException;
import java.net.URI;
import java.nio.charset.StandardCharsets;

public final class ReleaseTest {
    private static final String HASH = "sha256:ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad";

    public static void main(String[] args) throws Exception {
        assert Release.version("tv-14") == 14;
        for (String tag : new String[]{"tv-0", "v1.0", "tv-01", "tv-2-beta", "tv-2147483648", "tv-1/other"})
            assert Release.version(tag) == 0;
        Release release = new Release(14, 3, HASH);
        assert Release.select(null, 13, "tv-14", false, false, Release.APK, "uploaded", 3, HASH).code == 14;
        assert Release.select(null, 14, "tv-14", false, false, Release.APK, "uploaded", 3, HASH) == null;
        assert Release.select(release, 12, "tv-13", false, false, Release.APK, "uploaded", 3, HASH) == release;
        assert Release.select(release, 12, "tv-15", false, false, Release.APK, "uploaded", 3, HASH).code == 15;
        assert Release.select(release, 12, "tv-15", true, false, Release.APK, "uploaded", 3, HASH) == release;
        assert Release.select(release, 12, "tv-15", false, true, Release.APK, "uploaded", 3, HASH) == release;
        assert Release.select(release, 12, "tv-15", false, false, Release.APK, "new", 3, HASH) == release;
        assert Release.select(release, 12, "tv-15", false, false, Release.APK, "uploaded", 3, "") == release;
        assert release.download().toString().endsWith("/releases/download/tv-14/Lumen-TV.apk");
        assert Release.allowed(release.download());
        assert Release.allowed(URI.create("https://release-assets.githubusercontent.com/path?x=y"));
        for (String url : new String[]{"http://github.com/file", "https://github.com.example/file",
                "https://github.com@other.example", "https://github.com:443/file", "file:///tmp/file"})
            assert !Release.allowed(URI.create(url));
        release.verify(stream("abc"));
        reject(() -> release.verify(stream("abd")));
        reject(() -> release.verify(stream("ab")));
        reject(() -> release.verify(stream("abcd")));
        reject(() -> new Release(14, Release.LIMIT + 1, HASH));
        reject(() -> new Release(14, 0, HASH));
        reject(() -> new Release(14, 3, "sha256:invalid"));
        reject(() -> Release.copy(stream("abc"), new ByteArrayOutputStream(), 2));
        ByteArrayOutputStream out = new ByteArrayOutputStream();
        Release.copy(stream("abc"), out, 3);
        assert out.toString("UTF-8").equals("abc");
    }

    private static ByteArrayInputStream stream(String value) {
        return new ByteArrayInputStream(value.getBytes(StandardCharsets.UTF_8));
    }

    interface Check { void run() throws IOException; }
    private static void reject(Check check) throws IOException {
        try {
            check.run();
            throw new AssertionError("Expected invalid input to be rejected");
        } catch (IOException expected) {
            // Invalid metadata and downloads must never reach Android's installer.
        }
    }
}
