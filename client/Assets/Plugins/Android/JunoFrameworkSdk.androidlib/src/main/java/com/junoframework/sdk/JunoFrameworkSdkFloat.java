package com.junoframework.sdk;

import android.app.Activity;
import android.app.AlertDialog;
import android.content.DialogInterface;
import android.graphics.Typeface;
import android.graphics.drawable.GradientDrawable;
import android.os.Build;
import android.util.Log;
import android.util.TypedValue;
import android.view.DisplayCutout;
import android.view.Gravity;
import android.view.MotionEvent;
import android.view.View;
import android.view.ViewConfiguration;
import android.view.ViewGroup;
import android.view.WindowInsets;
import android.widget.FrameLayout;
import android.widget.TextView;

import java.util.Locale;

/**
 *SDK 的悬浮窗：SDK 里有登录着的账号时，游戏画面上一个小圆按钮（加在 Unity 的 Activity 上，不要悬浮窗权限），
 * 贴在屏幕左边、能上下拖；点开是 SDK 的"账号"对话框：当前账号、切换账号、退出登录、关闭。形状照真渠道 SDK 的悬浮球。
 * - 切换账号：弹 SDK 的登录界面（JunoFrameworkSdkActivity 的切换模式），成功后游戏收到通知 login.switched（新账号的 userId 和票据）；取消什么都不变。
 * - 退出登录：清令牌、通知服务器吊销、隐藏按钮，游戏收到通知 login.loggedOut。
 * 显不显示由 SDK 自己管（登录、注册、自动登录、切换成功后显示，登出后隐藏），游戏不控制。所有界面操作都排到 UI 线程上；任何线程都能调 show / hide。
 * 进程被杀后从最近任务回来、Unity 的 Activity 重建时按钮没了：游戏重新启动、自动登录成功后再显示。
 */
final class JunoFrameworkSdkFloat {
    private static final int SIZE_DP = 44;

    /** 现在显示着（UI 线程上改；测试钩子读）。 */
    private static volatile boolean visible;

    /** 按钮和它加在哪个 Activity 上：只在 UI 线程上读写。 */
    private static TextView button;
    private static Activity host;

    private JunoFrameworkSdkFloat() {
    }

    static boolean isVisible() {
        return visible;
    }

    /** 显示（已经显示着就不动）。 */
    static void show() {
        final Activity activity = UnityBridge.activity();
        if (activity == null) return;
        activity.runOnUiThread(new Runnable() {
            @Override
            public void run() {
                try {
                    showOnUi(activity);
                } catch (RuntimeException e) {
                    Log.e(UnityBridge.TAG, "cannot show the floating button", e);
                }
            }
        });
    }

    /**
     *隐藏（没显示就不动）。和 show 一样经 Unity 现在的 Activity 排到 UI 线程上，先后由 UI 线程保证（
     * 原来按 host 决定要不要排，show 刚排进去还没执行时 host 还是空，hide 直接返回，之后按钮照样显示出来）。
     */
    static void hide() {
        final Activity activity = UnityBridge.activity();
        if (activity == null) {
            visible = false; // Unity 的 Activity 没了，按钮跟着它没了
            return;
        }
        activity.runOnUiThread(new Runnable() {
            @Override
            public void run() {
                try {
                    hideOnUi();
                } catch (RuntimeException e) {
                    Log.e(UnityBridge.TAG, "cannot hide the floating button", e);
                }
            }
        });
    }

    private static void showOnUi(final Activity activity) {
        if (button != null && host == activity && button.getParent() != null) {
            button.setVisibility(View.VISIBLE);
            visible = true;
            return;
        }
        hideOnUi();
        int size = dp(activity, SIZE_DP);
        final TextView view = new TextView(activity);
        view.setText(Res.string(activity, "junoframework_sdk_float_label"));
        view.setTextColor(0xFFFFFFFF);
        view.setTextSize(TypedValue.COMPLEX_UNIT_SP, 16);
        view.setTypeface(Typeface.DEFAULT_BOLD);
        view.setGravity(Gravity.CENTER);
        GradientDrawable circle = new GradientDrawable();
        circle.setShape(GradientDrawable.OVAL);
        circle.setColor(0xCC1E3A8A);
        circle.setStroke(dp(activity, 2), 0xE6FFFFFF);
        view.setBackground(circle);
        view.setContentDescription(Res.string(activity, "junoframework_sdk_brand"));

        final FrameLayout.LayoutParams params = new FrameLayout.LayoutParams(size, size, Gravity.START | Gravity.TOP);
        params.leftMargin = dp(activity, 4) + Cutout.safeLeft(activity);
        params.topMargin = activity.getResources().getDisplayMetrics().heightPixels * 2 / 5;
        view.setOnTouchListener(new DragOrTap(activity, params));
        activity.addContentView(view, params);
        button = view;
        host = activity;
        visible = true;
        Log.i(UnityBridge.TAG, "floating button shown");
    }

