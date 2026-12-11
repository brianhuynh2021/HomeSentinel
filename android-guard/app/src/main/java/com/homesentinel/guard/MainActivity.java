package com.homesentinel.guard;

import android.Manifest;
import android.app.AlertDialog;
import android.content.Intent;
import android.content.pm.PackageManager;
import android.graphics.Color;
import android.os.Build;
import android.os.Bundle;
import android.os.Handler;
import android.os.Looper;
import android.os.SystemClock;
import android.view.View;
import android.widget.ArrayAdapter;
import android.widget.Button;
import android.widget.EditText;
import android.widget.LinearLayout;
import android.widget.ScrollView;
import android.widget.Spinner;
import android.widget.TextView;
import androidx.activity.ComponentActivity;
import androidx.activity.result.ActivityResultLauncher;
import androidx.activity.result.contract.ActivityResultContracts;
import androidx.core.content.ContextCompat;
import com.journeyapps.barcodescanner.ScanContract;
import com.journeyapps.barcodescanner.ScanOptions;
import org.json.JSONObject;
import java.nio.charset.StandardCharsets;
import java.security.SecureRandom;
import java.util.Base64;
import java.util.concurrent.ExecutorService;
import java.util.concurrent.Executors;

public final class MainActivity extends ComponentActivity {
    private final Handler main=new Handler(Looper.getMainLooper());
    private final ExecutorService io=Executors.newSingleThreadExecutor();
    private Secrets secrets;private TextView connection,live,result;private Button scan,start,stop,test,forget;
    private Spinner light;private EditText from,to;private static volatile boolean pairing;
    private final ActivityResultLauncher<ScanOptions> scanner=registerForActivityResult(new ScanContract(),result->{if(result.getContents()!=null)confirmPairing(result.getContents());});
    private final ActivityResultLauncher<String[]> permissions=registerForActivityResult(new ActivityResultContracts.RequestMultiplePermissions(),grants->{
        if(ContextCompat.checkSelfPermission(this,Manifest.permission.CAMERA)==PackageManager.PERMISSION_GRANTED)arm();
        else showResult("Cần quyền camera để canh phòng.");
    });
    @Override public void onCreate(Bundle saved){
        super.onCreate(saved);secrets=new Secrets(this);
        CleanupWorker.schedule(this);
        io.execute(()->{try(PhotoQueue queue=new PhotoQueue(this)){queue.expire(System.currentTimeMillis());}});
        ScrollView scroll=new ScrollView(this);LinearLayout page=new LinearLayout(this);page.setOrientation(LinearLayout.VERTICAL);page.setPadding(dp(24),dp(30),dp(24),dp(32));page.setBackgroundColor(Color.rgb(245,248,252));scroll.addView(page);setContentView(scroll);
        TextView title=text(page,"HomeSentinel Guard",28);title.setTextColor(Color.rgb(16,29,54));
        text(page,"Biến điện thoại cũ thành camera nhận diện người",16);
        connection=text(page,"",15);scan=button(page,"Quét QR để ghép nối",v->scanner.launch(new ScanOptions().setDesiredBarcodeFormats(ScanOptions.QR_CODE).setPrompt("Quét mã ghép nối trên HomeSentinel").setBeepEnabled(false).setOrientationLocked(false)));
        forget=button(page,"Xóa ghép nối trên điện thoại",v->new AlertDialog.Builder(this).setTitle("Xóa ghép nối?").setMessage("Ảnh chờ gửi sẽ bị xóa trên điện thoại này. Bạn vẫn có thể thu hồi token từ trang HomeSentinel.").setNegativeButton("Hủy",null).setPositiveButton("Xóa",(d,w)->{
            if(GuardService.running||pairing)return;pairing=true;io.execute(()->{try(PhotoQueue queue=new PhotoQueue(this)){queue.clear();secrets.clear();main.post(()->showResult("Đã xóa ghép nối và ảnh chờ trên máy."));}catch(Exception e){main.post(()->showResult("Không xóa được ghép nối. Hãy thử lại."));}finally{main.post(()->pairing=false);}});
        }).show());
        text(page,"Đèn flash",18);light=new Spinner(this);light.setAdapter(new ArrayAdapter<>(this,android.R.layout.simple_spinner_dropdown_item,new String[]{"Tắt","Bật khi canh phòng","Theo lịch chiếu sáng"}));page.addView(light);
        LinearLayout hours=new LinearLayout(this);hours.setOrientation(LinearLayout.HORIZONTAL);page.addView(hours);
        from=new EditText(this);from.setHint("Từ HH:mm");from.setText(R.string.light_start);from.setSingleLine(true);hours.addView(from,new LinearLayout.LayoutParams(0,-2,1));
        to=new EditText(this);to.setHint("Đến HH:mm");to.setText(R.string.light_end);to.setSingleLine(true);hours.addView(to,new LinearLayout.LayoutParams(0,-2,1));
        text(page,"Lịch này chỉ bật/tắt đèn khi bạn đã bật canh phòng. Camera không tự khởi động từ nền.",14);
        start=button(page,"Bật canh phòng",v->{
            if(Build.VERSION.SDK_INT>=33)permissions.launch(new String[]{Manifest.permission.CAMERA,Manifest.permission.POST_NOTIFICATIONS});else permissions.launch(new String[]{Manifest.permission.CAMERA});
        });
        stop=button(page,"Dừng canh phòng",v->startService(new Intent(this,GuardService.class).setAction(GuardService.STOP)));
        test=button(page,"Gửi ảnh thử từ camera",v->startService(new Intent(this,GuardService.class).setAction(GuardService.TEST)));
        live=text(page,"",17);result=text(page,"",15);
        text(page,"Khi canh phòng đã bật, app dùng camera sau và AI ngay trên máy. Bạn có thể khóa màn hình; cần kiểm tra hoạt động trên điện thoại này trước khi dùng qua đêm. Giữ máy thoáng khi cắm sạc.",14);
        text(page,"Ảnh chỉ gửi về máy chủ đã ghép nối để gửi email. Tối đa 20 ảnh chờ được mã hóa trên máy, không gửi khi quá 24 giờ và được dọn khi app/hệ thống chạy tác vụ dọn. Không có xem video từ xa hoặc ghi hình liên tục.",14);
    }
    private void arm(){
        if(pairing||GuardService.running)return;
        if(!secrets.paired()){showResult("Hãy quét QR ghép nối trước.");return;}
        try{
            int startMinute=minute(from.getText().toString()),endMinute=minute(to.getText().toString());
            String mode=new String[]{"off","on","schedule"}[light.getSelectedItemPosition()];
            Intent intent=new Intent(this,GuardService.class).putExtra("torchMode",mode).putExtra("torchStart",startMinute).putExtra("torchEnd",endMinute);
            ContextCompat.startForegroundService(this,intent);
        }catch(Exception e){showResult("Không bật được canh phòng. Kiểm tra quyền camera và giờ HH:mm.");}
    }
    private static int minute(String text){if(!text.matches("(?:[01][0-9]|2[0-3]):[0-5][0-9]"))throw new IllegalArgumentException();return Integer.parseInt(text.substring(0,2))*60+Integer.parseInt(text.substring(3));}
    private void confirmPairing(String qr){
        if(GuardService.running||pairing){showResult("Dừng canh phòng trước khi ghép nối.");return;}
        try{
            PairingPayload payload=PairingPayload.parse(qr);
            new AlertDialog.Builder(this).setTitle("Ghép nối camera?").setMessage("Máy chủ: "+payload.server+"\nKhu vực: "+payload.camera+"\nChỉ tiếp tục nếu đây là máy chủ của bạn. Ghép nối mới sẽ xóa ảnh chờ trên điện thoại.")
                    .setNegativeButton("Hủy",null).setPositiveButton("Ghép nối",(d,w)->pair(payload)).show();
        }catch(Exception e){showResult("QR không hợp lệ. Hãy tạo mã mới trên HomeSentinel.");}
    }
    private void pair(PairingPayload payload){
        pairing=true;showResult("Đang ghép nối qua HTTPS…");
        io.execute(()->{
            boolean saved=false;
            try{
                byte[] random=new byte[32];new SecureRandom().nextBytes(random);String token=Base64.getUrlEncoder().withoutPadding().encodeToString(random);
                try(PhotoQueue queue=new PhotoQueue(this)){queue.clear();}
                // Save before the exchange so loss of the response does not lose an accepted token.
                secrets.save(payload.server,payload.camera,token);saved=true;
                JSONObject body=new JSONObject().put("code",payload.code).put("deviceToken",token);
                GuardApi.Response response;
                try{response=GuardApi.request(payload.server,"/api/guard/device/pair","POST",null,body.toString().getBytes(StandardCharsets.UTF_8),null);}
                catch(Exception e){response=GuardApi.json(secrets,"/api/guard/device/status",null);}
                if(!response.ok()||!payload.camera.equals(response.body.optString("cameraId"))){secrets.clear();throw new IllegalStateException();}
                main.post(()->showResult("Đã ghép nối. Bật canh phòng rồi gửi ảnh thử để kiểm tra email."));
            }catch(Exception e){
                final boolean canRecover=saved;
                main.post(()->showResult(canRecover?"Chưa xác nhận ghép nối. Bấm Bật canh phòng để kiểm tra lại; nếu không được, tạo QR mới. Kiểm tra Wi-Fi và chứng chỉ HTTPS.":"Không lưu được thông tin ghép nối trên máy."));
            }finally{main.post(()->pairing=false);}
        });
    }
    private final Runnable refresh=new Runnable(){@Override public void run(){
        connection.setText(secrets.paired()?"Máy chủ: "+secrets.server()+"\nKhu vực: "+secrets.camera():"Chưa ghép nối với HomeSentinel.");
        String frame=GuardService.lastFrame>0?getString(R.string.last_frame,Math.max(0,(SystemClock.elapsedRealtime()-GuardService.lastFrame)/1000)):"";
        live.setText(getString(R.string.live_status,GuardService.status,GuardService.torch?"bật":"tắt",frame,GuardService.network));
        scan.setEnabled(!GuardService.running&&!pairing);forget.setEnabled(secrets.paired()&&!GuardService.running&&!pairing);
        start.setEnabled(secrets.paired()&&!GuardService.running&&!pairing);stop.setEnabled(GuardService.running);test.setEnabled(GuardService.watching);
        light.setEnabled(!GuardService.running);from.setEnabled(!GuardService.running);to.setEnabled(!GuardService.running);
        main.postDelayed(this,1000);
    }};
    @Override protected void onResume(){super.onResume();main.post(refresh);}
    @Override protected void onPause(){main.removeCallbacks(refresh);super.onPause();}
    @Override protected void onDestroy(){io.shutdown();super.onDestroy();}
    private void showResult(String value){result.setText(value);}
    private int dp(int value){return Math.round(value*getResources().getDisplayMetrics().density);}
    private TextView text(LinearLayout page,String value,int size){TextView v=new TextView(this);v.setText(value);v.setTextSize(size);v.setPadding(0,dp(8),0,dp(10));page.addView(v);return v;}
    private Button button(LinearLayout page,String value,View.OnClickListener listener){Button v=new Button(this);v.setText(value);v.setAllCaps(false);v.setOnClickListener(listener);page.addView(v,new LinearLayout.LayoutParams(-1,-2));return v;}
}
