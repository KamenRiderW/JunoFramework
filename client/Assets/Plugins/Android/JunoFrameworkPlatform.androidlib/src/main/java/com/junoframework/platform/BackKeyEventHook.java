package com.junoframework.platform;

import android.annotation.TargetApi;
import android.app.Activity;
import android.view.ActionMode;
import android.view.KeyEvent;
import android.view.KeyboardShortcutGroup;
import android.view.Menu;
import android.view.MenuItem;
import android.view.MotionEvent;
import android.view.SearchEvent;
import android.view.View;
import android.view.Window;
import android.view.WindowManager;
import android.view.accessibility.AccessibilityEvent;

import java.util.List;

/**
 * 返回键走按键事件时（所有版本都装，见 JunoFrameworkBackKey）：给 Unity 的 Activity 的窗口套一层回调。窗口（DecorView）收到的事件、
 * 窗口状态的变化本来直接交给 Window.Callback（就是 Unity 的 Activity），套上以后先到这里，**全部原样转给原来的回调**，只有一处不同：
 * dispatchKeyEvent 里的 KEYCODE_BACK、KEYCODE_ESCAPE 拦下来（按下、松开都不往下传，返回 true；松开、而且没被取消时算按了一下）。
 * 触摸、鼠标、手柄的摇杆和按键、其他键盘按键、焦点变化都照旧走 Unity 的 Activity。
 * 直接实现接口（和 AndroidX 的 WindowCallbackWrapper 一样的写法），不用反射：每个事件只多一次普通的方法调用。
 * 接口里安卓 6.0（API 23）以后才有的几个方法，低版本的系统不会调到，标了 TargetApi。安卓以后给 Window.Callback 加了新的抽象方法时，
 * 这里会编不过（"SDK 的 Java 代码"检查会报），照着补一个转发的就行；加的是 default 方法时不会报，要对着新的 android.jar 看一眼。
 * 输入法在前面时返回键先给输入法，不到这里。
 */
final class BackKeyEventHook implements Window.Callback {
    private final Window.Callback original;

    private BackKeyEventHook(Window.Callback original) {
        this.original = original;
    }

    static void install(Activity activity) {
        Window window = activity.getWindow();
        Window.Callback original = window.getCallback();
        if (original == null) throw new IllegalStateException("the Unity activity's window has no callback");
        if (original instanceof BackKeyEventHook) return;
        window.setCallback(new BackKeyEventHook(original));
    }

    // ---- 唯一和原来不同的地方 ----

    @Override
    public boolean dispatchKeyEvent(KeyEvent event) {
        int code = event.getKeyCode();
        if (code == KeyEvent.KEYCODE_BACK || code == KeyEvent.KEYCODE_ESCAPE) {
            if (event.getAction() == KeyEvent.ACTION_UP && !event.isCanceled()) JunoFrameworkBackKey.pressed(JunoFrameworkBackKey.SOURCE_KEY_EVENT);
            return true;
        }
        return original.dispatchKeyEvent(event);
    }

    // ---- 其余全部原样转给原来的回调 ----

    @Override
    public boolean dispatchKeyShortcutEvent(KeyEvent event) {
        return original.dispatchKeyShortcutEvent(event);
    }

    @Override
    public boolean dispatchTouchEvent(MotionEvent event) {
        return original.dispatchTouchEvent(event);
    }

    @Override
    public boolean dispatchTrackballEvent(MotionEvent event) {
        return original.dispatchTrackballEvent(event);
    }

    @Override
    public boolean dispatchGenericMotionEvent(MotionEvent event) {
        return original.dispatchGenericMotionEvent(event);
    }

    @Override
    public boolean dispatchPopulateAccessibilityEvent(AccessibilityEvent event) {
        return original.dispatchPopulateAccessibilityEvent(event);
    }

    @Override
    public View onCreatePanelView(int featureId) {
        return original.onCreatePanelView(featureId);
    }

    @Override
    public boolean onCreatePanelMenu(int featureId, Menu menu) {
        return original.onCreatePanelMenu(featureId, menu);
    }

    @Override
    public boolean onPreparePanel(int featureId, View view, Menu menu) {
        return original.onPreparePanel(featureId, view, menu);
    }

    @Override
    public boolean onMenuOpened(int featureId, Menu menu) {
        return original.onMenuOpened(featureId, menu);
    }

    @Override
    public boolean onMenuItemSelected(int featureId, MenuItem item) {
        return original.onMenuItemSelected(featureId, item);
    }

    @Override
    public void onPanelClosed(int featureId, Menu menu) {
        original.onPanelClosed(featureId, menu);
    }

    @Override
    public void onWindowAttributesChanged(WindowManager.LayoutParams attrs) {
        original.onWindowAttributesChanged(attrs);
    }

    @Override
    public void onContentChanged() {
        original.onContentChanged();
    }

    @Override
    public void onWindowFocusChanged(boolean hasFocus) {
        original.onWindowFocusChanged(hasFocus);
    }

    @Override
    public void onAttachedToWindow() {
        original.onAttachedToWindow();
    }

    @Override
    public void onDetachedFromWindow() {
        original.onDetachedFromWindow();
    }

    @Override
    public boolean onSearchRequested() {
        return original.onSearchRequested();
    }

    @TargetApi(23)
    @Override
    public boolean onSearchRequested(SearchEvent searchEvent) {
        return original.onSearchRequested(searchEvent);
    }

    @Override
    public ActionMode onWindowStartingActionMode(ActionMode.Callback callback) {
        return original.onWindowStartingActionMode(callback);
    }

    @TargetApi(23)
    @Override
    public ActionMode onWindowStartingActionMode(ActionMode.Callback callback, int type) {
        return original.onWindowStartingActionMode(callback, type);
    }

    @Override
    public void onActionModeStarted(ActionMode mode) {
        original.onActionModeStarted(mode);
    }

    @Override
    public void onActionModeFinished(ActionMode mode) {
        original.onActionModeFinished(mode);
    }

    @TargetApi(24)
    @Override
    public void onProvideKeyboardShortcuts(List<KeyboardShortcutGroup> data, Menu menu, int deviceId) {
        original.onProvideKeyboardShortcuts(data, menu, deviceId);
    }

    @TargetApi(26)
    @Override
    public void onPointerCaptureChanged(boolean hasCapture) {
        original.onPointerCaptureChanged(hasCapture);
    }
}