    private static void hideOnUi() {
        if (button != null) {
            ViewGroup parent = (ViewGroup) button.getParent();
            if (parent != null) parent.removeView(button);
            Log.i(UnityBridge.TAG, "floating button hidden");
        }
        button = null;
        host = null;
        visible = false;
    }

    /** 拖：上下移动（不出屏幕）；没拖动就是点：打开账号对话框。 */
    private static final class DragOrTap implements View.OnTouchListener {
        private final Activity activity;
        private final FrameLayout.LayoutParams params;
        private final int slop;
        private float downY;
        private int downTop;
        private boolean dragging;

        DragOrTap(Activity activity, FrameLayout.LayoutParams params) {
            this.activity = activity;
            this.params = params;
            this.slop = ViewConfiguration.get(activity).getScaledTouchSlop();
        }

        @Override
        public boolean onTouch(View v, MotionEvent event) {
            switch (event.getActionMasked()) {
                case MotionEvent.ACTION_DOWN:
                    downY = event.getRawY();
                    downTop = params.topMargin;
                    dragging = false;
                    return true;
                case MotionEvent.ACTION_MOVE:
                    float dy = event.getRawY() - downY;
                    if (!dragging && Math.abs(dy) > slop) dragging = true;
                    if (dragging) {
                        View parent = (View) v.getParent();
                        int max = parent != null ? Math.max(0, parent.getHeight() - v.getHeight()) : downTop;
                        params.topMargin = Math.max(0, Math.min(max, downTop + Math.round(dy)));
                        v.setLayoutParams(params);
                    }
                    return true;
                case MotionEvent.ACTION_UP:
                    if (!dragging) {
                        v.performClick();
                        showAccountDialog(activity);
                    }
                    return true;
                default:
                    return true;
            }
        }
    }

    /** 账号对话框（系统对话框，盖在游戏上）：当前账号、切换账号、退出登录、关闭。 */
    private static void showAccountDialog(final Activity activity) {
        try {
            String account = SdkStorage.account(activity);
            new AlertDialog.Builder(activity, android.R.style.Theme_DeviceDefault_Light_Dialog_Alert)
                    .setTitle(Res.string(activity, "junoframework_sdk_brand"))
                    .setMessage(String.format(Locale.ROOT, Res.string(activity, "junoframework_sdk_account_current"), account))
                    .setPositiveButton(Res.string(activity, "junoframework_sdk_exit_switch"), new DialogInterface.OnClickListener() {
                        @Override
                        public void onClick(DialogInterface dialog, int which) {
                            JunoFrameworkSdk.switchAccount(activity, 0);
                        }
                    })
                    .setNeutralButton(Res.string(activity, "junoframework_sdk_account_logout"), new DialogInterface.OnClickListener() {
                        @Override
                        public void onClick(DialogInterface dialog, int which) {
                            JunoFrameworkSdk.logoutFromFloat(activity.getApplicationContext());
                        }
                    })
                    .setNegativeButton(Res.string(activity, "junoframework_sdk_close"), null)
                    .show();
        } catch (RuntimeException e) {
            Log.e(UnityBridge.TAG, "cannot show the account dialog", e);
        }
    }

    private static int dp(Activity activity, int value) {
        return Math.round(TypedValue.applyDimension(TypedValue.COMPLEX_UNIT_DIP, value, activity.getResources().getDisplayMetrics()));
    }

    /** 刘海在左边时（横屏）让开（安卓 9 起才有 DisplayCutout；单独一个类，低版本上不加载）。 */
    private static final class Cutout {
        static int safeLeft(Activity activity) {
            if (Build.VERSION.SDK_INT < 28) return 0;
            return Api28.safeLeft(activity);
        }
    }

    private static final class Api28 {
        static int safeLeft(Activity activity) {
            WindowInsets insets = activity.getWindow().getDecorView().getRootWindowInsets();
            if (insets == null) return 0;
            DisplayCutout cutout = insets.getDisplayCutout();
            return cutout != null ? cutout.getSafeInsetLeft() : 0;
        }
    }
}
