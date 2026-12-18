package com.homesentinel.guard;

/** Gravity readings are handled on main. Luminance belongs to the analyzer only. */
final class TamperWatch {
    private long stableSince=-1, tiltedSince=-1, lastSample=-1, nextTilt;
    private double x,y,z;
    private boolean calibrated, shifted;
    boolean tilt(long now,float ax,float ay,float az) {
        double norm=Math.sqrt(ax*ax+ay*ay+az*az);
        boolean gap=lastSample>=0 && now-lastSample>1200;
        lastSample=now;
        if(gap || norm<8.5 || norm>11.2){
            stableSince=tiltedSince=-1;
            if(norm<8.5 || norm>11.2)return false;
        }
        double dot=(ax*x+ay*y+az*z)/norm;
        if(!calibrated){
            if(stableSince<0||dot<0.98){
                x=ax/norm;y=ay/norm;z=az/norm;
                stableSince=now;
            }
            if(now-stableSince>=2000)calibrated=true;
            return false;
        }
        if(dot>0.97)shifted=false;
        if(dot>0.9){tiltedSince=-1;return false;}
        if(tiltedSince<0)tiltedSince=now;
        if(shifted||now<nextTilt||now-tiltedSince<1500)return false;
        shifted=true;
        nextTilt=now+60000;
        return true;
    }

    private long blackSince=-1, previous=-1, nextCover;
    private boolean wasLit;
    boolean cover(long now,int mean,boolean torch){
        if(now-previous>2200 || torch || mean>=24)blackSince=-1;
        previous=now;
        if(torch)return false;
        if(mean>=55)wasLit=true;
        if(!wasLit||mean>=24)return false;
        if(blackSince<0)blackSince=now;
        if(now-blackSince<4000 || now<nextCover)return false;
        nextCover=now+60000;
        wasLit=false;
        return true;
    }
}
