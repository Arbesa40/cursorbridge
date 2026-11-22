package dev.cursorbridge.protocol

// Wire constants shared by every peer
object Protocol {
    const val VERSION: Int = 1

    const val DISCOVERY_PORT: Int = 48650
    const val CONTROL_PORT: Int = 48651
    const val REALTIME_PORT: Int = 48652

    val DISCOVERY_MAGIC: ByteArray = byteArrayOf(0x43, 0x42, 0x52, 0x47)

    const val ID_LENGTH: Int = 16
    const val NONCE_LENGTH: Int = 32
    const val PUBLIC_KEY_LENGTH: Int = 65
    const val MAC_LENGTH: Int = 32
    const val PSK_LENGTH: Int = 32
    const val AEAD_TAG_LENGTH: Int = 16

    const val MAX_CONTROL_FRAME: Int = 1 shl 20
    const val MAX_NAME_BYTES: Int = 256
    const val MAX_DATAGRAM: Int = 1400

    const val CLIP_CHUNK_SIZE: Int = 48 * 1024

    const val MAX_CLIP_BYTES: Int = 16 * 1024 * 1024

    const val DIR_HOST_TO_PHONE: Int = 0x48325020

    const val DIR_PHONE_TO_HOST: Int = 0x50324820

    const val PING_INTERVAL_MS: Long = 1000
    const val IDLE_TIMEOUT_MS: Int = 6000
    const val PAIRING_TIMEOUT_MS: Long = 120_000
    const val REALTIME_HELLO_INTERVAL_MS: Long = 1000
    const val REALTIME_MAX_MISSED_ACKS: Int = 3
    const val CONNECT_TIMEOUT_MS: Int = 5000
}

// Domain separation labels for hashing and key derivation
object Labels {
    const val PAIR = "cursorbridge/v1/pair"
    const val COMMIT = "cursorbridge/v1/commit"
    const val SAS = "cursorbridge/v1/sas"
    const val PSK = "cursorbridge/v1/psk"
    const val SESSION = "cursorbridge/v1/session"
    const val PHONE_CONFIRM = "cursorbridge/v1/phone-confirm"
    const val HOST_CONFIRM = "cursorbridge/v1/host-confirm"
}
