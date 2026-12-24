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
import android.hardware.Sensor;
import android.hardware.SensorEvent;
import android.hardware.SensorEventListener;
import android.hardware.SensorManager;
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
    static final String TRY_LIGHT="com.homesentinel.guard.TRY_LIGHT";
    static final String CHECK="com.homesentinel.guard.CHECK";
    static volatile boolean nightMode, waiting;
    static volatile String batteryInfo="", sources="";
    private PowerPolicy power;
    private boolean linked, initializing, pendingLight;
    private SensorManager sensors;
    private WakeSignals signals;
    private final TamperWatch tamper=new TamperWatch();
    private final ExecutorService reports=Executors.newSingleThreadExecutor();
    static volatile String lastWarning="";

    private ImageAnalysis useCase;
    private volatile int generation;
    private final BatteryTrend trend=new BatteryTrend();
    private long nextReport;
    private volatile long reserve=-1;
    static volatile PowerPolicy.Mode selected=PowerPolicy.Mode.BALANCED;
    static volatile boolean linkedMode;
    static volatile int zoneMode;
    static volatile boolean allowLive;
    private volatile LivePublisher publisher;
    private VehicleWatch vehicles;
    private boolean slow;
    private long slowUntil;
    private final java.util.Map<String,Long> lastVehicle=new java.util.HashMap<>();

    private final NightPolicy night=new NightPolicy();
    private final ExecutorService relay=Executors.newSingleThreadExecutor();
    private final int[] luma=new int[40*30];
    private volatile boolean dark;
    private volatile long litAt=-1;
    private volatile boolean testing;
    private boolean torchPending;
    private String lastPulse="";
    // The following burst fields belong only to the analysis executor.
    private long burstAt=-1;
    private final NightPolicy.Burst burst=new NightPolicy.Burst();
    private String torchMode="off";private int torchStart=22*60,torchEnd=6*60;

    @Override public void onCreate(){
        super.onCreate();waiting=false;lastWarning=batteryInfo=sources="";network="Đang kết nối…";nightMode=false;running=true;watching=false;torch=false;lastFrame=0;closing=false;startedAt=SystemClock.elapsedRealtime();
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
        if(action!=null&&!initializing){finishQuietly();return START_NOT_STICKY;}
        if(CHECK.equals(action)){
            if(waiting)requestWindow();
            return START_NOT_STICKY;
        }
        if(TRY_LIGHT.equals(action)){illuminate(true);return START_NOT_STICKY;}
        if(TEST.equals(action)){if(watching)testPhoto.set(true);return START_NOT_STICKY;}
        if(TORCH.equals(action)){torchMode=intent.getStringExtra("torchMode");updateTorch();return START_NOT_STICKY;}
        if(initializing)return START_NOT_STICKY;
        initializing=true;
        selected=switch(intent.getIntExtra("power",1)){
            case 0 -> PowerPolicy.Mode.EVENT;
            case 2 -> PowerPolicy.Mode.CONTINUOUS;
            default -> PowerPolicy.Mode.BALANCED;
        };
        linkedMode=linked=intent.getBooleanExtra("linked",false);
        zoneMode=intent.getIntExtra("zone",0);
        allowLive=intent.getBooleanExtra("live",false);
        if(zoneMode!=0)vehicles=new VehicleWatch(zoneMode==4?.5f:zoneMode==3?.25f:0,
            zoneMode==2?.5f:zoneMode==3?.75f:1);
        torchMode=intent.getStringExtra("torchMode");if(torchMode==null)torchMode="off";
        nightMode="night".equals(torchMode);
        torchStart=intent.getIntExtra("torchStart",22*60);torchEnd=intent.getIntExtra("torchEnd",6*60);
        if(!secrets.paired()||ContextCompat.checkSelfPermission(this,Manifest.permission.CAMERA)!=PackageManager.PERMISSION_GRANTED){fail("Cần ghép nối và cấp quyền camera.");return START_NOT_STICKY;}
        if(allowLive)publisher=new LivePublisher(this,secrets);
        networkBusy.set(true);
        net.execute(()->{
            try{
                GuardApi.Response response=GuardApi.json(secrets,"/api/guard/device/status",null);
                if(!response.ok()||!response.body.optBoolean("mailReady")||!response.body.optBoolean("recipientConfigured")){
                    fail("Máy chủ chưa sẵn sàng: kiểm tra ghép nối, SMTP và email nhận.");return;
                }
                analysis.execute(()->{
                    try{detector=new PersonDetector(this);main.post(this::prepareCamera);}
                    catch(Exception e){fail("Không khởi tạo được AI. Canh phòng đã dừng.");}
                });
            }catch(Exception e){fail("Không kết nối được HTTPS. Kiểm tra Wi-Fi, địa chỉ máy chủ và chứng chỉ.");}
            finally{networkBusy.set(false);}
        });
        return START_NOT_STICKY;
    }
    private void prepareCamera(){
        if(closing)return;
        if(Build.VERSION.SDK_INT>=29&&getSystemService(PowerManager.class).getCurrentThermalStatus()>=PowerManager.THERMAL_STATUS_SEVERE){fail("Máy đang quá nóng. Hãy để máy nguội rồi bật lại.");return;}
        var future=ProcessCameraProvider.getInstance(this);
        future.addListener(()->{
            if(closing)return;
            try{
                provider=future.get();
                if(!provider.hasCamera(CameraSelector.DEFAULT_BACK_CAMERA))throw new IllegalStateException("No back camera");
                long now=SystemClock.elapsedRealtime();
                power=new PowerPolicy(selected, now, conserve());
                sensors=getSystemService(SensorManager.class);
                network="Đã kết nối máy chủ.";
                if(power.due(now)) startWindow(false);
                else standby();
                main.post(tick);
                if(linked)main.post(checkPulse);
            }catch(Exception e){fail("Không khởi tạo được camera sau.");}
        },ContextCompat.getMainExecutor(this));
    }
    private final SensorEventListener listener=new SensorEventListener(){
        @Override public void onAccuracyChanged(Sensor sensor,int accuracy){}
        @Override public void onSensorChanged(SensorEvent event){
            long now=SystemClock.elapsedRealtime(), at=event.timestamp/1_000_000;
            if(closing||now-at>2000)return;
            float[] v=event.values;
            if(event.sensor.getType()==Sensor.TYPE_ACCELEROMETER&&tamper.tilt(at,v[0],v[1],v[2])){
                report("camera_moved");
                if(waiting)requestWindow();
                else power.extend(now);
                return;
            }
            if(!waiting)return;
            boolean hit=event.sensor.getType()==Sensor.TYPE_LIGHT
                ? signals.light(at,v[0]) : signals.motion(at,v[0],v[1],v[2]);
            if(hit)startWindow(true);
        }
    };
    private boolean listen(int type,int micros){
        Sensor sensor=sensors.getDefaultSensor(type,true);
        if(sensor==null)sensor=sensors.getDefaultSensor(type);
        return sensor!=null&&sensors.registerListener(listener,sensor,micros,200_000);
    }
    private void standby(){
        signals=new WakeSignals();
        boolean motion=listen(Sensor.TYPE_ACCELEROMETER,40_000);
        boolean light=listen(Sensor.TYPE_LIGHT,200_000);
        if(!motion&&!light&&!linked&&selected==PowerPolicy.Mode.EVENT){
            fail("Không có cảm biến khả dụng. Chọn Cân bằng hoặc liên kết máy khác.");
            return;
        }
        sources=(motion?"Rung máy  ":"")+(light?"Ánh sáng  ":"")+(linked?"Liên kết  ":"")+
                (selected==PowerPolicy.Mode.BALANCED?"Định kỳ":"");
        status="Camera đã tắt · chờ tín hiệu";
        waiting=true;
        nextReport=0;
        getSystemService(NotificationManager.class).notify(41,notification());
    }
    private boolean conserve(){
        BatteryManager battery=getSystemService(BatteryManager.class);
        int percent=battery.getIntProperty(BatteryManager.BATTERY_PROPERTY_CAPACITY);
        return (percent>=0&&percent<=20&&!battery.isCharging())||!safeForLight();
    }
    // Preserve a manual or linked request that arrives during the short reset interval.
    private void requestWindow(){
        long delay=power.restRemaining(SystemClock.elapsedRealtime());
        if(delay==0){startWindow(true);return;}
        int id=generation;
        main.postDelayed(()->{if(!closing&&waiting&&id==generation)startWindow(true);},delay);
    }
    private void startWindow(boolean event){
        long now=SystemClock.elapsedRealtime();
        if(closing||!power.open(now,event))return;
        waiting=false;
        sensors.unregisterListener(listener);
        listen(Sensor.TYPE_ACCELEROMETER,200_000);
        pendingLight=event;
        status="Đang mở camera…";
        int id=++generation;
        startedAt=now;
        sampleAt=-1000;
        lastFrame=0;
        try{
            wake=getSystemService(PowerManager.class).newWakeLock(PowerManager.PARTIAL_WAKE_LOCK,"HomeSentinel:guard");
            wake.acquire(java.util.concurrent.TimeUnit.HOURS.toMillis(12));
            wakeRenewAt=now+java.util.concurrent.TimeUnit.HOURS.toMillis(10);
            useCase=new ImageAnalysis.Builder().setTargetResolution(new Size(640,480))
                    .setBackpressureStrategy(ImageAnalysis.STRATEGY_KEEP_ONLY_LATEST).build();
            analysis.execute(()->{
                night.resetMotion();
                burst.clear();
                burstAt=-1;
                policy.resetFrames();
            });
            useCase.setAnalyzer(analysis,image->analyze(image,id));
            camera=provider.bindToLifecycle(this,CameraSelector.DEFAULT_BACK_CAMERA,useCase);
            camera.getCameraInfo().getTorchState().observe(this,value->{if(id==generation)torch=value==androidx.camera.core.TorchState.ON;});
            camera.getCameraInfo().getCameraState().observe(this,state->{if(id==generation&&state.getError()!=null)fail("Camera gặp lỗi. Hãy mở app và bật lại.");});
            updateTorch();
        }catch(Exception e){fail("Không mở được camera sau. Canh phòng đã dừng.");}
    }
    private void releaseCamera(){
        generation++;
        if(sensors!=null)sensors.unregisterListener(listener);
        if(camera!=null){
            camera.getCameraInfo().getCameraState().removeObservers(this);
            camera.getCameraInfo().getTorchState().removeObservers(this);
            camera.getCameraControl().enableTorch(false);
        }
        if(useCase!=null){
            useCase.clearAnalyzer();
            provider.unbind(useCase);
        }
        if(wake!=null&&wake.isHeld())wake.release();
        camera=null;useCase=null;wake=null;
        torchPending=testing=watching=torch=waiting=dark=false;
        testPhoto.set(false);
        lastFrame=0;litAt=-1;
        night.abort();
    }
    private void frameReceived(int id,long now,boolean person){
        main.post(()->{
            if(closing||id!=generation)return;
            if(!watching){
                main.removeCallbacks(tick);
                main.post(tick);
                power.firstFrame(now);
                nextReport=0;
            }
            lastFrame=now;
            watching=true;
            if(person)power.extend(now);
            if(pendingLight){
                pendingLight=false;
                if(dark)illuminate(false);
            }
        });
    }
    private void pulse(){
        if(closing)return;
        if(waiting)requestWindow();
        else{
            power.extend(SystemClock.elapsedRealtime());
            if(watching)illuminate(false);
            else pendingLight=true;
        }
    }
    private final Runnable checkPulse=new Runnable(){
        @Override public void run(){
            if(closing||!linked)return;
            if(selected==PowerPolicy.Mode.CONTINUOUS&&(!nightMode||!dark||night.active(SystemClock.elapsedRealtime()))){
                main.postDelayed(this,2000);return;
            }
            relay.execute(()->{
                long start=SystemClock.elapsedRealtime();
                try{
                    GuardApi.Response response=GuardApi.json(secrets,"/api/guard/device/night",null);
                    if(response.code==401||response.code==403){fail("Ghép nối đã bị thu hồi.");return;}
                    if(!response.ok())throw new IllegalStateException();
                    String pulse=response.body.optString("pulse","");
                    if(!pulse.isEmpty()&&!"null".equals(pulse)&&!pulse.equals(lastPulse)){
                        lastPulse=pulse;
                        main.post(()->{if(SystemClock.elapsedRealtime()-start<4000)pulse();});
                    }
                }catch(Exception ex){if(!closing)network="Mất liên kết cảm biến. Kiểm tra mạng.";}
                finally{if(!closing)main.postDelayed(this,2500);}
            });
        }
    };
    private boolean safeForLight(){
        int battery=getSystemService(BatteryManager.class).getIntProperty(BatteryManager.BATTERY_PROPERTY_CAPACITY);
        return !(battery>=0&&battery<15) && (Build.VERSION.SDK_INT<29||
            getSystemService(PowerManager.class).getCurrentThermalStatus()<PowerManager.THERMAL_STATUS_MODERATE);
    }
    private void illuminate(boolean manual){
        long now=SystemClock.elapsedRealtime();
        if(closing||!nightMode||!watching||camera==null||now-lastFrame>3000)return;
        if(!camera.getCameraInfo().hasFlashUnit()){network="Không có đèn flash. Dùng đèn cảm ứng ngoài.";return;}
        if(!night.trigger(now,dark,true,manual,safeForLight())){
            if(manual)network="Đèn đang nghỉ, pin yếu hoặc máy nóng.";
            return;
        }
        power.extend(now);
        int id=generation;
        testing=manual;
        updateTorch();
        main.postDelayed(this::updateTorch,NightPolicy.LIGHT_MS);
        main.postDelayed(()->{
            if(!closing && generation==id && nightMode && (torchPending||torch))fail("Đèn không phản hồi. Đã dừng camera.");
        },NightPolicy.LIGHT_MS+2000);
    }
    private int sampleLight(ImageProxy image){
        var plane=image.getPlanes()[0];
        var buffer=plane.getBuffer().duplicate();
        int total=0;
        for(int y=0;y<30;y++)for(int x=0;x<40;x++){
            int index=buffer.position()+y*image.getHeight()/30*plane.getRowStride()+x*image.getWidth()/40*plane.getPixelStride();
            int value=buffer.get(index)&255;
            luma[y*40+x]=value;total+=value;
        }
        return total/luma.length;
    }
    private static byte[] jpeg(Bitmap bitmap){
        ByteArrayOutputStream out=new ByteArrayOutputStream();bitmap.compress(Bitmap.CompressFormat.JPEG,75,out);
        if(out.size()>PhotoQueue.MAX_BYTES){out.reset();bitmap.compress(Bitmap.CompressFormat.JPEG,45,out);}
        return out.toByteArray();
    }
    // Run independently of SMTP delivery, photos and linked pulse requests.
    private void report(String type){
        long at=SystemClock.elapsedRealtime();
        main.post(()->{
            if(closing)return;
            if(type.contains("vehicle")){
                lastWarning=LocalTime.now().withNano(0)+" · "+switch(type){
                    case "vehicle_missing" -> "Mất dấu xe. Kiểm tra tầm nhìn.";
                    case "vehicle_shifted" -> "Vị trí xe thay đổi.";
                    case "vehicle_exited" -> "Xe ra ngoài vùng canh.";
                    default -> "Có người gần xe.";
                };
            }else if(!type.equals("person_seen")){
                lastWarning=LocalTime.now().withNano(0)+" · "+(type.equals("camera_moved")
                    ?"Góc điện thoại thay đổi. Kiểm tra giá đỡ.":"Khung hình tối đen. Kiểm tra ống kính và ánh sáng.");
            }
            reports.execute(()->{
                if(closing||SystemClock.elapsedRealtime()-at>15000)return;
                try{
                    var r=GuardApi.json(secrets,"/api/guard/device/signal",new JSONObject().put("type",type));
                    if(closing)return;
                    if(r.code==401||r.code==403)fail("Ghép nối đã bị thu hồi.");
                    else if(!r.ok())network="Máy chủ chưa nhận được tín hiệu sớm.";
                }catch(Exception ex){if(!closing)network="Chưa gửi được cảnh báo sớm. Kiểm tra mạng.";}
            });
        });
    }
    private void enqueue(String reason,byte[] bytes,long captured) throws Exception{
        if(closing)return;
        if(reason.equals("person"))report("person_seen");
        int dropped=queue.add(reason,bytes,captured);
        main.post(()->{if(!closing)net.execute(this::uploadNext);});
        network=dropped>0?"Hàng đợi đầy/hết hạn: đã bỏ "+dropped+" ảnh cũ.":"Đã lưu ảnh mã hóa, đang chờ gửi.";
    }
    private void finishBurst(long now) throws Exception{
        if(!burst.complete() && burst.confirmed() && policy.confirmed(now))enqueue("person",burst.bestImage,burst.bestAt);
        burst.clear();
        burstAt=-1;
    }
    private void analyze(ImageProxy image,int id){
        Bitmap bitmap=null;
        try{
            if(closing||id!=generation)return;
            long now=SystemClock.elapsedRealtime();
            long lightStart=litAt;
            boolean illuminated=nightMode&&lightStart>=0&&torch;
            if(publisher!=null)publisher.frame(image,now,slow);
            if(now-sampleAt<(illuminated?600:slow?1_800:1_000))return;
            sampleAt=now;
            int mean=sampleLight(image);
            if(tamper.cover(now,mean,torch||night.active(now)))report("camera_obstructed");
            if(nightMode){
                dark=mean<48;
                boolean movement=night.motion(luma);
                frameReceived(id,now,false);
                if(burstAt>=0&&(!illuminated||burstAt!=lightStart))finishBurst(now);
                if(illuminated){
                    status=dark?"Đèn chưa đủ sáng. Thử đưa máy lại gần.":"Đèn đang bật · đủ sáng để thử.";
                    if(testing||now-lightStart<750)return;
                    if(burstAt<0)burstAt=lightStart;
                    if(burst.complete())return;
                }else{
                    if(movement&&dark)main.post(()->{if(id==generation)illuminate(false);});
                    if(night.active(now)&&!testPhoto.get())return;
                    if(dark&&!testPhoto.get()){
                        status="Trời tối · chờ chuyển động hoặc tín hiệu cùng khu vực.";
                        return;
                    }
                }
            }
            bitmap=image.toBitmap();int degrees=image.getImageInfo().getRotationDegrees();
            if(degrees!=0){Matrix m=new Matrix();m.postRotate(degrees);Bitmap upright=Bitmap.createBitmap(bitmap,0,0,bitmap.getWidth(),bitmap.getHeight(),m,true);if(upright!=bitmap)bitmap.recycle();bitmap=upright;}
            if(Math.max(bitmap.getWidth(),bitmap.getHeight())>640){
                float scale=640f/Math.max(bitmap.getWidth(),bitmap.getHeight());
                Bitmap smaller=Bitmap.createScaledBitmap(bitmap,Math.max(1,Math.round(bitmap.getWidth()*scale)),Math.max(1,Math.round(bitmap.getHeight()*scale)),true);
                if(smaller!=bitmap)bitmap.recycle();bitmap=smaller;
            }
            var boxes=detector.detect(bitmap);
            boolean person=boxes.stream().anyMatch(b->b.kind()==0);
            boolean hot=android.os.Build.VERSION.SDK_INT>=29 &&
                getSystemService(android.os.PowerManager.class).getCurrentThermalStatus()>=android.os.PowerManager.THERMAL_STATUS_MODERATE;
            if(hot||SystemClock.elapsedRealtime()-now>500)slowUntil=now+30000;
            slow=now<slowUntil;
            if(vehicles!=null && !closing && id==generation){
                String event=vehicles.observe(boxes,now);
                if(event!=null && now-lastVehicle.getOrDefault(event,-60000L)>=30000){
                    lastVehicle.put(event,now);
                    report(event);
                }
            }
            if(closing||id!=generation)return;
            if(!nightMode||person)frameReceived(id,now,person);
            if(!illuminated)status="Đang canh phòng · AI nhận diện người trên điện thoại.";
            boolean test=testPhoto.getAndSet(false);
            if(test){
                var preview=bitmap.copy(android.graphics.Bitmap.Config.ARGB_8888,true);
                try{
                    var canvas=new android.graphics.Canvas(preview);
                    var paint=new android.graphics.Paint();
                    paint.setStrokeWidth(3);
                    paint.setTextSize(18);
                    int w=bitmap.getWidth(),h=bitmap.getHeight();
                    if(vehicles!=null)vehicles.drawZone(canvas,paint,w,h);
                    for(var b:boxes){
                        paint.setColor(b.kind()==0?android.graphics.Color.CYAN:android.graphics.Color.YELLOW);
                        paint.setStyle(android.graphics.Paint.Style.STROKE);
                        canvas.drawRect(b.left()*w,b.top()*h,b.right()*w,b.bottom()*h,paint);
                        paint.setStyle(android.graphics.Paint.Style.FILL);
                        canvas.drawText(VehicleWatch.label(b.kind())+" "+Math.round(100*b.score())+"%",Math.max(0,b.left()*w),Math.max(20,b.top()*h),paint);
                    }
                    enqueue("test",jpeg(preview),System.currentTimeMillis());
                }finally{preview.recycle();}
            }
            if(illuminated){
                if(burst.add(person,NightPolicy.quality(luma),System.currentTimeMillis()))burst.bestImage=jpeg(bitmap);
                if(burst.complete()){
                    if(burst.confirmed()&&policy.confirmed(now))enqueue("person",burst.bestImage,burst.bestAt);
                    burst.bestImage=null;
                }
            }else if(!test&&policy.shouldAlert(person,now)){
                enqueue("person",jpeg(bitmap),System.currentTimeMillis());
            }
        }catch(Exception e){if(id==generation)fail("Không phân tích hoặc lưu được ảnh. Canh phòng đã dừng.");}
        finally{if(bitmap!=null)bitmap.recycle();image.close();}
    }
    private final Runnable tick=new Runnable(){@Override public void run(){
        if(closing)return;
        long now=SystemClock.elapsedRealtime();
        if(waiting&&power.due(now))startWindow(false);
        if(!waiting&&((lastFrame==0&&now-startedAt>30_000)||(lastFrame>0&&now-lastFrame>15_000))){fail("Không có khung hình mới. Canh phòng đã dừng.");return;}
        if(wake!=null&&now>=wakeRenewAt){if(wake.isHeld())wake.release();wake.acquire(java.util.concurrent.TimeUnit.HOURS.toMillis(12));wakeRenewAt=now+java.util.concurrent.TimeUnit.HOURS.toMillis(10);}
        if(power.finished(now)){
            releaseCamera();
            power.close(now,conserve());
            standby();
        }
        if(now>=nextReport&&(waiting||watching)){
            BatteryManager battery=getSystemService(BatteryManager.class);
            int percent=battery.getIntProperty(BatteryManager.BATTERY_PROPERTY_CAPACITY);
            boolean charging=battery.isCharging();
            long minutes=trend.minutes(now,percent,charging);
            reserve=minutes;
            batteryInfo=percent<0||percent>100?"":("Pin "+percent+"% · "+(charging?"Đang sạc":
                percent<=20?"Pin yếu, hãy cắm sạc":minutes<0?"Đang đo mức tiêu hao":"Còn khoảng "+minutes+" phút tới 20%"));
            updateTorch();
            getSystemService(NotificationManager.class).notify(41,notification());
            if(networkBusy.compareAndSet(false,true)){
                nextReport=now+(waiting?30_000:15_000);
                String state=waiting?"waiting":"watching";
                net.execute(()->{try{heartbeat(state);uploadNext();}finally{networkBusy.set(false);}});
            }
        }
        main.postDelayed(this,waiting?5_000:1_000);
    }};
    private void updateTorch(){
        if(camera==null||closing||torchPending)return;
        LocalTime now=LocalTime.now();boolean wanted=(nightMode&&night.active(SystemClock.elapsedRealtime()))||"on".equals(torchMode)||"schedule".equals(torchMode)&&GuardPolicy.inWindow(now.getHour()*60+now.getMinute(),torchStart,torchEnd);
        if(!camera.getCameraInfo().hasFlashUnit()){
            torch=false;if(wanted)network="Camera này không có đèn flash.";return;
        }
        if(wanted==torch)return;
        torchPending=true;
        int id=generation;
        var result=camera.getCameraControl().enableTorch(wanted);
        result.addListener(()->{
            if(id!=generation)return;
            torchPending=false;
            if(closing)return;
            try{
                result.get();
                torch=wanted;
                litAt=wanted?SystemClock.elapsedRealtime():-1;
                if(nightMode&&wanted&&!night.active(SystemClock.elapsedRealtime()))updateTorch();
            }catch(Exception e){
                night.abort();
                if(!wanted)fail("Không thể tắt đèn. Đã dừng camera.");
                else network="Không bật được đèn flash. Kiểm tra đèn cảm ứng ngoài.";
            }
        },ContextCompat.getMainExecutor(this));
    }
    private void heartbeat(String state){
        try{
            long age=lastFrame==0?86400:Math.min(86400,(SystemClock.elapsedRealtime()-lastFrame)/1000);
            int battery=getSystemService(BatteryManager.class).getIntProperty(BatteryManager.BATTERY_PROPERTY_CAPACITY);
            JSONObject body=new JSONObject().put("state",state).put("frameAgeSeconds",state.equals("watching")?age:JSONObject.NULL)
                    .put("torch",state.equals("watching")&&torch).put("batteryPercent",battery>=0&&battery<=100?battery:JSONObject.NULL);
            long minutes=reserve;
            if((state.equals("waiting")||state.equals("watching"))&&minutes>=0&&minutes<=10_080
                    &&battery>=0&&battery<=100&&!getSystemService(BatteryManager.class).isCharging()){
                body.put("reserveMinutes",minutes);
            }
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
        return new Notification.Builder(this,"guard").setContentTitle(waiting?"HomeSentinel · Camera đang nghỉ":watching?"HomeSentinel đang canh phòng":"HomeSentinel đang chuẩn bị camera")
                .setContentText(waiting?sources:watching?"Camera sau · đèn "+(torch?"bật":"tắt"):"Đang chuẩn bị camera…")
                .setSmallIcon(android.R.drawable.ic_menu_camera).setOngoing(true).setContentIntent(open)
                .addAction(new Notification.Action.Builder(null,"Dừng canh phòng",stop).build()).build();
    }
    private void finishQuietly(){status="Đã dừng canh phòng.";shutdown("stopped");}
    private void fail(String message){main.post(()->{if(closing)return;status=message;shutdown("error");});}
    private void shutdown(String state){
        if(closing)return;closing=true;watching=false;torch=false;main.removeCallbacks(tick);
        releaseCamera();
        net.execute(()->heartbeat(state));stopForeground(STOP_FOREGROUND_REMOVE);stopSelf();
    }
    @Override public void onDestroy(){
        if(publisher!=null)publisher.close();
        if(!closing){closing=true;watching=false;torch=false;status="Canh phòng đã dừng. Hãy mở app để bật lại.";releaseCamera();net.execute(()->heartbeat("error"));}
        main.removeCallbacksAndMessages(null);relay.shutdownNow();reports.shutdownNow();nightMode=false;
        if(wake!=null&&wake.isHeld())wake.release();
        if(Build.VERSION.SDK_INT>=29&&thermalListener!=null)getSystemService(PowerManager.class).removeThermalStatusListener(thermalListener);
        analysis.execute(()->{if(detector!=null)detector.close();});analysis.shutdown();
        net.execute(()->{try{analysis.awaitTermination(10,java.util.concurrent.TimeUnit.SECONDS);}catch(InterruptedException e){Thread.currentThread().interrupt();}finally{queue.close();running=false;}});net.shutdown();
        super.onDestroy();
    }
    @Nullable @Override public IBinder onBind(Intent intent){super.onBind(intent);return null;}
}
