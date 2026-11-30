import java.util.Properties
import org.jetbrains.kotlin.gradle.dsl.JvmTarget

plugins {
    id("com.android.application")
    id("org.jetbrains.kotlin.android")
}

// Google Play yükleme anahtarı: Köprü/imza/imza.properties ve anahtar dosyası (yedeklenmeli, paylaşılmamalı).
// Sadece Play'e yüklenen .aab bununla imzalanır; dist'e çıkan APK eskisi gibi hata ayıklama anahtarıyla imzalı kalır,
// telefondaki uygulamanın üstüne kurulabilsin diye.
val keyFolder = rootDir.parentFile.resolve("imza")
val playKey = keyFolder.resolve("imza.properties").takeIf { it.isFile }?.let { file ->
    Properties().apply { file.inputStream().use { load(it) } }
}

android {
    namespace = "com.muhammed.kopru.tv"
    compileSdk = 36

    defaultConfig {
        // Paket adı değişirse televizyon bunu yeni uygulama sayar: eşleşmeler gider.
        applicationId = "app.kopru.tv"
        minSdk = 26
        targetSdk = 36
        versionCode = 2
        versionName = "1.1"
    }

    signingConfigs {
        if (playKey != null) {
            create("upload") {
                storeFile = keyFolder.resolve(playKey.getProperty("storeFile"))
                storePassword = playKey.getProperty("storePassword")
                keyAlias = playKey.getProperty("keyAlias")
                keyPassword = playKey.getProperty("keyPassword")
            }
        }
    }

    buildTypes {
        // Telefon uygulaması gibi hata ayıklama anahtarıyla imzalanır: sonraki sürümler silmeden üstüne kurulur.
        release {
            isMinifyEnabled = true
            isShrinkResources = true
            proguardFiles(getDefaultProguardFile("proguard-android-optimize.txt"), "proguard-rules.pro")
            signingConfig = signingConfigs.getByName("debug")
        }
        // Google Play'e yüklenen paket: release'in aynısı, yükleme anahtarıyla imzalı. "gradlew bundlePlay" ile çıkar.
        create("play") {
            initWith(getByName("release"))
            signingConfig = signingConfigs.findByName("upload")
        }
    }

    compileOptions {
        sourceCompatibility = JavaVersion.VERSION_17
        targetCompatibility = JavaVersion.VERSION_17
    }
}

kotlin {
    compilerOptions {
        jvmTarget.set(JvmTarget.JVM_17)
    }
}

dependencies {
    testImplementation("junit:junit:4.13.2")
}
