package io.turnal.lumen.tv;

public final class ServerTest {
    public static void main(String[] args) {
        Server server = new Server(" TV.Example.org:8920/jellyfin/web/index.html#!/home ");
        assert server.web.toString().equals("https://tv.example.org:8920/jellyfin/web/");
        assert new Server("https://tv.example.org").web.toString().equals("https://tv.example.org/web/");
        assert new Server(server.web.toString()).web.equals(server.web);
        assert server.allows("https://tv.example.org:8920/jellyfin/web/#/login");
        assert !server.allows("https://tv.example.org:8921/");
        assert !server.allows("https://other.example.org:8920/");
        assert !server.allows("file:///tmp/index.html");
        Server lan = new Server("http://192.168.1.50:8096/");
        assert lan.web.toString().equals("http://192.168.1.50:8096/web/");
        assert new Server(lan.web.toString()).web.equals(lan.web);
        assert lan.allows("http://192.168.1.50:8096/web/index.html#!/home");
        assert lan.allows("http://192.168.1.50:8096/Items?query=test");
        assert !lan.allows("http://192.168.1.51:8096/web/");
        assert !lan.allows("http://192.168.1.50:80/web/");
        assert !lan.allows("https://192.168.1.50:8096/web/");
        assert !lan.allows("http://user@192.168.1.50:8096/");
        assert !server.allows("http://tv.example.org:8920/");
        assert new Server("192.168.1.50:8096").web.getScheme().equals("https");
        assert new Server("HTTP://10.0.0.2:80/media/web/").web.toString().equals("http://10.0.0.2/media/web/");
        assert new Server("http://172.16.0.1").allows("http://172.16.0.1:80/");
        assert new Server("http://172.31.255.254").allows("http://172.31.255.254/");
        assert new Server("https://tv.example.org:443").allows("https://tv.example.org/");
        String peer = "192.168.1.50";
        assert Server.discoveredAddress(peer, "http://192.168.1.50:8096/").equals("http://192.168.1.50:8096");
        assert Server.discoveredAddress(peer, "https://192.168.1.50:443/media/web/").equals("https://192.168.1.50/media");
        for (String url : new String[]{"https://192.168.1.51", "https://tv.example.org", "http://192.168.1.50:0",
                "http://user@192.168.1.50", "http://192.168.1.50/?login=x", "http://192.168.1.50/#x",
                "192.168.1.50:8096", "//192.168.1.50", "ftp://192.168.1.50", "http://192.168.1.50/\u202e"}) {
            try {
                Server.discoveredAddress(peer, url);
                throw new AssertionError(url);
            } catch (IllegalArgumentException expected) {
                // Only explicit, local URLs from the responding server are offered.
            }
        }
        for (String url : new String[]{"", "http://tv.example.org", "https://user@host", "server/?key=x", "a:65536",
                "http://192.168.1.2:0", "http://172.15.1.1", "http://172.32.0.1", "http://192.169.1.2",
                "http://10.0.0.1.example.com", "http://8.8.8.8", "http://127.0.0.1", "http://169.254.1.1",
                "http://010.0.0.1", "http://10.0.256.1", "http://10.2.3", "http://10.0.0.1@host",
                "http://[::1]", "ftp://10.0.0.1", "http://10.0.0.1:8096?key=test"}) {
            try {
                new Server(url);
                throw new AssertionError(url);
            } catch (IllegalArgumentException expected) {
                // Invalid server settings stay on the setup screen.
            }
        }
    }
}
