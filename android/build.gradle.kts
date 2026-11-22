plugins {
    id("org.jetbrains.kotlin.jvm") version "2.0.21" apply false
    id("org.jetbrains.kotlin.android") version "2.0.21" apply false
    id("org.jetbrains.kotlin.plugin.serialization") version "2.0.21" apply false
    id("org.jetbrains.kotlin.plugin.compose") version "2.0.21" apply false
    id("com.android.application") version "8.7.3" apply false
    id("org.jlleitschuh.gradle.ktlint") version "12.1.2" apply false
}

val ktlintCli: Configuration by configurations.creating {
    attributes {
        attribute(Bundling.BUNDLING_ATTRIBUTE, objects.named(Bundling.SHADOWED))
    }
}

dependencies {
    ktlintCli("com.pinterest.ktlint:ktlint-cli:1.3.1")
}

subprojects {
    plugins.withId("org.jlleitschuh.gradle.ktlint") {
        configure<org.jlleitschuh.gradle.ktlint.KtlintExtension> {
            version.set("1.3.1")
            android.set(false)
            ignoreFailures.set(false)
            filter {
                exclude("**/generated/**")
                exclude("**/build/**")
            }
        }
    }
}

tasks.register<JavaExec>("ktlintAppSourceCheck") {
    group = "verification"
    description = "Runs ktlint 1.3.1 directly over android/app Kotlin sources without requiring Android SDK"
    classpath = ktlintCli
    mainClass.set("com.pinterest.ktlint.Main")
    workingDir = projectDir
    args(
        "--editorconfig=${file(".editorconfig").absolutePath}",
        "app/build.gradle.kts",
        "app/src/**/*.kt",
    )
}
