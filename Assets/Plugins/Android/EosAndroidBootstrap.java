package com.zhuanshiluobo.nomadcity;

import android.app.Activity;
import android.util.Log;
import com.epicgames.mobile.eossdk.EOSSDK;

public final class EosAndroidBootstrap {
    private EosAndroidBootstrap() {}

    // 类初始化一旦失败，ART 后续可能只返回 NoClassDefFoundError。
    private static String firstLinkError;

    public static synchronized void initialize(Activity activity) {
        String stage = "加载 EOS 原生库";
        try {
            // 由游戏自身的 Java 类加载，JNI 使用与 EOSSDK 相同的应用类加载器。
            System.loadLibrary("EOSSDK");
            stage = "初始化 EOS 安卓组件";
            EOSSDK.init(activity);
        } catch (LinkageError error) {
            Throwable cause = error;
            while (cause.getCause() != null && cause.getCause() != cause) {
                cause = cause.getCause();
            }
            if (firstLinkError == null) {
                firstLinkError = stage + "失败：" + cause;
            }
            Log.e("NoMadCity.EOS", stage, error);
            throw new IllegalStateException(firstLinkError, error);
        }
    }
}
