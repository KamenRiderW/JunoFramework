package com.junoframework.sdk;

import org.json.JSONException;
import org.json.JSONObject;

/**
 * 游戏初始化 SDK 时给的配置（Unity 那边是 NativeSdkConfig）：SDK 服务器地址、是不是开发包、只走网络的调用的时限（毫秒，≤ 0 = 不限，
 * 和游戏那边的意思一样；值在游戏的 SystemSettings 里，这里不另设默认值）。
 */
final class SdkConfig {
    final String serverUrl;
    final boolean dev;
    final int timeoutMs;

    private SdkConfig(String serverUrl, boolean dev, int timeoutMs) {
        this.serverUrl = serverUrl;
        this.dev = dev;
        this.timeoutMs = timeoutMs;
    }

    static SdkConfig parse(String json) throws JSONException {
        JSONObject o = new JSONObject(json);
        String url = o.getString("serverUrl");
        while (url.endsWith("/")) url = url.substring(0, url.length() - 1);
        return new SdkConfig(url, o.optBoolean("dev", false), Math.max(0, o.optInt("timeoutMs", 0)));
    }
}
