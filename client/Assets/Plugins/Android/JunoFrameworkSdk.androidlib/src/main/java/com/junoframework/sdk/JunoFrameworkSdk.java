package com.junoframework.sdk;

import android.app.Activity;
import android.app.AlertDialog;
import android.content.Context;
import android.content.DialogInterface;
import android.content.Intent;
import android.util.Log;

import org.json.JSONException;
import org.json.JSONObject;

import java.util.concurrent.ExecutorService;
import java.util.concurrent.Executors;

/**
 *本项目自己写的"渠道 SDK"的入口（Unity 那边是 Assets/Scripts/Game/Native/AndroidNativeSdk.cs，文档 docs/platforms.md）。
 * 形状照真渠道 SDK：自带登录 / 注册界面（JunoFrameworkSdkActivity），成功后给游戏 userId + 一次性的票据，游戏服务器拿票据去 SDK 服务器验证；
 * 能自动登录（存着的长期令牌换新的，同时拿到新票据）、登出；退出游戏时弹 SDK 的退出框（退出 / 切换账号 / 取消）。
 *上报角色信息（reportRole，只查字段、打日志）；悬浮窗（JunoFrameworkSdkFloat）里切换账号、退出登录，
 * 结果用通知（请求编号 0）告诉游戏：login.switched（带新账号的 userId 和票据）、login.loggedOut。
 * 长期令牌只存在本机（SdkStorage），不交给游戏；交给游戏的票据用一次就作废，哪里都不存。
 * 所有方法由 Unity 在它的主线程上调，第一个参数是请求编号；结果异步地用 UnityBridge.reply 发回（kind、result 的约定见 NativeProtocol.cs）。
 * SDK 自己的程序错误不能带崩游戏进程：后台的活都经 runInBackground（接住异常、按失败回），弹框也包起来。
 * 测试钩子 setTestOutcome、devFloat 只在 init 时游戏声明是开发包才生效：让下一次登录 / 注册 / 退出框 / 切换账号不弹界面，触发悬浮窗里的操作（冒烟测试用）。
 */
public final class JunoFrameworkSdk {
    static final String KIND_INIT = "login.init";
    static final String KIND_LOGIN = "login.login";
    static final String KIND_REGISTER = "login.register";
    static final String KIND_AUTO = "login.autoLogin";
    static final String KIND_LOGOUT = "login.logout";
    static final String KIND_EXIT = "login.exit";
    static final String KIND_REPORT_ROLE = "login.reportRole";
    static final String KIND_SWITCHED = "login.switched";
    static final String KIND_LOGGED_OUT = "login.loggedOut";
    static final String KIND_DEV_FLOAT = "login.devFloat";

    static final String SUCCESS = "success";
    static final String CANCELLED = "cancelled";
    static final String FAILED = "failed";
    static final String NO_CREDENTIAL = "no_credential";

    /** 网络请求都在这一个后台线程上按顺序发（用 runInBackground）。 */
    private static final ExecutorService WORKER = Executors.newSingleThreadExecutor();

    private static volatile SdkConfig config;
    private static TestOutcome testLogin;
    private static TestOutcome testRegister;
    private static TestOutcome testSwitch;
    private static String testExit;

    private static final class TestOutcome {
        final String outcome;
        final String account;
        final String password;

        TestOutcome(String outcome, String account, String password) {
            this.outcome = outcome;
            this.account = account;
            this.password = password;
        }
    }

    private JunoFrameworkSdk() {
    }

    /** 游戏初始化时给的配置；还没初始化（或者进程被系统杀掉后重建、游戏还没起来）时是 null。 */
    static SdkConfig config() {
        return config;
    }

    // ---- 游戏调的 ----

    public static void init(int id, String configJson) {
        try {
            config = SdkConfig.parse(configJson);
            Log.i(UnityBridge.TAG, "init: server " + config.serverUrl + (config.dev ? ", development build" : ""));
            UnityBridge.reply(KIND_INIT, id, SUCCESS);
        } catch (Exception e) {
            Log.e(UnityBridge.TAG, "init failed: " + configJson, e);
            UnityBridge.reply(KIND_INIT, id, FAILED, null, null, "bad config: " + e.getMessage());
        }
    }

