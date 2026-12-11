package com.homesentinel.guard;
import org.junit.Test;
import static org.junit.Assert.*;
public class GuardPolicyTest {
    @Test public void requiresConfirmationAndLimitsRepeatedAlerts() {
        GuardPolicy p = new GuardPolicy();
        assertFalse(p.shouldAlert(true, 0)); assertTrue(p.shouldAlert(true, 1_000));
        assertFalse(p.shouldAlert(true, 2_000)); assertFalse(p.shouldAlert(true, 30_000));
        assertTrue(p.shouldAlert(true, 31_000));
        assertFalse(p.shouldAlert(false, 40_000)); assertFalse(p.shouldAlert(true, 41_000));
        assertFalse(p.shouldAlert(true, 42_000));
    }
    @Test public void handlesOvernightWindowAndBoundedBackoff() {
        assertTrue(GuardPolicy.inWindow(23*60,22*60,6*60)); assertTrue(GuardPolicy.inWindow(5*60,22*60,6*60));
        assertFalse(GuardPolicy.inWindow(6*60,22*60,6*60)); assertTrue(GuardPolicy.inWindow(500,0,0));
        assertEquals(5_000,GuardPolicy.retryDelay(1)); assertEquals(300_000,GuardPolicy.retryDelay(100));
    }
}
