package com.junoframework.platform;

import android.app.Activity;
import android.os.Build;
import android.util.Log;

/**
 *安卓的返回键（docs/modules/input-camera-rendering-quality.md 的「输入」）。Unity 2022.3 的安卓播放器不一定把返回键送进新输入系统（测试机上收不到，
 * 有的手机上会以键盘 Esc 的身份进来），Active Input Handling 只用新的，所以这里直接从系统拿，经 Unity 的 [NativeBridge] 发一条通知
 * （kind = app.back，result = pressed）；C# 那边是 NativeBackKey → GameInput.BackPressed。
 ***只在编译开关 JUNOFRAMEWORK_ANDROID_BACK_KEY 开着时进包**（Player Settings 安卓页的 Scripting Define Symbols；
 * 出包时编辑器的 AndroidBackKeyBuild 按这个符号决定这个库进不进 Gradle 工程），默认关：返回键留给 Unity 自己处理。
 * 系统给返回键有两条路，两条都接上：
 * - **按键事件**（所有版本都装）：给 Unity 的 Activity 的窗口套一层回调，拦下 KEYCODE_BACK 和 KEYCODE_ESCAPE（按下、松开都不往下传，
 *   松开时算按了一下），免得新输入系统万一也收到、一下算两下。安卓 12 及以下返回键只走这条；13 起系统没给这个 App 开返回回调时
 *   也走这条（清单里开着也可能被厂商关掉，比如 OPPO 的系统日志 "predictive settings is disabled"）。
 * - **返回回调**（安卓 13 起再登记）：系统开着返回回调时，返回键在到达界面之前就转给回调了，按键事件那条收不到。用 PRIORITY_OVERLAY 登记：
 *   Unity 自己的回调优先级是 1、每次回前台重新登记一次；优先级高的总是先收到，和登记先后无关，Unity 的就不会再被调到
 *   （它只是把返回键转给旧输入，只用新输入时没有用）。系统没开返回回调时登记会被忽略（系统打一条警告）。
 * 同一下只会走其中一条。SDK 自己的界面（另一个 Activity）、系统对话框（比如 SDK 的退出框）、输入法在前面时，返回键由它们自己处理，不经过这里。
 * 只装在第一次调 install 时的 Unity Activity 上（Unity 的 Activity 不因为配置变化重建）。
 */
public final class JunoFrameworkBackKey {
    static final String TAG = "JunoFrameworkPlatform";

    /** 通知的 kind、result（和 C# 的 NativeProtocol.AppBack、BackPressed、Failed 一致）。 */
    static final String KIND = "app.back";
    static final String PRESSED = "pressed";
    static final String FAILED = "failed";

    /** 装的状态（mode() 的取值，C# 的 NativeBackKey 认这几个）；装成了的是用 "+" 连起来的几条路，比如 "key_event+callback"。 */
    static final String MODE_NONE = "none";
    static final String MODE_INSTALLING = "installing";
    static final String MODE_FAILED = "failed";
    /** 两条路的名字（mode() 里的部分，也是 lastSource() 的取值）。 */
    static final String SOURCE_KEY_EVENT = "key_event";
    static final String SOURCE_CALLBACK = "callback";

    private static volatile String mode = MODE_NONE;
    private static volatile String failure = "";
    private static volatile String lastSource = "";
    private static boolean started;

    private JunoFrameworkBackKey() {
    }

    /** Unity 启动时调（任何线程）：到 UI 线程上装好。重复调不会装第二次。返回调用时的状态（installing，或者 failed）。 */
    public static synchronized String install() {
        if (started) return mode;
        final Activity activity = UnityMessages.activity();
        if (activity == null) {
            fail("no Unity activity", null);
            return mode;
        }
        started = true;
        mode = MODE_INSTALLING;
        activity.runOnUiThread(new Runnable() {
            @Override
            public void run() {
                installOnUiThread(activity);
            }
        });
        return mode;
    }

    /** 两条路各装各的：一条装不上不影响另一条；有装不上的就报（装上的照样用）。 */
    private static void installOnUiThread(Activity activity) {
        StringBuilder installed = new StringBuilder();
        StringBuilder errors = new StringBuilder();
        try {
            BackKeyEventHook.install(activity);
            installed.append(SOURCE_KEY_EVENT);
        } catch (Throwable t) {
            errors.append("key event hook: ").append(t);
            Log.e(TAG, "cannot install the back key event hook", t);
        }
        if (Build.VERSION.SDK_INT >= 33) {
            try {
                BackCallbackApi33.register(activity);
                installed.append(installed.length() > 0 ? "+" : "").append(SOURCE_CALLBACK);
            } catch (Throwable t) {
                errors.append(errors.length() > 0 ? "; " : "").append("back callback: ").append(t);
                Log.e(TAG, "cannot register the back callback", t);
            }
        }
        mode = installed.length() > 0 ? installed.toString() : MODE_FAILED;
        Log.i(TAG, "back key: " + mode + " (Android API " + Build.VERSION.SDK_INT + ")");
        if (errors.length() > 0) fail(errors.toString(), null);
    }

    /** 装不上（全部或一部分）：记下原因，也发一条通知（result = failed，error 是原因），C# 那边打错误日志。 */
    private static void fail(String reason, Throwable t) {
        failure = reason;
        if (!mode.contains(SOURCE_KEY_EVENT) && !mode.contains(SOURCE_CALLBACK)) mode = MODE_FAILED;
        Log.e(TAG, "cannot install the back key handler: " + reason, t);
        UnityMessages.send(KIND, FAILED, reason);
    }

    /** 装成了哪种：none / installing / failed，或者装上的几条路（key_event、callback，用 "+" 连起来）。 */
    public static String mode() {
        return mode;
    }

    /** 装不上时的原因（都装上了时是空的）。 */
    public static String failure() {
        return failure;
    }

    /** 最近一次返回键是从哪条路来的（key_event / callback；还没按过时是空的）。在不同的手机上看系统走的是哪条。 */
    public static String lastSource() {
        return lastSource;
    }

    /** 返回键按了一下（UI 线程上调）。 */
    static void pressed(String source) {
        lastSource = source;
        Log.i(TAG, "back pressed (" + source + ")");
        UnityMessages.send(KIND, PRESSED, null);
    }

    /** 测试钩子：当作按了一下返回键，走一遍发通知到 GameInput 的路（C# 那边只在开发包里调）。 */
    public static void devPress() {
        pressed("test");
    }
}