    public static void login(int id) {
        signIn(id, JunoFrameworkSdkActivity.MODE_LOGIN);
    }

    public static void register(int id) {
        signIn(id, JunoFrameworkSdkActivity.MODE_REGISTER);
    }

    /**
     * 不弹界面：用存着的令牌向服务器换新的（同时拿到给游戏的票据）。没存过回 no_credential；服务器明确说令牌失效（token_invalid：过期、登出过、
     * 被别的设备刷新换掉了）时清掉再回 no_credential；其余的失败（连不上、服务器出错、以后的限流、网关回的别的错误）留着令牌、回 failed。
     */
    public static void autoLogin(final int id) {
        final Context context = context(KIND_AUTO, id);
        if (context == null) return;
        final String token = SdkStorage.token(context);
        if (token == null || token.length() == 0) {
            UnityBridge.reply(KIND_AUTO, id, NO_CREDENTIAL);
            return;
        }
        final SdkConfig current = config;
        runInBackground("auto login", new Runnable() {
            @Override
            public void run() {
                AccountApi.Result result = AccountApi.refresh(current, token);
                Log.i(UnityBridge.TAG, "auto login: " + result);
                if (result.ok) {
                    SdkStorage.saveLogin(context, null, result.userId, result.token);
                    UnityBridge.reply(KIND_AUTO, id, SUCCESS, result.userId, result.ticket, null);
                    JunoFrameworkSdkFloat.show();
                } else if (AccountApi.ERROR_TOKEN_INVALID.equals(result.error)) {
                    SdkStorage.clearToken(context);
                    JunoFrameworkSdkFloat.hide();
                    UnityBridge.reply(KIND_AUTO, id, NO_CREDENTIAL, null, null, result.toString());
                } else {
                    UnityBridge.reply(KIND_AUTO, id, FAILED, null, null, result.toString());
                }
            }
        }, failWith(KIND_AUTO, id));
    }

    /** 登出：先清掉本地的令牌（以后不再自动登录），再尽力通知服务器吊销它；通知不到也算登出成功。 */
    public static void logout(final int id) {
        final Context context = context(KIND_LOGOUT, id);
        if (context == null) return;
        final String token = SdkStorage.token(context);
        SdkStorage.clearToken(context);
        JunoFrameworkSdkFloat.hide();
        final SdkConfig current = config;
        runInBackground("logout", new Runnable() {
            @Override
            public void run() {
                if (token != null && token.length() > 0) Log.i(UnityBridge.TAG, "logout: " + AccountApi.logout(current, token));
                UnityBridge.reply(KIND_LOGOUT, id, SUCCESS);
            }
        }, new Runnable() {
            @Override
            public void run() {
                UnityBridge.reply(KIND_LOGOUT, id, SUCCESS); // 本地的令牌已经清掉了：通知不到服务器也算登出了
            }
        });
    }

    /**
     * SDK 的退出框（系统对话框，盖在游戏上）：退出 / 切换账号（canSwitchAccount 时才有）/ 取消；返回键 = 取消。
     * 弹不出来（比如 Unity 的界面正在关）时回 failed，不抛到主线程上。
     */
    public static void exit(final int id, final boolean canSwitchAccount) {
        if (config == null) {
            UnityBridge.reply(KIND_EXIT, id, FAILED, null, null, "not initialized");
            return;
        }
        String test = takeTestExit();
        if (test != null) {
            UnityBridge.reply(KIND_EXIT, id, test);
            return;
        }
        final Activity activity = UnityBridge.activity();
        if (activity == null) {
            UnityBridge.reply(KIND_EXIT, id, FAILED, null, null, "no activity");
            return;
        }
        activity.runOnUiThread(new Runnable() {
            @Override
            public void run() {
                final boolean[] replied = {false};
                final ReplyOnce once = new ReplyOnce() {
                    @Override
                    public void send(String result, String error) {
                        if (replied[0]) return;
                        replied[0] = true;
                        UnityBridge.reply(KIND_EXIT, id, result, null, null, error);
                    }
                };
                try {
                    showExitDialog(activity, canSwitchAccount, once);
                } catch (RuntimeException e) {
                    Log.e(UnityBridge.TAG, "exit dialog failed", e);
                    once.send(FAILED, "cannot show the exit dialog: " + e);
                }
            }
        });
    }

