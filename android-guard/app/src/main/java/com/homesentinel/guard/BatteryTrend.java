package com.homesentinel.guard;

/** Session-only estimate of time to 20%, based on observed discharge. */
final class BatteryTrend {
    private int start = -1, last;
    private long since;
    long minutes(long now, int percent, boolean charging) {
        if (charging || percent < 0 || percent > 100) {
            start = -1;
            return -1;
        }
        if (start < 0 || percent > last) {
            start = percent;
            since = now;
        }
        last = percent;
        if (percent <= 20) return 0;
        if (now-since < 900_000 || start-percent < 3) return -1;
        return (now-since)*(percent-20)/(start-percent)/60_000;
    }
}
