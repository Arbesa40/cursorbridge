package dev.cursorbridge.android

import android.content.Context
import android.content.SharedPreferences
import android.os.Build
import android.provider.Settings
import android.security.keystore.KeyGenParameterSpec
import android.security.keystore.KeyProperties
import android.util.Base64
import dev.cursorbridge.protocol.Crypto
import dev.cursorbridge.protocol.Hex
import dev.cursorbridge.protocol.PairedHost
import dev.cursorbridge.protocol.PairedHostStore
import dev.cursorbridge.protocol.Protocol
import org.json.JSONObject
import java.security.KeyStore
import javax.crypto.Cipher
import javax.crypto.KeyGenerator
import javax.crypto.SecretKey
import javax.crypto.spec.GCMParameterSpec

// Pairing secrets sealed with an Android Keystore key
class KeystorePairedHostStore(context: Context) : PairedHostStore {
    private val prefs: SharedPreferences = context.getSharedPreferences("paired_hosts", Context.MODE_PRIVATE)

    private fun wrappingKey(): SecretKey {
        val ks = KeyStore.getInstance(ANDROID_KEYSTORE).apply { load(null) }
        (ks.getKey(KEY_ALIAS, null) as? SecretKey)?.let { return it }
        val generator = KeyGenerator.getInstance(KeyProperties.KEY_ALGORITHM_AES, ANDROID_KEYSTORE)
        generator.init(
            KeyGenParameterSpec.Builder(KEY_ALIAS, KeyProperties.PURPOSE_ENCRYPT or KeyProperties.PURPOSE_DECRYPT)
                .setBlockModes(KeyProperties.BLOCK_MODE_GCM)
                .setEncryptionPaddings(KeyProperties.ENCRYPTION_PADDING_NONE)
                .setKeySize(256)
                .build(),
        )
        return generator.generateKey()
    }

    @Synchronized
    override fun load(hostId: ByteArray): PairedHost? {
        val raw = prefs.getString(Hex.encode(hostId), null) ?: return null
        return try {
            val json = JSONObject(raw)
            val iv = Base64.decode(json.getString("iv"), Base64.NO_WRAP)
            val sealed = Base64.decode(json.getString("psk"), Base64.NO_WRAP)
            val cipher = Cipher.getInstance(TRANSFORMATION)
            cipher.init(Cipher.DECRYPT_MODE, wrappingKey(), GCMParameterSpec(128, iv))
            cipher.updateAAD(hostId)
            PairedHost(hostId, json.getString("name"), cipher.doFinal(sealed))
        } catch (e: Exception) {
            prefs.edit().remove(Hex.encode(hostId)).apply()
            null
        }
    }

    @Synchronized
    override fun save(host: PairedHost) {
        val cipher = Cipher.getInstance(TRANSFORMATION)
        cipher.init(Cipher.ENCRYPT_MODE, wrappingKey())
        cipher.updateAAD(host.hostId)
        val sealed = cipher.doFinal(host.psk)
        val json = JSONObject()
            .put("name", host.hostName)
            .put("iv", Base64.encodeToString(cipher.iv, Base64.NO_WRAP))
            .put("psk", Base64.encodeToString(sealed, Base64.NO_WRAP))
        prefs.edit().putString(host.hostIdHex, json.toString()).apply()
    }

    @Synchronized
    override fun remove(hostId: ByteArray) {
        prefs.edit().remove(Hex.encode(hostId)).apply()
    }

    @Synchronized
    override fun all(): List<PairedHost> = prefs.all.keys.mapNotNull { key ->
        runCatching { Hex.decode(key) }.getOrNull()?.takeIf { it.size == Protocol.ID_LENGTH }?.let { load(it) }
    }

    @Synchronized
    fun clear() {
        prefs.edit().clear().apply()
    }

    private companion object {
        const val ANDROID_KEYSTORE = "AndroidKeyStore"
        const val KEY_ALIAS = "cursorbridge.pairing.wrap"
        const val TRANSFORMATION = "AES/GCM/NoPadding"
    }
}

// Device identity and the last host used
class AppSettings(private val context: Context) {
    private val prefs = context.getSharedPreferences("settings", Context.MODE_PRIVATE)

    val deviceId: ByteArray
        @Synchronized get() {
            prefs.getString("device_id", null)?.let { return Hex.decode(it) }
            val id = Crypto.randomBytes(Protocol.ID_LENGTH)
            prefs.edit().putString("device_id", Hex.encode(id)).apply()
            return id
        }

    val deviceName: String
        get() = Settings.Global.getString(context.contentResolver, Settings.Global.DEVICE_NAME)
            ?.takeIf { it.isNotBlank() }
            ?: "${Build.MANUFACTURER} ${Build.MODEL}"

    var lastEndpoint: SavedEndpoint?
        get() {
            val address = prefs.getString("last_address", null) ?: return null
            return SavedEndpoint(
                address,
                prefs.getInt("last_control_port", Protocol.CONTROL_PORT),
                prefs.getInt("last_realtime_port", Protocol.REALTIME_PORT),
                prefs.getString("last_host_id", null),
                prefs.getBoolean("last_bluetooth", false),
            )
        }
        set(value) {
            val e = prefs.edit()
            if (value == null) {
                e.remove("last_address").remove("last_control_port").remove("last_realtime_port").remove("last_host_id")
                    .remove("last_bluetooth")
            } else {
                e.putString("last_address", value.address)
                    .putInt("last_control_port", value.controlPort)
                    .putInt("last_realtime_port", value.realtimePort)
                    .putString("last_host_id", value.hostIdHex)
                    .putBoolean("last_bluetooth", value.bluetooth)
            }
            e.apply()
        }
}

data class SavedEndpoint(
    val address: String,
    val controlPort: Int,
    val realtimePort: Int,
    val hostIdHex: String?,
    val bluetooth: Boolean = false,
)