    /**
     *上报角色信息（json 是 Unity 的 NativeRoleReport：roleEvent、roleId、roleName、level、serverId、serverName）。
     * 真渠道 SDK 发给渠道服务器；本 SDK 只查字段齐不齐、有没有登录着的账号，打日志后回 success，不齐、没登录回 failed。
     */
    public static void reportRole(int id, String json) {
        if (config == null) {
            UnityBridge.reply(KIND_REPORT_ROLE, id, FAILED, null, null, "not initialized");
            return;
        }
        Activity activity = UnityBridge.activity();
        String problem;
        String summary = null;
        try {
            JSONObject o = new JSONObject(json);
            String event = o.optString("roleEvent", "");
            String roleId = o.optString("roleId", "");
            String roleName = o.optString("roleName", "");
            int level = o.optInt("level", 0);
            String serverId = o.optString("serverId", "");
            String serverName = o.optString("serverName", "");
            if (!"createRole".equals(event) && !"enterGame".equals(event) && !"levelUp".equals(event)) problem = "unknown roleEvent '" + event + "'";
            else if (roleId.length() == 0 || roleName.length() == 0 || serverId.length() == 0 || serverName.length() == 0) problem = "missing field";
            else if (level < 1) problem = "level must be at least 1";
            else if (activity == null || isEmpty(SdkStorage.token(activity))) problem = "no account is logged in to the SDK";
            else {
                problem = null;
                summary = event + ": role " + roleId + " '" + roleName + "' level " + level + " on server " + serverId + " (" + serverName + ")";
            }
        } catch (JSONException e) {
            problem = "bad JSON: " + e.getMessage();
        }
        if (problem != null) {
            Log.w(UnityBridge.TAG, "reportRole refused: " + problem);
            UnityBridge.reply(KIND_REPORT_ROLE, id, FAILED, null, null, problem);
            return;
        }
        Log.i(UnityBridge.TAG, "reportRole " + summary);
        UnityBridge.reply(KIND_REPORT_ROLE, id, SUCCESS);
    }

    /**
     * 测试钩子（只在开发包里生效）：action 是 "login" / "register" / "switch" / "exit"。登录、注册、切换账号的 outcome 是 "success"（用 account、
     * password 照样向服务器登录 / 注册）/ "cancelled" / "failed"；退出框的 outcome 是 "exit" / "switch_account" / "cancel"。只管下一次。
     */
    public static void setTestOutcome(String action, String outcome, String account, String password) {
        SdkConfig current = config;
        if (current == null || !current.dev) {
            Log.w(UnityBridge.TAG, "setTestOutcome ignored (not a development build)");
            return;
        }
        synchronized (JunoFrameworkSdk.class) {
            if ("login".equals(action)) testLogin = new TestOutcome(outcome, account, password);
            else if ("register".equals(action)) testRegister = new TestOutcome(outcome, account, password);
            else if ("switch".equals(action)) testSwitch = new TestOutcome(outcome, account, password);
            else if ("exit".equals(action)) testExit = outcome;
        }
    }

