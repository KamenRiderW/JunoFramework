package com.junoframework.platform;

import android.app.Activity;
import android.util.Log;

import org.json.JSONException;
import org.json.JSONObject;

import java.lang.reflect.Method;

/**
 * 和 Unity 之间的胶水：取 Unity 的 Activity，用 UnityPlayer.UnitySendMessage 给 Unity 的 [NativeBridge] 发通知（id = 0）。
 * 和 SDK 里的 UnityBridge 做的一样，各留一份：SDK 以后换成渠道的，这个库不依赖它。用反射调 UnityPlayer，编译时不依赖 Unity 的 classes.jar。
 * 约定（kind、result 的取值）见 Unity 工程的 Assets/Scripts/Game/Native/NativeProtocol.cs。
 */
final class UnityMessages {
    private static final String UNITY_PLAYER = "com.unity3d.player.UnityPlayer";
    private static final String BRIDGE_OBJECT = "[NativeBridge]";
    private static final String METHOD = "OnNativeMessage";
    private static Method sendMessage;

    private UnityMessages() {
    }

    /** Unity 当前的 Activity（UnityPlayer.currentActivity）。取不到时返回 null。 */
    static Activity activity() {
        try {
            return (Activity) Class.forName(UNITY_PLAYER).getField("currentActivity").get(null);
        } catch (Exception e) {
            Log.e(JunoFrameworkBackKey.TAG, "cannot get UnityPlayer.currentActivity", e);
            return null;
        }
    }

    /** 发一条通知（error 可以是 null）。任何线程都能调（Unity 自己排进主线程）；发不出去时打日志。 */
    static synchronized void send(String kind, String result, String error) {
        String json;
        try {
            JSONObject message = new JSONObject().put("kind", kind).put("id", 0).put("result", result);
            if (error != null) message.put("error", error);
            json = message.toString();
        } catch (JSONException e) {
            Log.e(JunoFrameworkBackKey.TAG, "cannot build the message " + kind, e);
            return;
        }
        try {
            if (sendMessage == null)
                sendMessage = Class.forName(UNITY_PLAYER).getMethod("UnitySendMessage", String.class, String.class, String.class);
            sendMessage.invoke(null, BRIDGE_OBJECT, METHOD, json);
        } catch (Exception | LinkageError e) {
            Log.e(JunoFrameworkBackKey.TAG, "UnitySendMessage failed: " + kind + " " + result, e); // Unity 的原生库还没加载时会出 LinkageError 一类的错
        }
    }
}
