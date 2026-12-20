package io.turnal.lumen.tv;

import java.io.IOException;
import java.net.DatagramPacket;
import java.net.DatagramSocket;
import java.net.InetAddress;
import java.net.SocketTimeoutException;
import java.nio.charset.StandardCharsets;
import java.util.HashSet;
import java.util.Set;
import java.util.concurrent.TimeUnit;
import java.util.function.BiConsumer;
import org.json.JSONException;
import org.json.JSONObject;

/** One short Jellyfin discovery window, owned by the visible setup screen. */
final class Discovery {
    private static final byte[] QUERY = "who is JellyfinServer?".getBytes(StandardCharsets.UTF_8);
    private volatile DatagramSocket socket;
    private volatile boolean canceled;

    void cancel() {
        canceled = true;
        DatagramSocket current = socket;
        if (current != null) current.close();
    }

    void search(BiConsumer<String, String> found) {
        try (DatagramSocket udp = new DatagramSocket()) {
            socket = udp;
            if (canceled) return;
            udp.setBroadcast(true);
            DatagramPacket query = new DatagramPacket(QUERY, QUERY.length,
                    InetAddress.getByName("255.255.255.255"), 7359);
            byte[] buffer = new byte[4096];
            Set<String> seen = new HashSet<>();
            for (int attempt = 0; attempt < 2 && !canceled; attempt++) {
                udp.send(query);
                long end = System.nanoTime() + TimeUnit.MILLISECONDS.toNanos(1500);
                while (!canceled && seen.size() < 10) {
                    long remaining = end - System.nanoTime();
                    if (remaining <= 0) break;
                    udp.setSoTimeout(1 + (int) TimeUnit.NANOSECONDS.toMillis(remaining));
                    DatagramPacket reply = new DatagramPacket(buffer, buffer.length);
                    try {
                        udp.receive(reply);
                    } catch (SocketTimeoutException timeout) {
                        break;
                    }
                    accept(reply, seen, found);
                }
                if (!seen.isEmpty()) break;
            }
        } catch (IOException | SecurityException unavailable) {
            // Local discovery can be blocked even when a manually entered address works.
        }
    }

    static void accept(DatagramPacket reply, Set<String> seen, BiConsumer<String, String> found) {
        try {
            JSONObject data = new JSONObject(new String(reply.getData(), reply.getOffset(),
                    reply.getLength(), StandardCharsets.UTF_8));
            if (!(data.opt("Id") instanceof String) || data.getString("Id").trim().isEmpty()) return;
            String address = Server.discoveredAddress(reply.getAddress().getHostAddress(), data.getString("Address"));
            if (!seen.add(address)) return;
            String name = data.opt("Name") instanceof String ? data.getString("Name") : "";
            name = name.replaceAll("[\\p{Cc}\\p{Cf}\\p{Zl}\\p{Zp}]", " ").trim();
            found.accept(name.isEmpty() ? "Jellyfin" : name, address);
        } catch (JSONException | IllegalArgumentException ignored) {
            // Discard malformed and unrelated replies without losing the rest of the results.
        }
    }
}