    /**
     * 测试钩子（只在开发包里生效）：触发悬浮窗里的操作。action："switch"（切换账号，同点悬浮窗的"切换账号"；有 setTestOutcome("switch", ...)
     * 时不弹界面，切换成功先发 login.switched 再回 success，取消、失败回对应的 result）、"logout"（同"退出登录"，先发 login.loggedOut 再回 success）、
     * "state"（回 visible / hidden）。
     */
    public static void devFloat(int id, String action) {
        SdkConfig current = config;
        if (current == null || !current.dev) {
            UnityBridge.reply(KIND_DEV_FLOAT, id, FAILED, null, null, "not a development build");
            return;
        }
        if ("state".equals(action)) {
            UnityBridge.reply(KIND_DEV_FLOAT, id, JunoFrameworkSdkFloat.isVisible() ? "visible" : "hidden");
        } else if ("logout".equals(action)) {
            Activity activity = UnityBridge.activity();
            if (activity == null) {
                UnityBridge.reply(KIND_DEV_FLOAT, id, FAILED, null, null, "no activity");
                return;
            }
            logoutFromFloat(activity.getApplicationContext());
            UnityBridge.reply(KIND_DEV_FLOAT, id, SUCCESS);
        } else if ("switch".equals(action)) {
            Activity activity = UnityBridge.activity();
            if (activity == null) {
                UnityBridge.reply(KIND_DEV_FLOAT, id, FAILED, null, null, "no activity");
                return;
            }
            switchAccount(activity, id);
        } else {
            UnityBridge.reply(KIND_DEV_FLOAT, id, FAILED, null, null, "unknown action '" + action + "'");
        }
    }

    // ---- 悬浮窗（JunoFrameworkSdkFloat）用的 ----

    /**
     * 切换账号：弹 SDK 的登录界面（切换模式），成功后 deliverSwitch。有测试钩子给的结果时不弹界面。devId 不是 0 时是测试钩子 devFloat 的请求：
     * 不弹界面的那种等切换有了结果再回它（success / cancelled / failed），弹界面的界面出来就回 success。
     */
    static void switchAccount(final Activity activity, final int devId) {
        if (config == null) {
            if (devId != 0) UnityBridge.reply(KIND_DEV_FLOAT, devId, FAILED, null, null, "not initialized");
            return;
        }
        final Context context = activity.getApplicationContext();
        final TestOutcome test = takeTestSwitch();
        if (test != null) {
            if (!SUCCESS.equals(test.outcome)) {
                Log.i(UnityBridge.TAG, "switch account (test): " + test.outcome);
                if (devId != 0) UnityBridge.reply(KIND_DEV_FLOAT, devId, test.outcome);
                return;
            }
            final SdkConfig current = config;
            runInBackground("test switch", new Runnable() {
                @Override
                public void run() {
                    AccountApi.Result result = AccountApi.login(current, test.account, test.password);
                    Log.i(UnityBridge.TAG, "switch account (test): " + result);
                    deliverSwitch(context, test.account, result);
                    if (devId != 0) UnityBridge.reply(KIND_DEV_FLOAT, devId, result.ok ? SUCCESS : FAILED, null, null, result.ok ? null : result.toString());
                }
            }, devId != 0 ? failWith(KIND_DEV_FLOAT, devId) : null);
            return;
        }
        try {
            Intent intent = new Intent(activity, JunoFrameworkSdkActivity.class);
            intent.putExtra(JunoFrameworkSdkActivity.EXTRA_MODE, JunoFrameworkSdkActivity.MODE_SWITCH);
            activity.startActivity(intent);
            if (devId != 0) UnityBridge.reply(KIND_DEV_FLOAT, devId, SUCCESS);
        } catch (RuntimeException e) {
            Log.e(UnityBridge.TAG, "cannot open the switch account screen", e);
            if (devId != 0) UnityBridge.reply(KIND_DEV_FLOAT, devId, FAILED, null, null, "cannot open the screen");
        }
    }

