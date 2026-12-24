package com.homesentinel.guard;

import android.content.Context;
import android.os.SystemClock;
import androidx.camera.core.ImageProxy;
import java.nio.ByteBuffer;
import java.util.ArrayList;
import java.util.Collections;
import java.util.concurrent.ScheduledThreadPoolExecutor;
import java.util.concurrent.TimeUnit;
import org.json.JSONObject;
import org.webrtc.*;

/** All signaling and peer lifecycle work is serialized off the camera thread. */
final class LivePublisher implements AutoCloseable {
    private static final String PATH="/api/guard/device/live";
    private final ScheduledThreadPoolExecutor worker=new ScheduledThreadPoolExecutor(1);
    private final Secrets secrets;
    private volatile boolean closed;
    private PeerConnectionFactory factory;
    private PeerConnection peer;
    private VideoSource source;
    private VideoTrack track;
    private String id;
    private long lastFrame;
    private volatile long validUntil;
    private final Object frames=new Object();
    private final Context app;
    private String answer;
    private long started;
    LivePublisher(Context context,Secrets secrets){
        this.secrets=secrets;
        app=context.getApplicationContext();
        worker.scheduleWithFixedDelay(this::poll,0,3,TimeUnit.SECONDS);
    }
    private void poll(){
        try{
            if(closed)return;
            var response=GuardApi.json(secrets,PATH,new JSONObject());
            String next=response.body.optString("id","");
            if(closed||!response.ok()||next.isEmpty()){reset();return;}
            if(!next.equals(id)){
                reset();
                start(next,response.body);
            }
            if(answer==null){
                var local=peer.getLocalDescription();
                if(local!=null && (peer.iceGatheringState()==PeerConnection.IceGatheringState.COMPLETE ||
                        SystemClock.elapsedRealtime()-started>7000)){
                    var reply=GuardApi.json(secrets,PATH,new JSONObject().put("id",id).put("sdp",local.description));
                    if(!reply.ok()){reset();return;}
                    answer=local.description;
                }else if(SystemClock.elapsedRealtime()-started>15000){reset();return;}
            }
            validUntil=SystemClock.elapsedRealtime()+8000;
        }catch(Exception|LinkageError error){reset();}
    }
    private void start(String next,JSONObject request) throws Exception {
        if(factory==null){
            PeerConnectionFactory.initialize(PeerConnectionFactory.InitializationOptions.builder(app).createInitializationOptions());
            factory=PeerConnectionFactory.builder().setVideoEncoderFactory(new SoftwareVideoEncoderFactory())
                .setVideoDecoderFactory(new SoftwareVideoDecoderFactory()).createPeerConnectionFactory();
        }
        var ice=new ArrayList<PeerConnection.IceServer>();
        var list=request.getJSONArray("ice");
        for(int i=0;i<list.length();i++){
            var server=list.getJSONObject(i);
            ice.add(PeerConnection.IceServer.builder(server.getString("urls")).setUsername(server.getString("username"))
                .setPassword(server.getString("credential")).createIceServer());
        }
        var config=new PeerConnection.RTCConfiguration(ice);
        config.sdpSemantics=PeerConnection.SdpSemantics.UNIFIED_PLAN;
        peer=factory.createPeerConnection(config,new Observer());
        source=factory.createVideoSource(false);
        track=factory.createVideoTrack("guard",source);
        peer.addTrack(track,Collections.singletonList("camera"));
        started=SystemClock.elapsedRealtime();
        id=next;
        var connection=peer;
        connection.setRemoteDescription(new Sdp(){
            public void onSetSuccess(){
                connection.createAnswer(new Sdp(){
                    public void onCreateSuccess(SessionDescription result){
                        connection.setLocalDescription(new Sdp(),result);
                    }
                },new MediaConstraints());
            }
        },new SessionDescription(SessionDescription.Type.OFFER,request.getString("sdp")));
    }
    private static void copy(ImageProxy.PlaneProxy plane,ByteBuffer dest,int stride,int width,int height){
        var src=plane.getBuffer().duplicate();
        int offset=src.position();
        for(int y=0;y<height;y++){
            int row=offset+y*plane.getRowStride();
            if(plane.getPixelStride()==1){
                src.limit(src.capacity()).position(row).limit(row+width);
                dest.position(y*stride);
                dest.put(src);
            }else for(int x=0;x<width;x++)dest.put(y*stride+x,src.get(row+x*plane.getPixelStride()));
        }
        dest.rewind();
    }
    void frame(ImageProxy image,long now,boolean slow){
        if(closed||now>=validUntil||now-lastFrame<(slow?500:200))return;
        lastFrame=now;
        synchronized(frames){
            if(closed||now>=validUntil||source==null)return;
            int w=image.getWidth(),h=image.getHeight();
            var buffer=JavaI420Buffer.allocate(w,h);
            var frame=new VideoFrame(buffer,image.getImageInfo().getRotationDegrees(),image.getImageInfo().getTimestamp());
            try{
                var p=image.getPlanes();
                copy(p[0],buffer.getDataY(),buffer.getStrideY(),w,h);
                copy(p[1],buffer.getDataU(),buffer.getStrideU(),(w+1)/2,(h+1)/2);
                copy(p[2],buffer.getDataV(),buffer.getStrideV(),(w+1)/2,(h+1)/2);
                source.getCapturerObserver().onFrameCaptured(frame);
            }catch(RuntimeException ignored){validUntil=0;}
            finally{frame.release();}
        }
    }
    private void reset(){
        validUntil=0;
        id=answer=null;
        synchronized(frames){
            if(peer!=null){peer.dispose();peer=null;}
            if(track!=null){track.dispose();track=null;}
            if(source!=null){source.dispose();source=null;}
        }
    }
    public void close(){
        closed=true;
        worker.execute(()->{
            reset();
            if(factory!=null)factory.dispose();
        });
        worker.shutdown();
    }
    static class Sdp implements SdpObserver {
        public void onCreateSuccess(SessionDescription value){}
        public void onSetSuccess(){}
        public void onCreateFailure(String error){}
        public void onSetFailure(String error){}
    }
    static class Observer implements PeerConnection.Observer {
        public void onSignalingChange(PeerConnection.SignalingState state){}
        public void onIceConnectionChange(PeerConnection.IceConnectionState state){}
        public void onIceConnectionReceivingChange(boolean receiving){}
        public void onIceGatheringChange(PeerConnection.IceGatheringState state){}
        public void onIceCandidate(IceCandidate candidate){}
        public void onIceCandidatesRemoved(IceCandidate[] candidates){}
        public void onAddStream(MediaStream stream){}
        public void onRemoveStream(MediaStream stream){}
        public void onDataChannel(DataChannel channel){channel.dispose();}
        public void onRenegotiationNeeded(){}
    }
}
