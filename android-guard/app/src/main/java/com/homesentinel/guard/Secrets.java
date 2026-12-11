package com.homesentinel.guard;

import android.content.Context;
import android.content.SharedPreferences;
import android.security.keystore.KeyGenParameterSpec;
import android.security.keystore.KeyProperties;
import android.util.Base64;
import java.nio.ByteBuffer;
import java.nio.charset.StandardCharsets;
import java.security.KeyStore;
import javax.crypto.Cipher;
import javax.crypto.KeyGenerator;
import javax.crypto.SecretKey;
import javax.crypto.spec.GCMParameterSpec;

final class Secrets {
    private static final String ALIAS="homesentinel-guard-v1";
    private final SharedPreferences prefs;
    Secrets(Context context) { prefs=context.getSharedPreferences("guard-secrets",Context.MODE_PRIVATE); }
    private static synchronized SecretKey key() throws Exception {
        KeyStore store=KeyStore.getInstance("AndroidKeyStore");store.load(null);
        if(store.containsAlias(ALIAS))return (SecretKey)store.getKey(ALIAS,null);
        KeyGenerator gen=KeyGenerator.getInstance(KeyProperties.KEY_ALGORITHM_AES,"AndroidKeyStore");
        gen.init(new KeyGenParameterSpec.Builder(ALIAS,KeyProperties.PURPOSE_ENCRYPT|KeyProperties.PURPOSE_DECRYPT)
                .setBlockModes(KeyProperties.BLOCK_MODE_GCM).setEncryptionPaddings(KeyProperties.ENCRYPTION_PADDING_NONE).build());
        return gen.generateKey();
    }
    static byte[] encrypt(byte[] bytes) throws Exception {
        Cipher c=Cipher.getInstance("AES/GCM/NoPadding");c.init(Cipher.ENCRYPT_MODE,key());
        byte[] iv=c.getIV(), encrypted=c.doFinal(bytes);
        return ByteBuffer.allocate(1+iv.length+encrypted.length).put((byte)iv.length).put(iv).put(encrypted).array();
    }
    static byte[] decrypt(byte[] bytes) throws Exception {
        ByteBuffer b=ByteBuffer.wrap(bytes);int length=b.get()&255;
        if(length!=12 || b.remaining()<=length)throw new IllegalArgumentException("Dữ liệu mã hóa không hợp lệ.");
        byte[] iv=new byte[length];b.get(iv);byte[] data=new byte[b.remaining()];b.get(data);
        Cipher c=Cipher.getInstance("AES/GCM/NoPadding");c.init(Cipher.DECRYPT_MODE,key(),new GCMParameterSpec(128,iv));return c.doFinal(data);
    }
    synchronized void save(String server,String camera,String token) throws Exception {
        String encoded=Base64.encodeToString(encrypt(token.getBytes(StandardCharsets.UTF_8)),Base64.NO_WRAP);
        if(!prefs.edit().putString("server",server).putString("camera",camera).putString("token",encoded).commit())throw new IllegalStateException("Không lưu được ghép nối.");
    }
    String server(){return prefs.getString("server","");}
    String camera(){return prefs.getString("camera","");}
    String token() throws Exception {
        String value=prefs.getString("token",null);
        return value==null?"":new String(decrypt(Base64.decode(value,Base64.NO_WRAP)),StandardCharsets.UTF_8);
    }
    boolean paired(){return !server().isEmpty()&&!camera().isEmpty()&&prefs.contains("token");}
    void clear(){if(!prefs.edit().clear().commit())throw new IllegalStateException("Không xóa được ghép nối.");}
}
