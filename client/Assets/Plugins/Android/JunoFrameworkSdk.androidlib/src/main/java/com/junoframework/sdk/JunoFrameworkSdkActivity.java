package com.junoframework.sdk;

import android.app.Activity;
import android.graphics.Typeface;
import android.os.Build;
import android.os.Bundle;
import android.text.InputType;
import android.util.Log;
import android.util.TypedValue;
import android.view.Gravity;
import android.view.View;
import android.view.inputmethod.EditorInfo;
import android.widget.Button;
import android.widget.EditText;
import android.widget.LinearLayout;
import android.widget.ScrollView;
import android.widget.TextView;
import android.window.OnBackInvokedCallback;
import android.window.OnBackInvokedDispatcher;

/**
 *SDK 自己的登录 / 注册界面：账号、密码、确定、取消，错误显示在界面上。
 *切换模式（悬浮窗里的"切换账号"打开）：和登录一样，但不是游戏发的请求——成功后发通知 login.switched
 * （JunoFrameworkSdk.deliverSwitch），取消、被系统关掉什么都不回（还是原来的账号）。像真渠道 SDK 一样是单独的 Activity，
 * 出来时 Unity 会被切到后台（OnApplicationPause）。布局用代码搭（不用资源编辑器），文字按名字取资源（Res），跟着系统语言（res/values、values-zh）。
 * 方向跟着下面的游戏（清单里 screenOrientation = behind），根视图 fitsSystemWindows 避开系统栏（targetSdk 35 起系统强制全面屏）。
 * 结果只回一次：确定且服务器回成功、取消、返回键；还没回就被系统关掉时回"取消"。
 * 进程被系统杀掉后从最近任务回来时，系统只重建最上面的这个界面，游戏还没起来、SDK 没有配置，原来的请求也不在了：直接关掉，让下面的游戏重新启动。
 * 返回键：Unity 的清单开了 enableOnBackInvokedCallback，安卓 13 起系统不调 onBackPressed，要登记 OnBackInvokedCallback；13 以下照旧用 onBackPressed。
 */
public final class JunoFrameworkSdkActivity extends Activity {
    static final String EXTRA_ID = "com.junoframework.sdk.id";
    static final String EXTRA_MODE = "com.junoframework.sdk.mode";
    static final String MODE_LOGIN = "login";
    static final String MODE_REGISTER = "register";
    static final String MODE_SWITCH = "switch";

    private int requestId;
    private String mode;
    private String kind;
    private boolean replied;
    private boolean busy;

    private EditText account;
    private EditText password;
    private TextView error;
    private Button ok;
    private Button cancel;

    @Override
    protected void onCreate(Bundle savedInstanceState) {
        super.onCreate(savedInstanceState);
        if (JunoFrameworkSdk.config() == null) {
            Log.w(UnityBridge.TAG, "the login screen was restored without the game (the process was restarted); closing it");
            replied = true;
            finish();
            return;
        }
        requestId = getIntent().getIntExtra(EXTRA_ID, 0);
        String requested = getIntent().getStringExtra(EXTRA_MODE);
        mode = MODE_REGISTER.equals(requested) ? MODE_REGISTER : MODE_SWITCH.equals(requested) ? MODE_SWITCH : MODE_LOGIN;
        kind = MODE_REGISTER.equals(mode) ? JunoFrameworkSdk.KIND_REGISTER : MODE_SWITCH.equals(mode) ? JunoFrameworkSdk.KIND_SWITCHED : JunoFrameworkSdk.KIND_LOGIN;
        setContentView(buildLayout());
        if (Build.VERSION.SDK_INT >= 33) BackCallback.register(this);
    }

