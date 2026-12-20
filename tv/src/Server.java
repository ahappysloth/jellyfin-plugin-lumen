package io.turnal.lumen.tv;

import java.net.URI;
import java.util.Locale;

/** The Jellyfin base URL may include a reverse proxy path. Never save a login link or its query. */
final class Server {
    final URI web;

    Server(String input) {
        String address = input.trim();
        URI uri = URI.create(address.contains("://") ? address : "https://" + address);
        if (uri.getHost() == null || uri.getRawUserInfo() != null || uri.getRawQuery() != null
                || uri.getPort() > 65535 || uri.getPort() == 0 || uri.getRawAuthority().endsWith(":")) {
            throw new IllegalArgumentException();
        }
        String scheme = uri.getScheme().toLowerCase(Locale.ROOT);
        if (!"https".equals(scheme) && !("http".equals(scheme) && privateIPv4(uri.getHost()))) {
            throw new IllegalArgumentException();
        }
        String path = uri.normalize().getRawPath().replaceFirst("/+$", "")
                .replaceFirst("/web(?:/index\\.html)?$", "");
        String host = uri.getHost().toLowerCase(Locale.ROOT);
        web = URI.create(scheme + "://" + host + port(uri) + path + "/web/");
    }

    // A broadcast reply must not direct the viewer to a different machine or hide the origin.
    static String discoveredAddress(String sender, String address) {
        URI uri = URI.create(address);
        if (!privateIPv4(sender) || !sender.equals(uri.getHost()) || uri.getRawFragment() != null
                || !address.matches("[!-~]+")) throw new IllegalArgumentException();
        String web = new Server(address).web.toString();
        return web.substring(0, web.length() - "/web/".length());
    }

    // Only canonical decimal RFC 1918 literals. No DNS lookup or alternate numeric forms that
    // Android's URI parser and Chromium might interpret differently.
    private static boolean privateIPv4(String host) {
        String[] parts = host.split("\\.", -1);
        if (parts.length != 4) return false;
        for (String part : parts) {
            if (!part.matches("0|[1-9][0-9]{0,2}") || Integer.parseInt(part) > 255) return false;
        }
        int second = Integer.parseInt(parts[1]);
        return "10".equals(parts[0]) || ("192".equals(parts[0]) && second == 168)
                || ("172".equals(parts[0]) && second >= 16 && second <= 31);
    }

    // WebView drops default ports from the URL it reports when navigation completes.
    private static String port(URI uri) {
        int port = uri.getPort();
        int standard = "http".equalsIgnoreCase(uri.getScheme()) ? 80 : 443;
        return port == -1 || port == standard ? "" : ":" + port;
    }

    boolean allows(String url) {
        try {
            URI target = URI.create(url);
            return web.getScheme().equalsIgnoreCase(target.getScheme())
                    && target.getRawUserInfo() == null && web.getHost().equalsIgnoreCase(target.getHost())
                    && port(web).equals(port(target));
        } catch (IllegalArgumentException badUrl) {
            return false;
        }
    }
}
