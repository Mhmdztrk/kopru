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
    namespace = "com.muhammed.kopru"
    compileSdk = 36

    defaultConfig {
        // Paket adı değişirse Android bunu yeni uygulama sayar: izinler ve eşleşme gider.
        applicationId = "app.kopru"
        minSdk = 26
        targetSdk = 36
        versionCode = 34
        versionName = "4.29"

        // -PyanKopya ile derlenince asıl uygulamaya dokunmadan yanına kurulabilir (test için).
        if (project.hasProperty("yanKopya")) {
            applicationIdSuffix = ".test"
        }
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
        // Telefona kurulan sürüm: kod küçültülür ve hata ayıklama kapalıdır; daha hızlı çalışır, pili az yer, paket küçülür.
        // Telefondaki uygulamanın üstüne kurulabilsin diye hata ayıklama anahtarıyla imzalanır: başka bir anahtar,
        // uygulamayı silip yeniden eşleşmeyi gerektirirdi.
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
    implementation("com.google.zxing:core:3.5.3")
    implementation("com.google.android.material:material:1.12.0")
    testImplementation("junit:junit:4.13.2")
}
