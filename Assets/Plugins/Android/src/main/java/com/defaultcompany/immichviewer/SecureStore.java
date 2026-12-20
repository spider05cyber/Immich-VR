package com.defaultcompany.immichviewer;

import android.content.Context;
import com.google.crypto.tink.Aead;
import com.google.crypto.tink.KeyTemplates;
import com.google.crypto.tink.aead.AeadConfig;
import com.google.crypto.tink.integration.android.AndroidKeysetManager;

import java.io.File;
import java.io.FileInputStream;
import java.io.FileOutputStream;
import java.io.IOException;
import java.nio.charset.StandardCharsets;

public class SecureStore {
    private static final String PREF_FILE_NAME = "immichviewer_master_keyset_pref";
    private static final String MASTER_KEY_URI = "android-keystore://immichviewer_master_key";
    private static final String DATA_FILE_NAME = "settings.enc";

    private final Context context;
    private final Aead aead;

    public SecureStore(Context context) throws Exception {
        this.context = context.getApplicationContext();
        AeadConfig.register();

        AndroidKeysetManager keysetManager = new AndroidKeysetManager.Builder()
                .withSharedPref(this.context, PREF_FILE_NAME, PREF_FILE_NAME)
                .withKeyTemplate(KeyTemplates.get("AES256_GCM"))
                .withMasterKeyUri(MASTER_KEY_URI)
                .build();

        this.aead = keysetManager.getKeysetHandle().getPrimitive(Aead.class);
    }

    public void saveJson(String json) throws Exception {
        byte[] ciphertext = aead.encrypt(json.getBytes(StandardCharsets.UTF_8), null);
        File file = new File(context.getFilesDir(), DATA_FILE_NAME);
        try (FileOutputStream fos = new FileOutputStream(file)) {
            fos.write(ciphertext);
        }
    }

    public String loadJson() throws Exception {
        File file = new File(context.getFilesDir(), DATA_FILE_NAME);
        if (!file.exists()) return "";

        int length = (int) file.length();
        byte[] ciphertext = new byte[length];

        try (FileInputStream fis = new FileInputStream(file)) {
            int totalRead = 0;
            while (totalRead < length) {
                int read = fis.read(ciphertext, totalRead, length - totalRead);
                if (read == -1) break;
                totalRead += read;
            }
            if (totalRead != length) {
                throw new IOException("Short read: expected " + length + " bytes, got " + totalRead);
            }
        }

        return new String(aead.decrypt(ciphertext, null), StandardCharsets.UTF_8);
    }
}