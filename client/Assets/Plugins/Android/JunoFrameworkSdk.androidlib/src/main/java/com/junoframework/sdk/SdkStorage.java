package com.junoframework.sdk;

import android.content.Context;
import android.content.SharedPreferences;

/**
 * SDK 自己存的东西（SharedPreferences "junoframework_sdk"）：上次登录的账号名（登录界面预先填好）、userId、令牌（自动登录用）。
 * 真 SDK 会加密存令牌（不在本项）。卸载 App 时跟着清掉。
 */
final class SdkStorage {
    private static final String FILE = "junoframework_sdk";
    private static final String ACCOUNT = "account";
    private static final String USER_ID = "user_id";
    private static final String TOKEN = "token";

    private SdkStorage() {
    }

    private static SharedPreferences prefs(Context context) {
        return context.getApplicationContext().getSharedPreferences(FILE, Context.MODE_PRIVATE);
    }

    static String account(Context context) {
        return prefs(context).getString(ACCOUNT, "");
    }

    static String token(Context context) {
        return prefs(context).getString(TOKEN, null);
    }

    static void saveLogin(Context context, String account, String userId, String token) {
        SharedPreferences.Editor editor = prefs(context).edit().putString(USER_ID, userId).putString(TOKEN, token);
        if (account != null) editor.putString(ACCOUNT, account);
        editor.apply();
    }

    /** 登出、令牌失效：清掉令牌（账号名留着，下次登录预先填好）。 */
    static void clearToken(Context context) {
        prefs(context).edit().remove(USER_ID).remove(TOKEN).apply();
    }
}
