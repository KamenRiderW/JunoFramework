package com.junoframework.sdk;

import android.util.Log;

/**
 *广告 SDK 的桩（只预留接口；Unity 那边是 AndroidNativeAds）。现在一律回 "not_available"。
 * 接真广告 SDK（AdMob 等）时换掉这个类的实现：初始化、加载、展示，结果照样用 UnityBridge.reply 回
 * （rewarded / closed / not_ready / not_available / failed，约定见 NativeProtocol.cs）。真广告要注意的见 docs/platforms.md。
 */
public final class JunoFrameworkAds {
    static final String KIND_INIT = "ads.init";
    static final String KIND_REWARDED = "ads.rewarded";
    static final String KIND_INTERSTITIAL = "ads.interstitial";
    static final String NOT_AVAILABLE = "not_available";

    private JunoFrameworkAds() {
    }

    public static void init(int id) {
        UnityBridge.reply(KIND_INIT, id, JunoFrameworkSdk.SUCCESS);
    }

    public static void showRewarded(int id, String placement) {
        Log.i(UnityBridge.TAG, "rewarded ad '" + placement + "': no ads (stub)");
        UnityBridge.reply(KIND_REWARDED, id, NOT_AVAILABLE, null, null, "ads stub");
    }

    public static void showInterstitial(int id, String placement) {
        Log.i(UnityBridge.TAG, "interstitial ad '" + placement + "': no ads (stub)");
        UnityBridge.reply(KIND_INTERSTITIAL, id, NOT_AVAILABLE, null, null, "ads stub");
    }
}
