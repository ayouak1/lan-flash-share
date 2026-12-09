plugins {
    id("com.android.application")
    id("org.jetbrains.kotlin.android")
}

android {
    namespace = "com.lanflash.share"
    compileSdk = 35

    defaultConfig {
        applicationId = "com.lanflash.share"
        minSdk = 26
        targetSdk = 35
        versionCode = 2
        versionName = "1.1.0"
    }

    // Signing keystore is NEVER committed. Put lanflash.keystore in
    // android/app/ locally (it is gitignored) and supply passwords via
    // environment variables or ~/.gradle/gradle.properties (also not committed):
    //   LANFLASH_STORE_PASSWORD / LANFLASH_KEY_PASSWORD / LANFLASH_KEY_ALIAS
    //   lanflash.storePassword / lanflash.keyPassword / lanflash.keyAlias
    // The keystore previously committed to this repo, with the password
    // "lanflash123", is compromised and must be rotated - do not reuse it.
    // Without a keystore, debug uses the default debug key and release
    // builds unsigned, so a fresh checkout still builds.
    val keystoreFile = file("lanflash.keystore")
    val keystoreStorePassword = System.getenv("LANFLASH_STORE_PASSWORD")
        ?: project.findProperty("lanflash.storePassword") as String?
    val keystoreKeyPassword = System.getenv("LANFLASH_KEY_PASSWORD")
        ?: project.findProperty("lanflash.keyPassword") as String?
    val keystoreKeyAlias = System.getenv("LANFLASH_KEY_ALIAS")
        ?: project.findProperty("lanflash.keyAlias") as String? ?: "lanflash"
    val hasReleaseKeystore = keystoreFile.exists()
        && !keystoreStorePassword.isNullOrBlank()
        && !keystoreKeyPassword.isNullOrBlank()

    signingConfigs {
        if (hasReleaseKeystore) {
            create("shared") {
                storeFile = keystoreFile
                storeType = "PKCS12"
                storePassword = keystoreStorePassword
                keyAlias = keystoreKeyAlias
                keyPassword = keystoreKeyPassword
            }
        }
    }

    buildTypes {
        debug {
            // Default debug signing; do not require the release keystore.
        }
        release {
            if (hasReleaseKeystore) {
                signingConfig = signingConfigs.getByName("shared")
            }
            isMinifyEnabled = false
            proguardFiles(
                getDefaultProguardFile("proguard-android-optimize.txt"),
                "proguard-rules.pro"
            )
        }
    }

    compileOptions {
        sourceCompatibility = JavaVersion.VERSION_17
        targetCompatibility = JavaVersion.VERSION_17
    }

    kotlinOptions {
        jvmTarget = "17"
    }
}

dependencies {
    implementation("androidx.core:core-ktx:1.13.1")
    implementation("androidx.appcompat:appcompat:1.7.0")
    implementation("com.google.android.material:material:1.12.0")
    implementation("androidx.recyclerview:recyclerview:1.3.2")
    implementation("org.jetbrains.kotlinx:kotlinx-coroutines-android:1.8.1")
}
