package com.homesentinel.guard;

/** Heuristics for a mounted handset. Only wake the camera, never classify intruders. */
final class WakeSignals {
    private long impact = -1, darkSince = -1, quietUntil;
    private boolean high;
    boolean motion(long now, float x, float y, float z) {
        double delta = Math.abs(Math.sqrt(x*x+y*y+z*z) - 9.81);
        if (delta < 1) high = false;
        if (high || delta < 2.5 || now < quietUntil) return false;
        high = true;
        if (impact >= 0 && now-impact >= 80 && now-impact <= 800) {
            impact = -1;
            quietUntil = now+5000;
            return true;
        }
        impact = now;
        return false;
    }
    boolean light(long now, float lux) {
        if (lux < 8 && darkSince < 0) darkSince = now;
        if (lux < 35) return false;
        boolean rose = darkSince >= 0 && now-darkSince >= 2_000;
        darkSince = -1;
        return rose;
    }
}
