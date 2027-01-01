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
        versionCode = 3
        versionName = "1.2.0"
    }

    val localKeysDir = File(System.getProperty("user.home"), ".lanflash-keys")
    val localKeyInfo = File(localKeysDir, "keystore-info.txt").let { infoFile ->
        val map = mutableMapOf<String, String>()
        if (infoFile.isFile) {
            infoFile.readLines().forEach { line ->
                val idx = line.indexOf('=')
                if (idx > 0) {
                    map[line.substring(0, idx).trim()] = line.substring(idx + 1).trim()
                }
            }
        }
        map
    }
    val ciKeystoreFile = file("lanflash.keystore")
    val localKeystoreFile = File(localKeysDir, "lanflash.keystore")
    val keystoreFile = when {
        ciKeystoreFile.exists() -> ciKeystoreFile
        localKeystoreFile.exists() -> localKeystoreFile
        else -> ciKeystoreFile
    }
    val keystoreStorePassword = System.getenv("LANFLASH_STORE_PASSWORD")
        ?: project.findProperty("lanflash.storePassword") as String?
        ?: localKeyInfo["password"]
    val keystoreKeyPassword = System.getenv("LANFLASH_KEY_PASSWORD")
        ?: project.findProperty("lanflash.keyPassword") as String?
        ?: localKeyInfo["password"]
    val keystoreKeyAlias = System.getenv("LANFLASH_KEY_ALIAS")
        ?: project.findProperty("lanflash.keyAlias") as String?
        ?: localKeyInfo["alias"]
        ?: "lanflash"
    val hasSharedSigning = keystoreFile.exists() &&
        !keystoreStorePassword.isNullOrBlank() &&
        !keystoreKeyPassword.isNullOrBlank()

    signingConfigs {
        if (hasSharedSigning) {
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
            if (hasSharedSigning) {
                signingConfig = signingConfigs.getByName("shared")
            }
        }
        release {
            if (hasSharedSigning) {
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
    implementation("androidx.activity:activity-ktx:1.9.3")
    implementation("androidx.appcompat:appcompat:1.7.0")
    implementation("com.google.android.material:material:1.12.0")
    implementation("androidx.recyclerview:recyclerview:1.3.2")
    implementation("org.jetbrains.kotlinx:kotlinx-coroutines-android:1.8.1")
}
