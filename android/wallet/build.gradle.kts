import org.jetbrains.kotlin.gradle.dsl.JvmTarget

plugins {
    id("com.android.application")
    id("org.jetbrains.kotlin.android")
    id("org.jetbrains.kotlin.plugin.compose")
}

android {
    namespace = "org.bitgem.wallet"
    compileSdk = 36
    defaultConfig {
        applicationId = "org.bitgem.wallet"
        minSdk = 26
        targetSdk = 36
        versionCode = 1
        versionName = "0.1.0"
        ndk { abiFilters += listOf("arm64-v8a") }
    }
    // The release key stays outside the source. scripts/build-android.sh release says where it is and asks its password.
    val key = System.getenv("BITGEM_KEYSTORE")
    if (key != null) signingConfigs.create("release") {
        storeFile = file(key)
        storePassword = System.getenv("BITGEM_KEY_PASSWORD")
        keyAlias = "bitgem"
        keyPassword = System.getenv("BITGEM_KEY_PASSWORD")
    }
    buildTypes {
        release {
            isMinifyEnabled = false
            signingConfig = signingConfigs.findByName("release")
        }
    }
    compileOptions {
        sourceCompatibility = JavaVersion.VERSION_17
        targetCompatibility = JavaVersion.VERSION_17
    }
    buildFeatures { compose = true }
    // libbitgem_keys.so (ML-DSA-44) is built by scripts/build-android.sh into this folder.
    sourceSets["main"].jniLibs.srcDir(layout.buildDirectory.dir("keys"))
    testOptions { unitTests.isReturnDefaultValues = true }
}

kotlin {
    compilerOptions { jvmTarget.set(JvmTarget.JVM_17) }
}

dependencies {
    val bom = platform("androidx.compose:compose-bom:2025.09.00")
    implementation(bom)
    implementation("androidx.compose.ui:ui")
    implementation("androidx.compose.foundation:foundation")
    implementation("androidx.compose.material3:material3")
    implementation("androidx.compose.material:material-icons-core")
    implementation("androidx.activity:activity-compose:1.10.1")
    implementation("androidx.lifecycle:lifecycle-runtime-compose:2.9.4")
    // Reads QR codes (Apache License 2.0).
    implementation("com.google.zxing:core:3.5.3")
}
