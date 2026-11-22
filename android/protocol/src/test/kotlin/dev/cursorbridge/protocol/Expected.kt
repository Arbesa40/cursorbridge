package dev.cursorbridge.protocol

// Golden vector values shared with the Windows tests
object Expected {
    const val PHONE_PUBLIC = "049ecde947f2281b4113a1457b41e6badd558b8885883d364ce503628253a04bcdabab092093bacc3026498364e426c65dcc60b689cc3cfc774adbf8a22e1ebc6f"
    const val HOST_PUBLIC = "0415cb03a2d80ab12f1b5029ccef626b8686bb2410724f2267baf83745501fe1d919cfe4caf114eda30464e951446750b591e8d6da7681add70c40f5106a94211b"

    val VALUES: LinkedHashMap<String, String> = linkedMapOf(
        "ecdh_shared" to "8524b305831873349d1defd88adeaa048cc2a0313e487f8dc2a6d1232d9d4d14",
        "transcript" to "4ae3d254fe248d54ea17ae3bd0be12fca99cc9c670cf038d1c1e0a405afbdc4b",
        "commitment" to "9a9dc1d98c9d12c33adebae7c691f0abde0528ff020b8de760e6d3fa84663ea6",
        "sas" to "503080",
        "psk" to "cf7a155bb7e7a025bc848d2482aed762feea88d529d4c28d8dd7559afd520359",
        "phone_confirm_mac" to "80c0b170c93151ca16c222852a1421a47360889f2f69c1cfe85095ca85d2772c",
        "host_confirm_mac" to "064994b81b0fe3d6f51bc59fa4a8392b22907ac08140c3ef97f83f89934b6abd",
        "key_control_h2p" to "81efedff296474f58167618dbfc6925e2ec1c70c8c54ae9d07b517fb7f0f3fbc",
        "key_control_p2h" to "c31e5b5b74a04cf43242aea4fa9759ec178248eef60028bc011ea93615920712",
        "key_realtime_h2p" to "6ea09d93d307ac5e16cfa15f2f55dc0a5330fa8b8598385cb35a7cc80fac1fcc",
        "key_realtime_p2h" to "c0193169110263248237e4779d40c6ebb41e6897c5bde7bed53b9b0ed366acb2",
        "msg_hello" to "01000101000102030405060708090a0b0c0d0e0f00000000000000000000000000000000000b506978656c203920e29c93202122232425262728292a2b2c2d2e2f303132333435363738393a3b3c3d3e3f",
        "msg_device_info" to "1100000438000009600101a40005506978656c",
        "msg_pointer_move" to "3042f7000043e4200001",
        "control_frame_ping" to "5a454264b57dc9c8c1f7bbc2ffa4e150685a7e349a35f1885ef6fe2561",
        "realtime_pointer_seq1" to "010203040000000000000001a21880b69fca4637b6864955e71d4caaf4dfab1abf33c40fd12d",
        "discovery_announce" to "43425247000102cafebabe101112131415161718191a1b1c1d1e1fbe0bbe0c000e4445534b544f502dc386c398c385",
        "discovery_probe" to "434252470001010badf00d",
    )
}
