plugins {
    id("com.android.application")
    id("org.jetbrains.kotlin.android")
}

val awcVersionName: String by project
val awcVersionCode: String by project

android {
    namespace = "io.github.suhasdhumal.awc"
    compileSdk = 36

    defaultConfig {
        applicationId = "io.github.suhasdhumal.awc"
        minSdk = 26
        targetSdk = 36
        versionCode = awcVersionCode.toInt()
        versionName = awcVersionName
    }

    // Release signing comes from repository secrets in CI (see .github/workflows/release.yml).
    // Without them the release APK is built unsigned.
    val keystorePath = System.getenv("AWC_KEYSTORE_PATH")
    signingConfigs {
        if (!keystorePath.isNullOrBlank()) {
            create("release") {
                storeFile = file(keystorePath)
                storePassword = System.getenv("AWC_KEYSTORE_PASSWORD")
                keyAlias = System.getenv("AWC_KEY_ALIAS")
                keyPassword = System.getenv("AWC_KEY_PASSWORD")
            }
        }
    }

    buildTypes {
        release {
            isMinifyEnabled = true
            isShrinkResources = true
            proguardFiles(getDefaultProguardFile("proguard-android-optimize.txt"), "proguard-rules.pro")
            signingConfigs.findByName("release")?.let { signingConfig = it }
        }
        debug {
            applicationIdSuffix = ".debug"
            versionNameSuffix = "-debug"
        }
    }

    buildFeatures {
        buildConfig = true
    }

    compileOptions {
        sourceCompatibility = JavaVersion.VERSION_17
        targetCompatibility = JavaVersion.VERSION_17
    }

    lint {
        abortOnError = true
        warningsAsErrors = false
    }
}

kotlin {
    compilerOptions { jvmTarget.set(org.jetbrains.kotlin.gradle.dsl.JvmTarget.JVM_17) }
}

dependencies {
    implementation(project(":protocol"))
}