    private View buildLayout() {
        int pad = dp(24);
        LinearLayout column = new LinearLayout(this);
        column.setOrientation(LinearLayout.VERTICAL);
        column.setPadding(pad, pad, pad, pad);
        column.setGravity(Gravity.CENTER_HORIZONTAL);

        TextView brand = text(Res.string(this, "junoframework_sdk_brand"), 14, false);
        column.addView(brand, matchWrap(0));
        TextView title = text(Res.string(this, MODE_REGISTER.equals(mode) ? "junoframework_sdk_register_title"
                : MODE_SWITCH.equals(mode) ? "junoframework_sdk_exit_switch" : "junoframework_sdk_login_title"), 22, true);
        column.addView(title, matchWrap(dp(4)));

        account = new EditText(this);
        account.setHint(Res.string(this, "junoframework_sdk_account_hint"));
        account.setSingleLine(true);
        account.setInputType(InputType.TYPE_CLASS_TEXT | InputType.TYPE_TEXT_FLAG_NO_SUGGESTIONS);
        account.setImeOptions(EditorInfo.IME_ACTION_NEXT);
        if (MODE_LOGIN.equals(mode)) account.setText(SdkStorage.account(this));
        column.addView(account, matchWrap(dp(24)));

        password = new EditText(this);
        password.setHint(Res.string(this, "junoframework_sdk_password_hint"));
        password.setSingleLine(true);
        password.setInputType(InputType.TYPE_CLASS_TEXT | InputType.TYPE_TEXT_VARIATION_PASSWORD);
        password.setImeOptions(EditorInfo.IME_ACTION_DONE);
        password.setOnEditorActionListener(new TextView.OnEditorActionListener() {
            @Override
            public boolean onEditorAction(TextView v, int actionId, android.view.KeyEvent event) {
                if (actionId != EditorInfo.IME_ACTION_DONE) return false;
                submit();
                return true;
            }
        });
        column.addView(password, matchWrap(dp(8)));

        error = text("", 14, false);
        error.setTextColor(0xFFD32F2F);
        column.addView(error, matchWrap(dp(8)));

        LinearLayout buttons = new LinearLayout(this);
        buttons.setOrientation(LinearLayout.HORIZONTAL);
        cancel = new Button(this);
        cancel.setText(Res.string(this, "junoframework_sdk_cancel"));
        cancel.setOnClickListener(new View.OnClickListener() {
            @Override
            public void onClick(View v) {
                finishWith(JunoFrameworkSdk.CANCELLED, null);
            }
        });
        ok = new Button(this);
        ok.setText(Res.string(this, MODE_REGISTER.equals(mode) ? "junoframework_sdk_register_ok" : "junoframework_sdk_login_ok"));
        ok.setOnClickListener(new View.OnClickListener() {
            @Override
            public void onClick(View v) {
                submit();
            }
        });
        buttons.addView(cancel, new LinearLayout.LayoutParams(0, LinearLayout.LayoutParams.WRAP_CONTENT, 1f));
        buttons.addView(ok, new LinearLayout.LayoutParams(0, LinearLayout.LayoutParams.WRAP_CONTENT, 1f));
        column.addView(buttons, matchWrap(dp(16)));

        ScrollView root = new ScrollView(this);
        root.setFitsSystemWindows(true);
        root.setFillViewport(true);
        root.setBackgroundColor(0xFFFFFFFF);
        root.addView(column, new ScrollView.LayoutParams(ScrollView.LayoutParams.MATCH_PARENT, ScrollView.LayoutParams.WRAP_CONTENT));
        return root;
    }

    private void submit() {
        if (busy || replied) return;
        final String name = account.getText().toString().trim();
        final String secret = password.getText().toString();
        if (name.length() == 0 || secret.length() == 0) {
            error.setText(Res.string(this, "junoframework_sdk_error_empty"));
            return;
        }
        setBusy(true);
        error.setText(Res.string(this, "junoframework_sdk_working"));
        final SdkConfig config = JunoFrameworkSdk.config();
        JunoFrameworkSdk.runInBackground(mode, new Runnable() {
            @Override
            public void run() {
                showResult(MODE_REGISTER.equals(mode) ? AccountApi.register(config, name, secret) : AccountApi.login(config, name, secret), name);
            }
        }, new Runnable() {
            @Override
            public void run() {
                showResult(AccountApi.Result.failed(AccountApi.ERROR_CLIENT, "SDK error"), name);
            }
        });
    }

