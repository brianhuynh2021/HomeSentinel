package com.homesentinel.guard;

/** Pure decisions, measured with a monotonic clock by the caller. */
final class GuardPolicy {
    static final long ALERT_GAP_MS = 30_000;
    private long lastSeen = -1, lastAlert = -1;
    private int consecutive;
    void resetFrames(){lastSeen=-1;consecutive=0;}
    boolean shouldAlert(boolean person, long now) {
        if (!person) { if (lastSeen < 0 || now - lastSeen > 5_000) consecutive = 0; return false; }
        if (lastSeen < 0 || now - lastSeen > 3_000) consecutive = 0;
        lastSeen = now;
        consecutive++;
        return consecutive >= 2 && confirmed(now);
    }
    boolean confirmed(long now) {
        if (lastAlert >= 0 && now - lastAlert < ALERT_GAP_MS) return false;
        lastAlert = now;
        return true;
    }
    static long retryDelay(int attempts) { return Math.min(300_000L, 5_000L << Math.min(Math.max(attempts - 1, 0), 6)); }
    static boolean inWindow(int minute, int start, int end) {
        return start == end || (start < end ? minute >= start && minute < end : minute >= start || minute < end);
    }
}
