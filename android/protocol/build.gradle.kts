plugins {
    id("org.jetbrains.kotlin.jvm")
}

// Plain JVM module: the AWC protocol, kept free of Android so it can be unit-tested and
// checked against the Windows host on any machine.

java {
    sourceCompatibility = JavaVersion.VERSION_17
    targetCompatibility = JavaVersion.VERSION_17
}

kotlin {
    compilerOptions { jvmTarget.set(org.jetbrains.kotlin.gradle.dsl.JvmTarget.JVM_17) }
}

dependencies {
    // J-PAKE pairing. The Windows host uses BouncyCastle for .NET.
    api("org.bouncycastle:bcprov-jdk18on:1.87")
    testImplementation(kotlin("test"))
    testImplementation("junit:junit:4.13.2")
}

tasks.test {
    // CI sets AWC_TESTHOST to a command that starts windows/Awc.TestHost, for the interop test.
    environment("AWC_TESTHOST", System.getenv("AWC_TESTHOST") ?: "")
    testLogging { events("passed", "skipped", "failed"); showStandardStreams = true }
}
