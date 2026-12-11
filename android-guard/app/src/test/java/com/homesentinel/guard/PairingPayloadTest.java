package com.homesentinel.guard;
import org.junit.Test;
import static org.junit.Assert.*;
public class PairingPayloadTest {
    private String qr(String server) {return "homesentinel://pair?server="+server+"&camera=front&code="+"a".repeat(48);}
    @Test public void acceptsHttpsLanServerWithoutACloudKey() {
        PairingPayload p=PairingPayload.parse(qr("https%3A%2F%2F192.168.1.5%3A8443"));
        assertEquals("https://192.168.1.5:8443",p.server);assertEquals("front",p.camera);
    }
    @Test public void rejectsCleartextCredentialsDuplicateKeysAndDifferentSchemes() {
        for(String value:new String[]{qr("http://192.168.1.5"),qr("https://user:secret@host"),qr("https://host/path"),qr("https://host")+"&camera=back",qr("https://host").replace("homesentinel:","https:")}) {
            assertThrows(IllegalArgumentException.class,()->PairingPayload.parse(value));
        }
    }
}
