package com.junoframework.sdk;

import org.json.JSONException;
import org.json.JSONObject;

import java.io.ByteArrayOutputStream;
import java.io.IOException;
import java.io.InputStream;
import java.io.OutputStream;
import java.net.HttpURLConnection;
import java.net.URL;
import java.nio.charset.Charset;

/**
 * SDK 服务器的账号接口（游戏服务器进程里的 /sdk/*，服务器仓库 SERVER_GUIDE.md 第 11 节）：POST + JSON，
 * 回 {"ok","userId","token","ticket","error","message"}：token 是长期令牌（只存在本机，自动登录、登出用），ticket 是给游戏服务器的一次性票据。
 * 同步调用，只在后台线程里用。连不上、超时、回的不是 JSON 都算 error = "network"；SDK 自己的程序错误（比如地址不是 http）算 "client_error"，
 * 都按失败返回、不抛异常。本机地址（127.0.0.1）走明文 HTTP 要靠清单里的网络安全配置。
 */
final class AccountApi {
    /** 连不上、超时、回的不是 JSON。 */
    static final String ERROR_NETWORK = "network";
    /** SDK 自己出错（不是服务器回的）。 */
    static final String ERROR_CLIENT = "client_error";
    /** 服务器说令牌不认识、过期、作废了：只有这一种要清掉存着的令牌。 */
    static final String ERROR_TOKEN_INVALID = "token_invalid";
    private static final Charset UTF8 = Charset.forName("UTF-8");

    /** 一次调用的结果。 */
    static final class Result {
        final boolean ok;
        final String userId;
        final String token;
        final String ticket;
        final String error;
        final String message;

        Result(boolean ok, String userId, String token, String ticket, String error, String message) {
            this.ok = ok;
            this.userId = userId;
            this.token = token;
            this.ticket = ticket;
            this.error = error;
            this.message = message;
        }

        static Result failed(String error, String message) {
            return new Result(false, null, null, null, error, message);
        }

        @Override
        public String toString() {
            if (ok) return userId != null ? "ok (user " + userId + ")" : "ok"; // 登出的回复没有 userId
            return error + (message != null && message.length() > 0 ? " (" + message + ")" : "");
        }
    }

    private AccountApi() {
    }

    static Result register(SdkConfig config, String account, String password) {
        return post(config, "/register", body("account", account, "password", password));
    }

    static Result login(SdkConfig config, String account, String password) {
        return post(config, "/login", body("account", account, "password", password));
    }

    static Result refresh(SdkConfig config, String token) {
        return post(config, "/refresh", body("token", token, null, null));
    }

    static Result logout(SdkConfig config, String token) {
        return post(config, "/logout", body("token", token, null, null));
    }

    private static JSONObject body(String k1, String v1, String k2, String v2) {
        JSONObject o = new JSONObject();
        try {
            o.put(k1, v1);
            if (k2 != null) o.put(k2, v2);
        } catch (JSONException e) {
            throw new IllegalStateException(e);
        }
        return o;
    }

    private static Result post(SdkConfig config, String path, JSONObject request) {
        HttpURLConnection connection = null;
        try {
            connection = (HttpURLConnection) new URL(config.serverUrl + path).openConnection();
            // 连接、读各用时限的一半（≤ 0 = 不限，和游戏那边一样）。DNS、一个域名的几个地址各自的连接、在后台线程上排队都不算在内，
            // 所以不保证在游戏等的时限内结束：游戏那边到时限按失败处理，这边晚到的结果照样存下（比如换好的令牌）。
            int half = config.timeoutMs > 0 ? Math.max(1, config.timeoutMs / 2) : 0;
            connection.setConnectTimeout(half);
            connection.setReadTimeout(half);
            connection.setRequestMethod("POST");
            connection.setDoOutput(true);
            connection.setRequestProperty("Content-Type", "application/json; charset=utf-8");
            byte[] bytes = request.toString().getBytes(UTF8);
            connection.setFixedLengthStreamingMode(bytes.length);
            OutputStream out = connection.getOutputStream();
            try {
                out.write(bytes);
            } finally {
                out.close();
            }
            int status = connection.getResponseCode();
            InputStream in = status >= 400 ? connection.getErrorStream() : connection.getInputStream();
            String text = in != null ? readAll(in) : "";
            JSONObject reply;
            try {
                reply = new JSONObject(text);
            } catch (JSONException e) {
                return Result.failed(ERROR_NETWORK, "HTTP " + status + ": not JSON");
            }
            boolean ok = reply.optBoolean("ok", false);
            return new Result(ok, optString(reply, "userId"), optString(reply, "token"), optString(reply, "ticket"),
                    ok ? null : optString(reply, "error"), optString(reply, "message"));
        } catch (IOException e) {
            return Result.failed(ERROR_NETWORK, e.getClass().getSimpleName() + ": " + e.getMessage());
        } catch (RuntimeException e) {
            return Result.failed(ERROR_CLIENT, e.getClass().getSimpleName() + ": " + e.getMessage());
        } finally {
            if (connection != null) connection.disconnect();
        }
    }

    /** JSON 里的 null 当成没有（org.json 的 optString 会把 null 变成 "null"）。 */
    private static String optString(JSONObject o, String key) {
        return o.isNull(key) ? null : o.optString(key, null);
    }

    private static String readAll(InputStream in) throws IOException {
        try {
            ByteArrayOutputStream buffer = new ByteArrayOutputStream();
            byte[] chunk = new byte[4096];
            int n;
            while ((n = in.read(chunk)) > 0) buffer.write(chunk, 0, n);
            return new String(buffer.toByteArray(), UTF8);
        } finally {
            in.close();
        }
    }
}
