package com.homesentinel.guard;

import android.Manifest;
import android.app.Notification;
import android.app.NotificationChannel;
import android.app.NotificationManager;
import android.app.PendingIntent;
import android.content.Intent;
import android.content.pm.PackageManager;
import android.content.pm.ServiceInfo;
import android.graphics.Bitmap;
import android.graphics.Matrix;
import android.os.BatteryManager;
import android.os.Build;
import android.os.Handler;
import android.os.IBinder;
import android.os.Looper;
import android.os.PowerManager;
import android.os.SystemClock;
import android.util.Size;
import androidx.annotation.Nullable;
import androidx.camera.core.Camera;
import androidx.camera.core.CameraSelector;
import androidx.camera.core.ImageAnalysis;
import androidx.camera.core.ImageProxy;
import androidx.camera.lifecycle.ProcessCameraProvider;
import androidx.core.content.ContextCompat;
import androidx.lifecycle.LifecycleService;
import org.json.JSONObject;
import java.io.ByteArrayOutputStream;
import java.time.LocalTime;
import java.util.concurrent.Executors;
import java.util.concurrent.ExecutorService;
import java.util.concurrent.atomic.AtomicBoolean;

public final class GuardService extends LifecycleService {
    static final String STOP="com.homesentinel.guard.STOP",TORCH="com.homesentinel.guard.TORCH",TEST="com.homesentinel.guard.TEST";
    static volatile boolean running=false,watching=false,torch=false;
    static volatile String status="Chưa bật canh phòng.",network="Chưa kết nối.";
    static volatile long lastFrame=0;
    private final Handler main=new Handler(Looper.getMainLooper());
    private final ExecutorService analysis=Executors.newSingleThreadExecutor(),net=Executors.newSingleThreadExecutor();
    private final AtomicBoolean testPhoto=new AtomicBoolean(),networkBusy=new AtomicBoolean();
    private final GuardPolicy policy=new GuardPolicy();
    private volatile boolean closing;
    private volatile long sampleAt;
    private long startedAt,wakeRenewAt;
    private Secrets secrets;private PhotoQueue queue;private PersonDetector detector;
    private ProcessCameraProvider provider;private Camera camera;
    private PowerManager.WakeLock wake;
    private PowerManager.OnThermalStatusChangedListener thermalListener;
    private String torchMode="off";private int torchStart=22*60,torchEnd=6*60;

