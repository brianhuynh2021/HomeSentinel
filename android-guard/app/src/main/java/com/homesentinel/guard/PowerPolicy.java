package com.homesentinel.guard;

/** Main-thread camera windows. All timestamps use elapsedRealtime. */
final class PowerPolicy {
    enum Mode { EVENT, BALANCED, CONTINUOUS }
    final Mode mode;
    private long nextCheck, notBefore, deadline, cap;
    private boolean active, triggered, started;

    PowerPolicy(Mode mode, long now) {
        this(mode,now,false);
    }
    PowerPolicy(Mode mode, long now, boolean conserve) {
        this.mode = mode;
        close(now, conserve);
        notBefore = now;
    }
    boolean due(long now) {
        return !active && (mode == Mode.CONTINUOUS || mode == Mode.BALANCED && now >= nextCheck);
    }
    long restRemaining(long now) {
        return Math.max(0, notBefore-now);
    }
    boolean open(long now, boolean event) {
        if (active || now < notBefore) return false;
        active = true;
        triggered = event;
        return true;
    }
    void firstFrame(long now) {
        if (!active || started) return;
        started = true;
        cap = now + 60_000;
        deadline = now + (triggered ? 15_000 : 10_000);
    }
    void extend(long now) {
        if (!active) return;
        triggered = true;
        if (started) deadline = Math.min(cap, Math.max(deadline, now + 15_000));
    }
    boolean finished(long now) {
        return mode != Mode.CONTINUOUS && started && now >= deadline;
    }
    void close(long now, boolean conserve) {
        active = started = false;
        nextCheck = now + (conserve ? 120_000 : 60_000);
        notBefore = now + 3_000;
    }
}
