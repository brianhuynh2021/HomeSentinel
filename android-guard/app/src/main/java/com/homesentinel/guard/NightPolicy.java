package com.homesentinel.guard;

/** Times are elapsedRealtime milliseconds, never wall time. */
final class NightPolicy {
    static final int LIGHT_MS=5_000;
    private volatile long until=-1;
    private long next;
    private int[] previous;
    private int repeated;
    boolean active(long now){return now<until;}
    boolean trigger(long now,boolean dark,boolean evidence,boolean manual,boolean safe){
        if(!safe || now<next || (!manual && !(dark && evidence)))return false;
        until=now+LIGHT_MS;
        next=now+30_000;
        return true;
    }
    void abort(){until=-1;}
    void resetMotion(){previous=null;repeated=0;}
    boolean motion(int[] pixels){
        if(previous==null){previous=pixels.clone();return false;}
        int sum=0,changed=0;
        for(int i=0;i<pixels.length;i++)sum+=pixels[i]-previous[i];
        int drift=sum/pixels.length;
        for(int i=0;i<pixels.length;i++){
            int delta=pixels[i]-previous[i];
            if(Math.abs(delta)>24 && Math.abs(delta-drift)>24)changed++;
            previous[i]=pixels[i];
        }
        repeated=changed>pixels.length/16?repeated+1:0;
        return repeated>=2;
    }
    // Coarse sharpness proxy on the same 40x30 luminance grid.
    static int quality(int[] pixels){
        int quality=0;
        for(int i=1;i<pixels.length;i++){
            if(i%40!=0)quality+=Math.abs(pixels[i]-pixels[i-1]);
            if(pixels[i]<15||pixels[i]>245)quality-=12;
        }
        return quality;
    }
    static final class Burst {
        private int frames,people,bestScore=Integer.MIN_VALUE;
        byte[] bestImage;
        long bestAt;
        boolean complete(){return frames>=4;}
        boolean confirmed(){return people>=2 && bestImage!=null;}
        boolean add(boolean person,int score,long capturedAt){
            if(complete())return false;
            frames++;
            if(!person)return false;
            people++;
            if(score<=bestScore)return false;
            bestAt=capturedAt;
            bestScore=score;
            return true;
        }
        void clear(){frames=people=0;bestScore=Integer.MIN_VALUE;bestImage=null;bestAt=0;}
    }
}
