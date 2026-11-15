pluginManagement {
    repositories {
        google()
        mavenCentral()
        gradlePluginPortal()
    }
}

dependencyResolutionManagement {
    repositoriesMode.set(RepositoriesMode.FAIL_ON_PROJECT_REPOS)
    repositories {
        google()
        mavenCentral()
    }
}

// Televizyona kurulan ayrı uygulama. Telefon uygulamasından (android/) ayrı bir proje: ikisi aynı anda derlenebilir.
rootProject.name = "KopruTV"
include(":app")
