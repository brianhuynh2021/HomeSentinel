package com.homesentinel.guard;

import org.json.JSONObject;
import java.io.ByteArrayOutputStream;
import java.io.InputStream;
import java.net.URL;
import java.nio.charset.StandardCharsets;
import javax.net.ssl.HttpsURLConnection;

final class GuardApi {
    static final class Response {
        final int code;final JSONObject body;
        Response(int code,JSONObject body){this.code=code;this.body=body;}
        boolean ok(){return code>=200&&code<300;}
    }
    static Response request(String server,String path,String method,String token,byte[] body,String eventId) throws Exception {
        return request(server,path,method,token,body,eventId,null);
    }
    static Response request(String server,String path,String method,String token,byte[] body,String eventId,Long capturedAt) throws Exception {
        URL url=new URL(server+path);
        if(!url.getProtocol().equals("https"))throw new IllegalArgumentException("Chỉ kết nối qua HTTPS.");
        HttpsURLConnection c=(HttpsURLConnection)url.openConnection();
        c.setConnectTimeout(10_000);c.setReadTimeout(25_000);c.setInstanceFollowRedirects(false);c.setUseCaches(false);
        c.setRequestMethod(method);c.setRequestProperty("Accept","application/json");
        if(token!=null&&!token.isEmpty())c.setRequestProperty("Authorization","Bearer "+token);
        if(eventId!=null)c.setRequestProperty("X-Guard-Event-ID",eventId);
        if(capturedAt!=null)c.setRequestProperty("X-Guard-Captured-At",java.time.Instant.ofEpochMilli(capturedAt).toString());
        try {
            if(body!=null){c.setDoOutput(true);c.setRequestProperty("Content-Type",eventId==null?"application/json":"image/jpeg");c.setFixedLengthStreamingMode(body.length);try(var out=c.getOutputStream()){out.write(body);}}
            int code=c.getResponseCode();
            try(InputStream in=code>=400?c.getErrorStream():c.getInputStream();ByteArrayOutputStream out=new ByteArrayOutputStream()) {
                if(in!=null){byte[] chunk=new byte[4096];int n;while((n=in.read(chunk))!=-1){if(out.size()+n>65_536)throw new IllegalStateException("Phản hồi máy chủ quá lớn.");out.write(chunk,0,n);}}
                String text=out.toString(StandardCharsets.UTF_8.name());
                return new Response(code,text.isBlank()?new JSONObject():new JSONObject(text));
            }
        } finally {c.disconnect();}
    }
    static Response json(Secrets secrets,String path,JSONObject body) throws Exception {
        return request(secrets.server(),path,body==null?"GET":"POST",secrets.token(),body==null?null:body.toString().getBytes(StandardCharsets.UTF_8),null);
    }
}
