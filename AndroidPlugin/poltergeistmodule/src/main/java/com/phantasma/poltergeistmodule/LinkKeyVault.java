package com.phantasma.poltergeistmodule;

import android.security.keystore.KeyGenParameterSpec;
import android.security.keystore.KeyProperties;
import android.util.Base64;

import java.security.KeyStore;

import javax.crypto.Cipher;
import javax.crypto.KeyGenerator;
import javax.crypto.SecretKey;
import javax.crypto.spec.GCMParameterSpec;

/**
 * Seals the Phantasma Link pairing records of the wallet at rest. The AES key lives in the Android
 * Keystore under one alias, is made on the first use and never leaves the device, so the records in
 * the app's preferences cannot be read without this device. The wallet calls the two methods by
 * name from C#; the data crosses the Unity bridge as base64 text, because strings pass it without
 * sign or length surprises. Needs API 23, which is below the wallet's minimum.
 */
public final class LinkKeyVault {
    private static final String KEYSTORE = "AndroidKeyStore";
    private static final String ALIAS = "poltergeist.link.pairings";
    private static final String TRANSFORMATION = "AES/GCM/NoPadding";
    private static final int IV_BYTES = 12;
    private static final int TAG_BITS = 128;

    private LinkKeyVault() {
    }

    /** Returns the IV followed by the ciphertext and its tag, in base64. The Keystore draws the IV. */
    public static String encrypt(String plainBase64) throws Exception {
        byte[] plain = Base64.decode(plainBase64, Base64.NO_WRAP);
        Cipher cipher = Cipher.getInstance(TRANSFORMATION);
        cipher.init(Cipher.ENCRYPT_MODE, key());
        byte[] iv = cipher.getIV();
        byte[] sealed = cipher.doFinal(plain);
        byte[] out = new byte[iv.length + sealed.length];
        System.arraycopy(iv, 0, out, 0, iv.length);
        System.arraycopy(sealed, 0, out, iv.length, sealed.length);
        return Base64.encodeToString(out, Base64.NO_WRAP);
    }

    /** Returns the plain bytes of what encrypt returned, in base64. Throws when the data or the key does not fit. */
    public static String decrypt(String sealedBase64) throws Exception {
        byte[] stored = Base64.decode(sealedBase64, Base64.NO_WRAP);
        Cipher cipher = Cipher.getInstance(TRANSFORMATION);
        cipher.init(Cipher.DECRYPT_MODE, key(), new GCMParameterSpec(TAG_BITS, stored, 0, IV_BYTES));
        return Base64.encodeToString(cipher.doFinal(stored, IV_BYTES, stored.length - IV_BYTES), Base64.NO_WRAP);
    }

    private static SecretKey key() throws Exception {
        KeyStore store = KeyStore.getInstance(KEYSTORE);
        store.load(null);
        KeyStore.Entry entry = store.getEntry(ALIAS, null);
        if (entry instanceof KeyStore.SecretKeyEntry) {
            return ((KeyStore.SecretKeyEntry) entry).getSecretKey();
        }

        KeyGenerator generator = KeyGenerator.getInstance(KeyProperties.KEY_ALGORITHM_AES, KEYSTORE);
        generator.init(new KeyGenParameterSpec.Builder(ALIAS, KeyProperties.PURPOSE_ENCRYPT | KeyProperties.PURPOSE_DECRYPT)
                .setBlockModes(KeyProperties.BLOCK_MODE_GCM)
                .setEncryptionPaddings(KeyProperties.ENCRYPTION_PADDING_NONE)
                .setKeySize(256)
                .build());
        return generator.generateKey();
    }
}
