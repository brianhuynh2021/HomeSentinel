package com.homesentinel.guard;

import java.net.URI;
import java.net.URLDecoder;
import java.util.HashMap;
import java.util.Map;

final class PairingPayload {
    final String server, camera, code;
    private PairingPayload(String server, String camera, String code) { this.server = server; this.camera = camera; this.code = code; }
    static PairingPayload parse(String value) {
        URI uri = URI.create(value);
        if (!"homesentinel".equals(uri.getScheme()) || !"pair".equals(uri.getHost()) || uri.getFragment() != null)
            throw new IllegalArgumentException("QR không phải mã ghép nối HomeSentinel.");
        Map<String, String> args = new HashMap<>();
        if (uri.getRawQuery() == null) throw new IllegalArgumentException("QR thiếu dữ liệu.");
        for (String part : uri.getRawQuery().split("&")) {
            String[] kv = part.split("=", 2);
            if (kv.length != 2 || args.put(decode(kv[0]), decode(kv[1])) != null) throw new IllegalArgumentException("QR không hợp lệ.");
        }
        String server = args.getOrDefault("server", ""), camera = args.getOrDefault("camera", ""), code = args.getOrDefault("code", "");
        URI base = URI.create(server);
        if (!"https".equals(base.getScheme()) || base.getHost() == null || base.getUserInfo() != null
                || base.getRawQuery() != null || base.getRawFragment() != null || !(base.getPath().isEmpty() || base.getPath().equals("/")))
            throw new IllegalArgumentException("Máy chủ phải là địa chỉ HTTPS hợp lệ.");
        if (!camera.matches("front|gate|back") || !code.matches("[a-f0-9]{48}")) throw new IllegalArgumentException("QR thiếu camera hoặc mã dùng một lần.");
        return new PairingPayload(server.replaceAll("/+$", ""), camera, code);
    }
    private static String decode(String text) { try { return URLDecoder.decode(text, "UTF-8"); } catch(java.io.UnsupportedEncodingException e) { throw new IllegalStateException(e); } }
}