    @Override public void onCreate(){
        super.onCreate();running=true;watching=false;torch=false;lastFrame=0;closing=false;startedAt=SystemClock.elapsedRealtime();
        status="Đang chuẩn bị camera và kết nối…";
        NotificationManager nm=getSystemService(NotificationManager.class);
        nm.createNotificationChannel(new NotificationChannel("guard","Canh phòng",NotificationManager.IMPORTANCE_LOW));
        secrets=new Secrets(this);queue=new PhotoQueue(this);
        if(ContextCompat.checkSelfPermission(this,Manifest.permission.CAMERA)!=PackageManager.PERMISSION_GRANTED){closing=true;status="Cần quyền camera để bật canh phòng.";stopSelf();return;}
        try{
            if(Build.VERSION.SDK_INT>=30)startForeground(41,notification(),ServiceInfo.FOREGROUND_SERVICE_TYPE_CAMERA);else startForeground(41,notification());
        }catch(SecurityException|IllegalStateException e){closing=true;status="Android chưa cho phép mở camera. Hãy mở app rồi bật lại.";stopSelf();return;}
        if(Build.VERSION.SDK_INT>=29){
            thermalListener=level->{if(level>=PowerManager.THERMAL_STATUS_SEVERE)fail("Máy quá nóng, đã dừng canh phòng.");};
            getSystemService(PowerManager.class).addThermalStatusListener(getMainExecutor(),thermalListener);
        }
    }
    @Override public int onStartCommand(Intent intent,int flags,int startId){
        super.onStartCommand(intent,flags,startId);
        if(closing)return START_NOT_STICKY;
        if(intent==null){finishQuietly();return START_NOT_STICKY;}
        String action=intent.getAction();
        if(STOP.equals(action)){finishQuietly();return START_NOT_STICKY;}
        if(TEST.equals(action)){testPhoto.set(true);return START_NOT_STICKY;}
        if(TORCH.equals(action)){torchMode=intent.getStringExtra("torchMode");updateTorch();return START_NOT_STICKY;}
        if(camera!=null||networkBusy.get())return START_NOT_STICKY;
        torchMode=intent.getStringExtra("torchMode");if(torchMode==null)torchMode="off";
        torchStart=intent.getIntExtra("torchStart",22*60);torchEnd=intent.getIntExtra("torchEnd",6*60);
        if(!secrets.paired()||ContextCompat.checkSelfPermission(this,Manifest.permission.CAMERA)!=PackageManager.PERMISSION_GRANTED){fail("Cần ghép nối và cấp quyền camera.");return START_NOT_STICKY;}
        networkBusy.set(true);
        net.execute(()->{
            try{
                GuardApi.Response response=GuardApi.json(secrets,"/api/guard/device/status",null);
                if(!response.ok()||!response.body.optBoolean("mailReady")||!response.body.optBoolean("recipientConfigured")){
                    fail("Máy chủ chưa sẵn sàng: kiểm tra ghép nối, SMTP và email nhận.");return;
                }
                analysis.execute(()->{
                    try{detector=new PersonDetector(this);main.post(this::openCamera);}
                    catch(Exception e){fail("Không khởi tạo được AI. Canh phòng đã dừng.");}
                });
            }catch(Exception e){fail("Không kết nối được HTTPS. Kiểm tra Wi-Fi, địa chỉ máy chủ và chứng chỉ.");}
            finally{networkBusy.set(false);}
        });
        return START_NOT_STICKY;
    }
    private void openCamera(){
        if(closing)return;
        if(Build.VERSION.SDK_INT>=29&&getSystemService(PowerManager.class).getCurrentThermalStatus()>=PowerManager.THERMAL_STATUS_SEVERE){fail("Máy đang quá nóng. Hãy để máy nguội rồi bật lại.");return;}
        var future=ProcessCameraProvider.getInstance(this);
        future.addListener(()->{
            if(closing)return;
            try{
                provider=future.get();
                if(!provider.hasCamera(CameraSelector.DEFAULT_BACK_CAMERA))throw new IllegalStateException("No back camera");
                ImageAnalysis useCase=new ImageAnalysis.Builder().setTargetResolution(new Size(640,480))
                        .setBackpressureStrategy(ImageAnalysis.STRATEGY_KEEP_ONLY_LATEST).build();
                useCase.setAnalyzer(analysis,this::analyze);
                camera=provider.bindToLifecycle(this,CameraSelector.DEFAULT_BACK_CAMERA,useCase);
                startedAt=SystemClock.elapsedRealtime();
                camera.getCameraInfo().getTorchState().observe(this,value->torch=value==androidx.camera.core.TorchState.ON);
                camera.getCameraInfo().getCameraState().observe(this,state->{if(state.getError()!=null)fail("Camera gặp lỗi. Hãy mở app và bật lại.");});
                wake=getSystemService(PowerManager.class).newWakeLock(PowerManager.PARTIAL_WAKE_LOCK,"HomeSentinel:guard");
                // Held only for the explicitly armed service; released on every stop/error path.
                wake.acquire(java.util.concurrent.TimeUnit.HOURS.toMillis(12));wakeRenewAt=SystemClock.elapsedRealtime()+java.util.concurrent.TimeUnit.HOURS.toMillis(10);updateTorch();main.post(tick);
            }catch(Exception e){fail("Không mở được camera sau. Canh phòng đã dừng.");}
        },ContextCompat.getMainExecutor(this));
    }
    private void analyze(ImageProxy image){
        Bitmap bitmap=null;
        try{
            if(closing)return;long now=SystemClock.elapsedRealtime();
            if(now-sampleAt<1_000)return;sampleAt=now;
            bitmap=image.toBitmap();int degrees=image.getImageInfo().getRotationDegrees();
            if(degrees!=0){Matrix m=new Matrix();m.postRotate(degrees);Bitmap upright=Bitmap.createBitmap(bitmap,0,0,bitmap.getWidth(),bitmap.getHeight(),m,true);if(upright!=bitmap)bitmap.recycle();bitmap=upright;}
            if(Math.max(bitmap.getWidth(),bitmap.getHeight())>640){
                float scale=640f/Math.max(bitmap.getWidth(),bitmap.getHeight());
                Bitmap smaller=Bitmap.createScaledBitmap(bitmap,Math.max(1,Math.round(bitmap.getWidth()*scale)),Math.max(1,Math.round(bitmap.getHeight()*scale)),true);
                if(smaller!=bitmap)bitmap.recycle();bitmap=smaller;
            }
            boolean person=detector.hasPerson(bitmap);
            if(closing)return;
            lastFrame=now;watching=true;status="Đang canh phòng · AI nhận diện người trên điện thoại.";
            boolean test=testPhoto.getAndSet(false);
            boolean alert=policy.shouldAlert(person,lastFrame);
            if(test||alert){
                ByteArrayOutputStream out=new ByteArrayOutputStream();bitmap.compress(Bitmap.CompressFormat.JPEG,75,out);
                if(out.size()>PhotoQueue.MAX_BYTES){out.reset();bitmap.compress(Bitmap.CompressFormat.JPEG,45,out);}
                int dropped=queue.add(test?"test":"person",out.toByteArray(),System.currentTimeMillis());
                network=dropped>0?"Hàng đợi đầy/hết hạn: đã bỏ "+dropped+" ảnh cũ.":"Đã lưu ảnh mã hóa, đang chờ gửi.";
            }
        }catch(Exception e){fail("Không phân tích hoặc lưu được ảnh. Canh phòng đã dừng.");}
        finally{if(bitmap!=null)bitmap.recycle();image.close();}
    }
    private final Runnable tick=new Runnable(){@Override public void run(){
        if(closing)return;
        long now=SystemClock.elapsedRealtime();
        if((lastFrame==0&&now-startedAt>30_000)||(lastFrame>0&&now-lastFrame>15_000)){fail("Không có khung hình mới. Canh phòng đã dừng.");return;}
        if(wake!=null&&now>=wakeRenewAt){if(wake.isHeld())wake.release();wake.acquire(java.util.concurrent.TimeUnit.HOURS.toMillis(12));wakeRenewAt=now+java.util.concurrent.TimeUnit.HOURS.toMillis(10);}
        updateTorch();getSystemService(NotificationManager.class).notify(41,notification());
        if(networkBusy.compareAndSet(false,true))net.execute(()->{try{heartbeat("watching");uploadNext();}finally{networkBusy.set(false);}});
        main.postDelayed(this,15_000);
    }};
    private void updateTorch(){
        if(camera==null||closing)return;
        LocalTime now=LocalTime.now();boolean wanted="on".equals(torchMode)||"schedule".equals(torchMode)&&GuardPolicy.inWindow(now.getHour()*60+now.getMinute(),torchStart,torchEnd);
        if(!camera.getCameraInfo().hasFlashUnit()){
            torch=false;if(wanted)network="Camera này không có đèn flash.";return;
        }
        if(wanted==torch)return;
        final boolean target=wanted;var result=camera.getCameraControl().enableTorch(wanted);
        result.addListener(()->{try{result.get();torch=target;}catch(Exception e){torch=false;network="Không điều khiển được đèn flash.";}},ContextCompat.getMainExecutor(this));
    }
    private void heartbeat(String state){
        try{
            long age=lastFrame==0?86400:Math.min(86400,(SystemClock.elapsedRealtime()-lastFrame)/1000);
            int battery=getSystemService(BatteryManager.class).getIntProperty(BatteryManager.BATTERY_PROPERTY_CAPACITY);
            JSONObject body=new JSONObject().put("state",state).put("frameAgeSeconds",state.equals("watching")?age:JSONObject.NULL)
                    .put("torch",state.equals("watching")&&torch).put("batteryPercent",battery>=0&&battery<=100?battery:JSONObject.NULL);
            GuardApi.Response response=GuardApi.json(secrets,"/api/guard/device/heartbeat",body);
            if(response.code==401||response.code==403){fail("Ghép nối đã bị thu hồi. Hãy ghép nối lại.");return;}
            if(!response.ok())network="Chưa gửi được trạng thái. Sẽ thử lại.";
        }catch(Exception e){network="Mất kết nối máy chủ. Ảnh được giữ tạm trên máy.";}
    }
    private void uploadNext(){
        if(closing)return;
        PhotoQueue.Item item=null;
        try{
            int expired=queue.expire(System.currentTimeMillis());if(expired>0)network="Đã bỏ "+expired+" ảnh hết hạn hoặc vượt số lần thử.";
            item=queue.next(System.currentTimeMillis());if(item==null)return;
            GuardApi.Response response=GuardApi.request(secrets.server(),"/api/guard/device/photo?camera="+secrets.camera()+"&reason="+item.reason,"POST",secrets.token(),item.jpeg,item.id,item.created);
            String delivery=response.body.optString("status","");
            if(response.ok()&&delivery.equals("sent")){queue.remove(item.id);network="Máy chủ đã gửi email qua SMTP · còn "+queue.count()+" ảnh chờ.";}
            else if(response.ok()&&delivery.equals("unknown")){queue.remove(item.id);network="Chưa xác nhận được email; không gửi lại để tránh trùng. Hãy kiểm tra hộp thư.";}
            else if(response.code==401||response.code==403){fail("Ghép nối đã bị thu hồi. Hãy ghép nối lại.");}
            else if(response.code==400||response.code==409||response.code==413){queue.remove(item.id);network="Máy chủ từ chối ảnh ("+response.code+"). Hãy kiểm tra cấu hình.";}
            else{queue.retry(item,System.currentTimeMillis());network="Chưa gửi được ảnh. Đang chờ thử lại.";}
        }catch(Exception e){if(item==null){fail("Không đọc được hàng đợi ảnh. Hãy kiểm tra bộ nhớ hoặc ghép nối lại.");return;}queue.retry(item,System.currentTimeMillis());network="Chưa kết nối được máy chủ; ảnh vẫn ở hàng đợi mã hóa.";}
    }
    private Notification notification(){
        PendingIntent open=PendingIntent.getActivity(this,0,new Intent(this,MainActivity.class),PendingIntent.FLAG_IMMUTABLE|PendingIntent.FLAG_UPDATE_CURRENT);
        PendingIntent stop=PendingIntent.getService(this,1,new Intent(this,GuardService.class).setAction(STOP),PendingIntent.FLAG_IMMUTABLE|PendingIntent.FLAG_UPDATE_CURRENT);
        return new Notification.Builder(this,"guard").setContentTitle(watching?"HomeSentinel đang canh phòng":"HomeSentinel đang chuẩn bị camera")
                .setContentText(watching?"Camera sau · đèn "+(torch?"bật":"tắt"):"Đang chuẩn bị camera…")
                .setSmallIcon(android.R.drawable.ic_menu_camera).setOngoing(true).setContentIntent(open)
                .addAction(new Notification.Action.Builder(null,"Dừng canh phòng",stop).build()).build();
    }
    private void finishQuietly(){status="Đã dừng canh phòng.";shutdown("stopped");}
    private void fail(String message){main.post(()->{if(closing)return;status=message;shutdown("error");});}
    private void shutdown(String state){
        if(closing)return;closing=true;watching=false;torch=false;main.removeCallbacks(tick);
        if(camera!=null)camera.getCameraControl().enableTorch(false);
        if(provider!=null)provider.unbindAll();
        if(wake!=null&&wake.isHeld())wake.release();
        net.execute(()->heartbeat(state));stopForeground(STOP_FOREGROUND_REMOVE);stopSelf();
    }
    @Override public void onDestroy(){
        if(!closing){closing=true;watching=false;torch=false;status="Canh phòng đã dừng. Hãy mở app để bật lại.";if(provider!=null)provider.unbindAll();net.execute(()->heartbeat("error"));}
        main.removeCallbacksAndMessages(null);
        if(wake!=null&&wake.isHeld())wake.release();
        if(Build.VERSION.SDK_INT>=29&&thermalListener!=null)getSystemService(PowerManager.class).removeThermalStatusListener(thermalListener);
        analysis.execute(()->{if(detector!=null)detector.close();});analysis.shutdown();
        net.execute(()->{try{analysis.awaitTermination(10,java.util.concurrent.TimeUnit.SECONDS);}catch(InterruptedException e){Thread.currentThread().interrupt();}finally{queue.close();running=false;}});net.shutdown();
        super.onDestroy();
    }
    @Nullable @Override public IBinder onBind(Intent intent){super.onBind(intent);return null;}
}