    /** 后台线程上调：结果回到界面上（成功就交给游戏、关掉界面；失败就显示原因、可以再试）。 */
    private void showResult(final AccountApi.Result result, final String name) {
        Log.i(UnityBridge.TAG, mode + ": " + result);
        runOnUiThread(new Runnable() {
            @Override
            public void run() {
                if (replied) return;
                if (result.ok) {
                    replied = true;
                    if (MODE_SWITCH.equals(mode)) JunoFrameworkSdk.deliverSwitch(getApplicationContext(), name, result);
                    else JunoFrameworkSdk.deliver(getApplicationContext(), kind, requestId, name, result);
                    finish();
                } else {
                    setBusy(false);
                    error.setText(messageFor(result.error));
                }
            }
        });
    }

    private String messageFor(String code) {
        if ("invalid_input".equals(code)) return Res.string(this, "junoframework_sdk_error_invalid");
        if ("name_taken".equals(code)) return Res.string(this, "junoframework_sdk_error_taken");
        if ("wrong_password".equals(code)) return Res.string(this, "junoframework_sdk_error_wrong");
        if (AccountApi.ERROR_NETWORK.equals(code)) return Res.string(this, "junoframework_sdk_error_network");
        return Res.string(this, "junoframework_sdk_error_other");
    }

    private void setBusy(boolean value) {
        busy = value;
        account.setEnabled(!value);
        password.setEnabled(!value);
        ok.setEnabled(!value);
    }

    private void finishWith(String result, String errorText) {
        if (!replied) {
            replied = true;
            replyToGame(result, errorText);
        }
        finish();
    }

    /** 回给游戏（切换模式不是游戏发的请求：不回，还是原来的账号）。 */
    private void replyToGame(String result, String errorText) {
        if (MODE_SWITCH.equals(mode)) Log.i(UnityBridge.TAG, "switch account: " + result + (errorText != null ? " (" + errorText + ")" : ""));
        else UnityBridge.reply(kind, requestId, result, null, null, errorText);
    }

    @Override
    @SuppressWarnings("deprecation")
    public void onBackPressed() {
        finishWith(JunoFrameworkSdk.CANCELLED, null);
    }

    /** 安卓 13 起的返回键（单独一个类：低版本上不加载 OnBackInvokedCallback）。 */
    private static final class BackCallback {
        static void register(final JunoFrameworkSdkActivity activity) {
            activity.getOnBackInvokedDispatcher().registerOnBackInvokedCallback(OnBackInvokedDispatcher.PRIORITY_DEFAULT, new OnBackInvokedCallback() {
                @Override
                public void onBackInvoked() {
                    activity.finishWith(JunoFrameworkSdk.CANCELLED, null);
                }
            });
        }
    }

    @Override
    protected void onDestroy() {
        // 被系统关掉（比如切到后台太久）、还没给结果：当玩家取消了，游戏那边不会一直等
        if (!replied && !isChangingConfigurations()) {
            replied = true;
            replyToGame(JunoFrameworkSdk.CANCELLED, "closed by the system");
        }
        super.onDestroy();
    }

    private TextView text(String value, int sp, boolean bold) {
        TextView view = new TextView(this);
        view.setText(value);
        view.setTextSize(TypedValue.COMPLEX_UNIT_SP, sp);
        view.setGravity(Gravity.CENTER_HORIZONTAL);
        if (bold) view.setTypeface(Typeface.DEFAULT_BOLD);
        return view;
    }

    private LinearLayout.LayoutParams matchWrap(int topMargin) {
        LinearLayout.LayoutParams params = new LinearLayout.LayoutParams(LinearLayout.LayoutParams.MATCH_PARENT, LinearLayout.LayoutParams.WRAP_CONTENT);
        params.topMargin = topMargin;
        return params;
    }

    private int dp(int value) {
        return Math.round(TypedValue.applyDimension(TypedValue.COMPLEX_UNIT_DIP, value, getResources().getDisplayMetrics()));
    }
}
