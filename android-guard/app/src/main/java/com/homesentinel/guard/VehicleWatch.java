package com.homesentinel.guard;

import java.util.List;

/** One parked vehicle per fixed camera. Coordinates normalized after rotation. */
final class VehicleWatch {
    record Box(int kind,float score,float left,float top,float right,float bottom) {
        float x(){return (left+right)/2;}
        float y(){return (top+bottom)/2;}
        double distance(Box other){return Math.hypot(x()-other.x(),y()-other.y());}
        boolean near(Box person){
            return person.kind==0 && person.right>=left-.08 && person.left<=right+.08
                && person.bottom>=top-.08 && person.top<=bottom+.08;
        }
    }
    static String label(int kind){
        return switch(kind){
            case 0 -> "Person";
            case 1 -> "Bicycle";
            case 2 -> "Car";
            case 3 -> "Motorbike";
            case 5 -> "Bus";
            case 7 -> "Truck";
            default -> null;
        };
    }
    private Box origin,last;
    private long since,seen,frame,nearAt=-1;
    private boolean armed,notified;
    private int moved,outside;
    private final float left,right;
    VehicleWatch(float left,float right){this.left=left;this.right=right;}
    void drawZone(android.graphics.Canvas canvas,android.graphics.Paint paint,int w,int h){
        paint.setStyle(android.graphics.Paint.Style.STROKE);
        paint.setColor(android.graphics.Color.GREEN);
        canvas.drawRect(left*w,1,right*w,h-1,paint);
    }
    private boolean inside(Box b){return b.x()>=left && b.x()<=right;}
    private void clear(){
        last=origin=null;
        armed=notified=false;
        nearAt=-1;
        outside=moved=0;
    }
    String observe(List<Box> boxes,long now){
        if(now-frame>4000)clear();
        frame=now;
        Box best=null;
        for(Box b:boxes){
            if(b.kind==0)continue;
            if(last==null){
                if(inside(b)&&(best==null||b.score>best.score))best=b;
            }else if(b.kind==last.kind && b.distance(last)<.32 &&
                    (best==null||b.distance(last)<best.distance(last)))best=b;
        }
        if(best==null){
            nearAt=-1;
            moved=outside=0;
            if(last!=null && now-seen>=8000){
                boolean lost=armed;
                clear();
                if(lost)return "vehicle_missing";
            }
            return null;
        }
        seen=now;
        if(!armed && (origin==null||best.distance(origin)>.06)){
            clear();
            if(!inside(best))return null;
            origin=best;
            since=now;
        }
        last=best;
        if(now-since<5000)return null;
        armed=true;
        outside=inside(best)?0:outside+1;
        if(outside>=2){clear();return "vehicle_exited";}
        moved=best.distance(origin)>.12?moved+1:0;
        if(moved==2)return "vehicle_shifted";
        if(boxes.stream().noneMatch(last::near)){nearAt=-1;notified=false;}
        else if(nearAt<0)nearAt=now;
        else if(!notified && now-nearAt>=10000){
            notified=true;
            return "person_near_vehicle";
        }
        return null;
    }
}
