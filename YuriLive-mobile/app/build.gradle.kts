plugins {
    alias(libs.plugins.android.application)
    alias(libs.plugins.kotlin.compose)
}

android {
    namespace = "com.mindmine.yurilive"
    compileSdk {
        version = release(37)
    }

    defaultConfig {
        applicationId = "com.mindmine.yurilive"
        minSdk = 26
        targetSdk = 37
        versionCode = 1
        versionName = "1.1.3"

        testInstrumentationRunner = "androidx.test.runner.AndroidJUnitRunner"
    }

    buildTypes {
        release {
            // 不使用 AGP 受控优化: optimization{packageScope=androidx.**} 会误伤 media3 的
            // 组件发现/反射机制( release 闪退而 debug 正常的根源); 个人项目体积收益不值得
        }
    }
    compileOptions {
        sourceCompatibility = JavaVersion.VERSION_11
        targetCompatibility = JavaVersion.VERSION_11
    }
    buildFeatures {
        compose = true
    }
}

dependencies {
    implementation(platform(libs.androidx.compose.bom))
    implementation(libs.androidx.activity.compose)
    implementation(libs.androidx.compose.material3)
    implementation(libs.androidx.compose.ui)
    implementation(libs.androidx.compose.ui.graphics)
    implementation(libs.androidx.compose.ui.tooling.preview)
    implementation(libs.androidx.core.ktx)
    implementation(libs.androidx.lifecycle.runtime.ktx)
    testImplementation(libs.junit)
    androidTestImplementation(platform(libs.androidx.compose.bom))
    androidTestImplementation(libs.androidx.compose.ui.test.junit4)
    androidTestImplementation(libs.androidx.espresso.core)
    androidTestImplementation(libs.androidx.junit)
    debugImplementation(libs.androidx.compose.ui.test.manifest)
    debugImplementation(libs.androidx.compose.ui.tooling)

    // Media3: 播放器 + 前台服务会话 + 视频界面
    implementation("androidx.media3:media3-exoplayer:1.6.0")
    implementation("androidx.media3:media3-session:1.6.0")
    implementation("androidx.media3:media3-ui:1.6.0")
    // FLAC 原生解码扩展: 仅 Android 11 以下需要, 且阿里云镜像缺此 artifact, 暂注释
    // implementation("androidx.media3:media3-exoplayer-flac:1.6.0")

    // WebSocket
    implementation("com.squareup.okhttp3:okhttp:4.12.0")
}