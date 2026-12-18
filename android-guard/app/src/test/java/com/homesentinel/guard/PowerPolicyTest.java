package com.homesentinel.guard;

import static org.junit.Assert.*;
import org.junit.Test;

public class PowerPolicyTest {
    @Test public void eventWaitsIndefinitelyAndCapsNoisyWindows() {
        PowerPolicy p = new PowerPolicy(PowerPolicy.Mode.EVENT, 0);
        assertFalse(p.due(3_600_000));
        assertTrue(p.open(3_600_000, true));
        p.firstFrame(3_601_000);
        assertFalse(p.finished(3_615_999));
        for (int i=1;i<=6;i++) p.extend(3_601_000 + i*9_000);
        assertTrue(p.finished(3_661_000));
        p.close(3_661_000, false);
        assertFalse(p.open(3_662_000,true));
        assertTrue(p.open(3_664_000,true));
    }
    @Test public void balancedSleepsBetweenChecksAndAdaptsToLowPower() {
        PowerPolicy p = new PowerPolicy(PowerPolicy.Mode.BALANCED, 0);
        assertFalse(p.due(59_999));
        assertTrue(p.due(60_000));
        assertTrue(p.open(60_000,false));
        assertFalse(p.finished(71_000)); // cold start is outside the frame budget
        p.firstFrame(72_000);
        p.firstFrame(73_000);
        assertTrue(p.finished(82_000));
        p.close(82_000,true);
        assertFalse(p.due(142_000));
        assertTrue(p.due(202_000));
        assertTrue(p.open(150_000,true));
        p.firstFrame(151_000);
        assertFalse(p.finished(165_000));
    }
    @Test public void lowBatteryStartAndRearmDelay() {
        PowerPolicy p = new PowerPolicy(PowerPolicy.Mode.BALANCED,0,true);
        assertFalse(p.due(119_999));
        assertTrue(p.due(120_000));
        p.close(120_000,false);
        assertEquals(2000,p.restRemaining(121_000));
        assertEquals(0,p.restRemaining(123_000));
    }
    @Test public void continuousNeverSleeps() {
        PowerPolicy p = new PowerPolicy(PowerPolicy.Mode.CONTINUOUS, 0);
        assertTrue(p.due(0));
        assertTrue(p.open(0,false));
        p.firstFrame(500);
        assertFalse(p.finished(86_400_000));
    }
    @Test public void rejectIsolatedJoltAndSteadyLight() {
        WakeSignals s = new WakeSignals();
        assertFalse(s.motion(0,0,0,9.8f));
        assertFalse(s.motion(2100,0,0,14));
        assertFalse(s.motion(3100,0,0,9.8f));
        assertFalse(s.motion(3200,0,0,13));
        assertFalse(s.motion(3250,0,0,14)); // one continuous impact
        assertFalse(s.motion(3300,0,0,9.8f));
        assertTrue(s.motion(3400,0,0,14));
        assertFalse(s.motion(3600,0,0,15));
        assertFalse(s.light(0,100));
        assertFalse(s.light(10,2));
        assertTrue(s.light(3000,80));
        assertFalse(s.light(3500,100));
    }
    @Test public void reserveNeedsHistoryAndResetsOnCharge() {
        BatteryTrend b = new BatteryTrend();
        assertEquals(-1,b.minutes(0,80,false));
        assertEquals(-1,b.minutes(60_000,79,false));
        assertEquals(-1,b.minutes(900_000,78,false));
        assertEquals(285,b.minutes(900_000,77,false));
        assertEquals(-1,b.minutes(901_000,78,true));
        assertEquals(-1,b.minutes(902_000,77,false));
        assertEquals(0,b.minutes(903_000,19,false));
    }
}
