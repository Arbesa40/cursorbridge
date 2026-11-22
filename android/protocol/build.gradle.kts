import org.jetbrains.kotlin.gradle.dsl.JvmTarget

plugins {
    id("org.jetbrains.kotlin.jvm")
}

java {
    sourceCompatibility = JavaVersion.VERSION_17
    targetCompatibility = JavaVersion.VERSION_17
}

kotlin {
    compilerOptions { jvmTarget.set(JvmTarget.JVM_17) }
}

val protocolTests by tasks.registering(JavaExec::class) {
    group = "verification"
    description = "Runs the CursorBridge protocol test suite (codec, crypto, golden vectors, loopback sessions)."
    classpath = sourceSets["test"].runtimeClasspath
    mainClass.set("dev.cursorbridge.protocol.ProtocolTestSuite")
}

tasks.named("check") { dependsOn(protocolTests) }

tasks.named<Test>("test") { failOnNoDiscoveredTests = false }
