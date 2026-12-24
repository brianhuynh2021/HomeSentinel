package com.homesentinel.guard;

import org.junit.Test;
import static org.junit.Assert.*;
import java.util.Arrays;

public class VehicleWatchTest {
    static VehicleWatch.Box bike(float x){
        return new VehicleWatch.Box(3,.9f,x-.1f,.3f,x+.1f,.8f);
    }
    final VehicleWatch watch=new VehicleWatch(.25f,.75f);
    final VehicleWatch.Box person=new VehicleWatch.Box(0,.8f,.55f,.2f,.7f,.9f);
    void park(){
        for(int i=0;i<=5;i++)assertNull(watch.observe(Arrays.asList(bike(.5f)),1000L*i));
    }
    @Test public void requiresSustainedProximity(){
        park();
        for(int i=6;i<16;i++)assertNull(watch.observe(Arrays.asList(person,bike(.5f)),1000L*i));
        assertEquals("person_near_vehicle",watch.observe(Arrays.asList(person,bike(.5f)),16000));
        assertNull(watch.observe(Arrays.asList(person,bike(.5f)),17000));
    }
    @Test public void crossingRequiresTwoFrames(){
        park();
        assertNull(watch.observe(Arrays.asList(bike(.68f)),6000));
        assertEquals("vehicle_shifted",watch.observe(Arrays.asList(bike(.7f)),7000));
        assertNull(watch.observe(Arrays.asList(bike(.8f)),8000));
        assertEquals("vehicle_exited",watch.observe(Arrays.asList(bike(.81f)),9000));
    }
    @Test public void occlusionIsNotAnExit(){
        park();
        for(int i=6;i<13;i++)assertNull(watch.observe(Arrays.asList(person),1000L*i));
        assertEquals("vehicle_missing",watch.observe(Arrays.asList(person),13000));
    }
    @Test public void sleepingCameraDoesNotReportMissing(){
        park();
        assertNull(watch.observe(Arrays.asList(person),30000));
    }
}