    /**
     * 切换账号的结果（任何线程）：成功时存下新账号和令牌、吊销原来的令牌、显示悬浮窗，发通知 login.switched（新账号的 userId 和票据）；
     * 失败只打日志（界面上已经显示了原因；测试钩子的由调用方回）。
     */
    static void deliverSwitch(Context context, String account, AccountApi.Result result) {
        if (!result.ok) {
            Log.i(UnityBridge.TAG, "switch account failed: " + result);
            return;
        }
        String previous = SdkStorage.token(context);
        SdkStorage.saveLogin(context, account, result.userId, result.token);
        revokeReplaced(previous, result.token);
        JunoFrameworkSdkFloat.show();
        UnityBridge.reply(KIND_SWITCHED, 0, SUCCESS, result.userId, result.ticket, null);
    }

    /** 悬浮窗里的退出登录：清令牌、隐藏悬浮窗、在后台让服务器吊销，发通知 login.loggedOut（游戏跟着回登录界面）。 */
    static void logoutFromFloat(Context context) {
        final String token = SdkStorage.token(context);
        SdkStorage.clearToken(context);
        JunoFrameworkSdkFloat.hide();
        UnityBridge.reply(KIND_LOGGED_OUT, 0, SUCCESS, null, null, "logged out in the SDK's account window");
        final SdkConfig current = config;
        if (current != null && !isEmpty(token)) {
            runInBackground("logout from the account window", new Runnable() {
                @Override
                public void run() {
                    Log.i(UnityBridge.TAG, "logout from the account window: " + AccountApi.logout(current, token));
                }
            }, null);
        }
    }

    // ---- 内部 ----

    interface ReplyOnce {
        void send(String result, String error);
    }

    /**
     * 在后台线程上跑 body。body 抛异常时只打日志、再跑 onError（一般是按失败回给游戏，免得游戏一直等）：SDK 的程序错误不带崩游戏进程
     * （ExecutorService 里没接住的异常会走安卓默认的处理，杀掉整个进程）。
     */
    static void runInBackground(final String what, final Runnable body, final Runnable onError) {
        WORKER.execute(new Runnable() {
            @Override
            public void run() {
                try {
                    body.run();
                } catch (RuntimeException e) {
                    Log.e(UnityBridge.TAG, what + " failed", e);
                    if (onError == null) return;
                    try {
                        onError.run();
                    } catch (RuntimeException again) {
                        Log.e(UnityBridge.TAG, what + ": reporting the failure failed too", again);
                    }
                }
            }
        });
    }

    private static Runnable failWith(final String kind, final int id) {
        return new Runnable() {
            @Override
            public void run() {
                UnityBridge.reply(kind, id, FAILED, null, null, "SDK error (see logcat)");
            }
        };
    }

    private static void showExitDialog(Activity activity, boolean canSwitchAccount, final ReplyOnce once) {
        AlertDialog.Builder builder = new AlertDialog.Builder(activity, android.R.style.Theme_DeviceDefault_Light_Dialog_Alert)
                .setTitle(Res.string(activity, "junoframework_sdk_exit_title"))
                .setMessage(Res.string(activity, canSwitchAccount ? "junoframework_sdk_exit_message" : "junoframework_sdk_exit_message_plain"))
                .setPositiveButton(Res.string(activity, "junoframework_sdk_exit_quit"), new DialogInterface.OnClickListener() {
                    @Override
                    public void onClick(DialogInterface dialog, int which) {
                        once.send("exit", null);
                    }
                })
                .setNegativeButton(Res.string(activity, "junoframework_sdk_cancel"), new DialogInterface.OnClickListener() {
                    @Override
                    public void onClick(DialogInterface dialog, int which) {
                        once.send("cancel", null);
                    }
                })
                .setOnCancelListener(new DialogInterface.OnCancelListener() {
                    @Override
                    public void onCancel(DialogInterface dialog) {
                        once.send("cancel", null);
                    }
                });
        if (canSwitchAccount)
            builder.setNeutralButton(Res.string(activity, "junoframework_sdk_exit_switch"), new DialogInterface.OnClickListener() {
                @Override
                public void onClick(DialogInterface dialog, int which) {
                    once.send("switch_account", null);
                }
            });
        builder.show();
    }

