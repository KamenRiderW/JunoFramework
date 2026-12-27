package com.junoframework.sdk;

import android.app.Activity;
import android.util.Log;

import org.json.JSONException;
import org.json.JSONObject;

import java.lang.reflect.Method;

/**
 *SDK 和 Unity 之间的胶水：把结果用 UnityPlayer.UnitySendMessage 发回 Unity 的 [NativeBridge]（名字是约定，
 * C# 那边是 NativeBridge.ObjectName），取 Unity 的 Activity。
 * 用反射调 UnityPlayer：这样 SDK 编译时不依赖 Unity 的 classes.jar（javac 检查、以后拆成独立的库都方便）；真渠道的 SDK 也不认识 Unity，
 * 和 Unity 打交道的只有这一层。约定（kind、result 的取值）见 Unity 工程的 Assets/Scripts/Game/Native/NativeProtocol.cs。
 */
final class UnityBridge {
    static final String TAG = "JunoFrameworkSdk";
    private static final String UNITY_PLAYER = "com.unity3d.player.UnityPlayer";
    private static final String METHOD = "OnNativeMessage";

    private static final String BRIDGE_OBJECT = "[NativeBridge]";
    private static Method sendMessage;

    private UnityBridge() {
    }

    /** Unity 当前的 Activity（UnityPlayer.currentActivity）。取不到时返回 null。 */
    static Activity activity() {
        try {
            return (Activity) Class.forName(UNITY_PLAYER).getField("currentActivity").get(null);
        } catch (Exception e) {
            Log.e(TAG, "cannot get UnityPlayer.currentActivity", e);
            return null;
        }
    }

    /**
     * 回一条消息：kind、请求编号（0 = 主动的通知）、结果，其余字段可以是 null。token 是给游戏服务器的凭证（本 SDK 是一次性票据）。
     * 任何线程都能调（Unity 自己排进主线程）。发不出去时打日志，日志里不带凭证。
     */
    static void reply(String kind, int id, String result, String userId, String token, String error) {
        JSONObject json = new JSONObject();
        try {
            json.put("kind", kind);
            json.put("id", id);
            json.put("result", result);
            if (userId != null) json.put("userId", userId);
            if (token != null) json.put("token", token);
            if (error != null) json.put("error", error);
        } catch (JSONException e) {
            Log.e(TAG, "cannot build the reply", e);
            return;
        }
        send(json.toString(), kind + "#" + id + " " + result);
    }

    static void reply(String kind, int id, String result) {
        reply(kind, id, result, null, null, null);
    }

    private static synchronized void send(String json, String summary) {
        try {
            if (sendMessage == null)
                sendMessage = Class.forName(UNITY_PLAYER).getMethod("UnitySendMessage", String.class, String.class, String.class);
            sendMessage.invoke(null, BRIDGE_OBJECT, METHOD, json);
        } catch (Exception | LinkageError e) {
            Log.e(TAG, "UnitySendMessage failed: " + summary, e); // Unity 的原生库还没加载时会出 LinkageError 一类的错
        }
    }
}
