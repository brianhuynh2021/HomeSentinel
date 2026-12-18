package com.homesentinel.guard;
import static org.junit.Assert.*;
import org.junit.Test;

public class TamperWatchTest {
    @Test public void tiltMustPersistAndReturnToReferenceBeforeRearming() {
        var watch=new TamperWatch();
        for(int i=0;i<=16;i++)assertFalse(watch.tilt(i*200,0,9.81f,0));
        assertFalse(watch.tilt(3500,9.81f,0,0));
        assertFalse(watch.tilt(3700,0,9.81f,0));
        for(int i=0;i<8;i++)assertFalse(watch.tilt(4000+i*200,9.81f,0,0));
        assertTrue(watch.tilt(5600,9.81f,0,0));
        assertFalse(watch.tilt(66000,9.81f,0,0));
        assertFalse(watch.tilt(67000,0,9.81f,0));
        assertFalse(watch.tilt(68000,9.81f,0,0));
        assertFalse(watch.tilt(69000,9.81f,0,0));
        assertTrue(watch.tilt(70000,9.81f,0,0));
    }
    @Test public void blackFramesRequireEarlierLightAndContinuousSamples() {
        var watch=new TamperWatch();
        for(int i=0;i<9;i++)assertFalse(watch.cover(i*1000,17,false));
        assertFalse(watch.cover(9000,90,false));
        assertFalse(watch.cover(10000,16,false));
        assertFalse(watch.cover(11000,16,true));
        assertFalse(watch.cover(12000,16,false));
        for(int i=0;i<4;i++)assertFalse(watch.cover(70000+i*1000,16,false));
        assertTrue(watch.cover(74000,16,false));
        assertFalse(watch.cover(75000,16,false));
    }
}