    private static void signIn(final int id, final String mode) {
        final String kind = JunoFrameworkSdkActivity.MODE_REGISTER.equals(mode) ? KIND_REGISTER : KIND_LOGIN;
        final Context context = context(kind, id);
        if (context == null) return;
        TestOutcome test = takeTestSignIn(mode);
        if (test != null) {
            if (!SUCCESS.equals(test.outcome)) {
                UnityBridge.reply(kind, id, test.outcome, null, null, FAILED.equals(test.outcome) ? "simulated failure" : null);
                return;
            }
            final TestOutcome t = test;
            final SdkConfig current = config;
            runInBackground("test " + mode, new Runnable() {
                @Override
                public void run() {
                    AccountApi.Result result = JunoFrameworkSdkActivity.MODE_REGISTER.equals(mode)
                            ? AccountApi.register(current, t.account, t.password) : AccountApi.login(current, t.account, t.password);
                    Log.i(UnityBridge.TAG, "test " + mode + ": " + result);
                    deliver(context, kind, id, t.account, result);
                }
            }, failWith(kind, id));
            return;
        }
        Activity activity = UnityBridge.activity();
        if (activity == null) {
            UnityBridge.reply(kind, id, FAILED, null, null, "no activity");
            return;
        }
        Intent intent = new Intent(activity, JunoFrameworkSdkActivity.class);
        intent.putExtra(JunoFrameworkSdkActivity.EXTRA_ID, id);
        intent.putExtra(JunoFrameworkSdkActivity.EXTRA_MODE, mode);
        activity.startActivity(intent);
    }

    /**
     * 登录 / 注册的结果回给游戏：成功时存下账号名和长期令牌，把票据交给游戏。原来存着别的令牌（这台设备之前登录过、没登出）时，
     * 在后台让服务器吊销它：它已经被新的换掉，谁也不再拿着，不该在服务器上一直有效到过期。
     */
    static void deliver(Context context, String kind, int id, String account, AccountApi.Result result) {
        if (result.ok) {
            final String previous = SdkStorage.token(context);
            SdkStorage.saveLogin(context, account, result.userId, result.token);
            UnityBridge.reply(kind, id, SUCCESS, result.userId, result.ticket, null);
            revokeReplaced(previous, result.token);
            JunoFrameworkSdkFloat.show();
        } else {
            UnityBridge.reply(kind, id, FAILED, null, null, result.toString());
        }
    }

    /** 原来存着的令牌被新的换掉了：在后台让服务器吊销它（谁也不再拿着，不该在服务器上一直有效到过期）。 */
    private static void revokeReplaced(final String previous, String replacement) {
        final SdkConfig current = config;
        if (current == null || isEmpty(previous) || previous.equals(replacement)) return;
        runInBackground("revoke the replaced token", new Runnable() {
            @Override
            public void run() {
                Log.i(UnityBridge.TAG, "revoked the replaced token: " + AccountApi.logout(current, previous));
            }
        }, null);
    }

    private static boolean isEmpty(String value) {
        return value == null || value.length() == 0;
    }

    private static Context context(String kind, int id) {
        if (config == null) {
            UnityBridge.reply(kind, id, FAILED, null, null, "not initialized");
            return null;
        }
        Activity activity = UnityBridge.activity();
        if (activity == null) {
            UnityBridge.reply(kind, id, FAILED, null, null, "no activity");
            return null;
        }
        return activity.getApplicationContext();
    }

    private static synchronized TestOutcome takeTestSignIn(String mode) {
        TestOutcome t;
        if (JunoFrameworkSdkActivity.MODE_REGISTER.equals(mode)) {
            t = testRegister;
            testRegister = null;
        } else {
            t = testLogin;
            testLogin = null;
        }
        return t;
    }

    private static synchronized TestOutcome takeTestSwitch() {
        TestOutcome t = testSwitch;
        testSwitch = null;
        return t;
    }

    private static synchronized String takeTestExit() {
        String t = testExit;
        testExit = null;
        return t;
    }
}
