package dev.landon.board;

import java.net.DatagramPacket;
import java.net.DatagramSocket;
import java.net.InetAddress;
import java.net.InetSocketAddress;
import java.net.InterfaceAddress;
import java.net.NetworkInterface;
import java.net.Socket;
import java.net.SocketTimeoutException;
import java.nio.charset.StandardCharsets;
import java.util.ArrayList;
import java.util.Collections;
import java.util.List;

/** Finds The Button on this network (TvServer.cs answers): asks everyone once, and waits a moment for its port. */
final class Finder {
    static final int PORT = 8790;
    private static final String QUESTION = "THE-BUTTON-TV?", REPLY = "THE-BUTTON-TV ";

    private Finder() { }

    /** "192.168.1.20:8790", or null when nobody answered within {@code wait} ms. */
    static String ask(List<InetAddress> where, int port, int wait) {
        try (DatagramSocket s = new DatagramSocket()) {
            s.setBroadcast(true);
            byte[] q = QUESTION.getBytes(StandardCharsets.US_ASCII);
            for (InetAddress a : where) {
                try { s.send(new DatagramPacket(q, q.length, a, port)); } catch (Exception e) { /* that network is gone */ }
            }
            long end = System.nanoTime() + wait * 1000000L;
            byte[] buf = new byte[64];
            while (true) {
                int left = (int) ((end - System.nanoTime()) / 1000000L);
                if (left <= 0) return null;
                s.setSoTimeout(left);
                DatagramPacket p = new DatagramPacket(buf, buf.length);
                try { s.receive(p); } catch (SocketTimeoutException e) { return null; }
                int found = port(new String(buf, 0, p.getLength(), StandardCharsets.US_ASCII));
                if (found > 0) return p.getAddress().getHostAddress() + ":" + found;
            }
        } catch (Exception e) { return null; }
    }

    /** The port in an answer; 0 when it isn't one. */
    static int port(String answer) {
        if (!answer.startsWith(REPLY)) return 0;
        try {
            int n = Integer.parseInt(answer.substring(REPLY.length()).trim());
            return n > 0 && n < 65536 ? n : 0;
        } catch (NumberFormatException e) { return 0; }
    }

    /** Everyone on each network this TV is on. */
    static List<InetAddress> everyone() {
        List<InetAddress> all = new ArrayList<>();
        try {
            for (NetworkInterface n : Collections.list(NetworkInterface.getNetworkInterfaces())) {
                if (!n.isUp() || n.isLoopback()) continue;
                for (InterfaceAddress a : n.getInterfaceAddresses()) if (a.getBroadcast() != null) all.add(a.getBroadcast());
            }
            if (all.isEmpty()) all.add(InetAddress.getByName("255.255.255.255"));
        } catch (Exception e) { /* no network right now */ }
        return all;
    }

    /** Something answers at "address:port" (the PC from last time). */
    static boolean answers(String at, int wait) {
        int c = at.lastIndexOf(':');
        if (c < 1) return false;
        try (Socket s = new Socket()) {
            s.connect(new InetSocketAddress(at.substring(0, c), Integer.parseInt(at.substring(c + 1))), wait);
            return true;
        } catch (Exception e) { return false; }
    }
}
