package com.homesentinel.guard;
import static org.junit.Assert.*;
import org.junit.Test;

public class NightPolicyTest {
    @Test public void darknessAloneDoesNotTriggerAndNoFeedbackFromOwnLight(){
        NightPolicy policy=new NightPolicy();
        assertFalse(policy.trigger(0,true,false,false,true));
        assertFalse(policy.trigger(1,false,true,false,true));
        assertFalse(policy.trigger(2,true,true,false,false));
        assertTrue(policy.trigger(3,true,true,false,true));
        assertTrue(policy.active(5002));
        assertFalse(policy.active(5003));
        assertFalse(policy.trigger(7000,true,true,false,true));
        assertTrue(policy.trigger(30003,true,true,false,true));
        policy.abort();
        assertFalse(policy.active(30004));
    }
    @Test public void requiresRepeatMotionAndIgnoresUniformExposure(){
        NightPolicy p=new NightPolicy();
        int[] frame=new int[1200];
        assertFalse(p.motion(frame));
        java.util.Arrays.fill(frame,35);
        assertFalse(p.motion(frame));
        java.util.Arrays.fill(frame,0,160,90);
        assertFalse(p.motion(frame));
        java.util.Arrays.fill(frame,0,160,35);
        assertTrue(p.motion(frame));
    }
    @Test public void burstKeepsBestPersonFrameAndNeedsTwoDetections(){
        NightPolicy.Burst burst=new NightPolicy.Burst();
        assertFalse(burst.add(false,999,100));
        assertTrue(burst.add(true,10,200));
        burst.bestImage=new byte[]{1};
        assertFalse(burst.confirmed());
        assertTrue(burst.add(true,42,300));
        burst.bestImage=new byte[]{2};
        assertFalse(burst.add(true,21,400));
        assertTrue(burst.complete());
        assertFalse(burst.add(true,100,500));
        assertTrue(burst.confirmed());
        assertEquals(300,burst.bestAt);
        GuardPolicy guard=new GuardPolicy();
        assertTrue(guard.confirmed(300));
        assertFalse(guard.confirmed(10000));
        burst.clear();
        assertNull(burst.bestImage);
        assertFalse(burst.confirmed());
    }
}
