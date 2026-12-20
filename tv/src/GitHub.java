package io.turnal.lumen.tv;

import org.json.JSONArray;
import org.json.JSONException;
import org.json.JSONObject;
import java.io.ByteArrayOutputStream;
import java.io.IOException;
import java.io.InputStream;
import java.io.OutputStream;
import java.net.HttpURLConnection;
import java.net.URI;

final class GitHub {
    private static final String RELEASES = "https://api.github.com/repos/" + Release.REPO + "/releases?per_page=100";

    static Release latest(long installed) throws IOException, JSONException {
        ByteArrayOutputStream json = new ByteArrayOutputStream();
        fetch(URI.create(RELEASES), json, 2 * 1024 * 1024);
        return select(new JSONArray(json.toString("UTF-8")), installed);
    }

    static Release select(JSONArray releases, long installed) throws JSONException {
        Release best = null;
        for (int i = 0; i < releases.length(); i++) {
            JSONObject entry = releases.getJSONObject(i);
            JSONArray assets = entry.getJSONArray("assets");
            for (int j = 0; j < assets.length(); j++) {
                JSONObject asset = assets.getJSONObject(j);
                best = Release.select(best, installed, entry.getString("tag_name"), entry.getBoolean("draft"),
                        entry.getBoolean("prerelease"), asset.optString("name"), asset.optString("state"),
                        asset.optLong("size"), asset.optString("digest"));
            }
        }
        return best;
    }

    // The URL comes from a fixed repository and a numeric version. GitHub redirects downloads to its CDN.
    static void fetch(URI uri, OutputStream out, long limit) throws IOException {
        for (int hop = 0; hop < 5 && Release.allowed(uri); hop++) {
            HttpURLConnection connection = (HttpURLConnection) uri.toURL().openConnection();
            try {
                connection.setInstanceFollowRedirects(false);
                connection.setConnectTimeout(8000);
                connection.setReadTimeout(15000);
                connection.setRequestProperty("User-Agent", "Lumen-TV");
                int status = connection.getResponseCode();
                if (status == 301 || status == 302 || status == 303 || status == 307 || status == 308) {
                    String location = connection.getHeaderField("Location");
                    if (location == null) throw new IOException("Missing redirect");
                    uri = uri.resolve(location);
                    continue;
                }
                if (status != 200) throw new IOException("GitHub HTTP " + status);
                try (InputStream input = connection.getInputStream()) {
                    Release.copy(input, out, limit);
                }
                return;
            } finally {
                connection.disconnect();
            }
        }
        throw new IOException("Unexpected download redirect");
    }
}
