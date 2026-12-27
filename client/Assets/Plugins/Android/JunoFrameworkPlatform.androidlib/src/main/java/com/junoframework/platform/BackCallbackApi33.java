package com.junoframework.platform;

import android.app.Activity;
import android.window.OnBackInvokedCallback;
import android.window.OnBackInvokedDispatcher;

/** 安卓 13 起的返回回调（单独一个类：低版本上不加载 OnBackInvokedCallback）。优先级比 Unity 自己的（1）高，见 JunoFrameworkBackKey。 */
final class BackCallbackApi33 {
    private BackCallbackApi33() {
    }

    static void register(Activity activity) {
        activity.getOnBackInvokedDispatcher().registerOnBackInvokedCallback(OnBackInvokedDispatcher.PRIORITY_OVERLAY, new OnBackInvokedCallback() {
            @Override
            public void onBackInvoked() {
                JunoFrameworkBackKey.pressed(JunoFrameworkBackKey.SOURCE_CALLBACK);
            }
        });
    }
}
